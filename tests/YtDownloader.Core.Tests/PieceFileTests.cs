using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using YtDownloader.Core;

namespace YtDownloader.Core.Tests;

/// <summary>Fetching streams in pieces, whole or only where a section is, from a server that can misbehave.</summary>
public sealed class PieceFileTests : IDisposable
{
    const int Piece = PieceFile.PieceSize;
    static readonly byte[] Stream = MakeStream(Piece * 5 + 1234);

    readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ytd-" + Guid.NewGuid().ToString("N"))).FullName;
    readonly Server _server = new();
    readonly HttpClient _http;
    int _renewed;

    public PieceFileTests() => _http = new HttpClient(_server);

    public void Dispose()
    {
        _http.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    static byte[] MakeStream(int size)
    {
        var bytes = new byte[size];
        new Random(1).NextBytes(bytes);
        return bytes;
    }

    /// <summary>Serves the stream by ranges. Misbehave can answer a request in its place.</summary>
    sealed class Server : HttpMessageHandler
    {
        public readonly ConcurrentQueue<long> Asked = new();
        public Func<HttpRequestMessage, long, HttpResponseMessage?> Misbehave = (_, _) => null;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var range = request.Headers.Range!.Ranges.Single();
            long from = range.From!.Value, to = Math.Min(range.To!.Value, Stream.Length - 1);
            Asked.Enqueue(from / Piece);
            return Task.FromResult(Misbehave(request, from) ?? Answer(from, to, (int)(to - from + 1)));
        }

        public static HttpResponseMessage Answer(long from, long to, int send)
        {
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(Stream, (int)from, send) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, Stream.Length);
            return response;
        }
    }

    string FilePath => Path.Combine(_dir, "1.mp4" + PieceFile.Extension);

    AddressSource Source() => StreamSources.Renewing(_ => Task.FromResult(new Dictionary<string, StreamAddress>
    {
        ["1"] = new($"https://video.example/{_renewed++}", new Dictionary<string, string> { ["User-Agent"] = "UA", ["Accept-Encoding"] = "gzip" }),
    }))("1");

    Task<PieceFile> Open() => PieceFile.OpenAsync(_http, Source(), FilePath, CancellationToken.None, TimeSpan.Zero);

    [Fact]
    public async Task A_whole_stream_arrives_unchanged()
    {
        long received = 0;
        using (var file = await Open())
        {
            Assert.Equal(Stream.Length, file.Size);
            Assert.Equal((Piece, Stream.Length), file.Count(ByteRange.All));
            await file.FetchAsync(ByteRange.All, n => Interlocked.Add(ref received, n), CancellationToken.None);
            Assert.Equal((Stream.Length, Stream.Length), file.Count(ByteRange.All));
        }
        Assert.Equal(Stream, File.ReadAllBytes(FilePath));
        Assert.Equal(Stream.Length - Piece, received);
        Assert.Equal([0, 1, 2, 3, 4, 5], _server.Asked.Order());
    }

    [Fact]
    public async Task Only_the_pieces_of_a_section_and_the_index_are_fetched()
    {
        var part = new ByteRange(Piece * 2 + 10, Piece * 4);
        using (var file = await Open())
        {
            Assert.Equal((Piece, Piece * 3), file.Count(part));
            await file.FetchAsync(part, null, CancellationToken.None);
        }
        Assert.Equal([0, 2, 3], _server.Asked.Order());
        var bytes = File.ReadAllBytes(FilePath);
        Assert.Equal(Stream.Length, bytes.Length);
        Assert.Equal(Stream[(Piece * 2)..(Piece * 4)], bytes[(Piece * 2)..(Piece * 4)]);
        Assert.False(bytes.AsSpan(Piece, Piece).ContainsAnyExcept((byte)0));
    }

    [Fact]
    public async Task A_stopped_stream_continues_with_what_is_missing()
    {
        using (var file = await Open()) await file.FetchAsync(new ByteRange(0, Piece * 2), null, CancellationToken.None);
        Assert.True(PieceFile.AnyStarted(_dir));
        _server.Asked.Clear();
        using (var file = await Open())
        {
            Assert.Equal((Piece * 2, Stream.Length), file.Count(ByteRange.All));
            await file.FetchAsync(ByteRange.All, null, CancellationToken.None);
        }
        Assert.Equal([2, 3, 4, 5], _server.Asked.Order());
        Assert.Equal(Stream, File.ReadAllBytes(FilePath));
    }

    [Fact]
    public async Task A_file_that_was_never_closed_is_not_trusted()
    {
        using (var file = await Open()) await file.FetchAsync(ByteRange.All, null, CancellationToken.None);
        File.Delete(FilePath + ".done");
        _server.Asked.Clear();
        using (var file = await Open()) Assert.Equal((Piece, Stream.Length), file.Count(ByteRange.All));
        Assert.Equal([0], _server.Asked);
    }

    [Theory]
    [InlineData("0\nabc\n")]
    [InlineData("0\n999\n")]
    [InlineData("1\n2\n")]
    [InlineData("")]
    public async Task A_damaged_list_of_finished_pieces_is_not_trusted(string list)
    {
        using (var file = await Open()) await file.FetchAsync(ByteRange.All, null, CancellationToken.None);
        File.WriteAllText(FilePath + ".done", list);
        _server.Asked.Clear();
        using (var file = await Open()) Assert.Equal((Piece, Stream.Length), file.Count(ByteRange.All));
        Assert.Equal([0], _server.Asked);
    }

    [Fact]
    public async Task A_stream_that_changes_while_it_downloads_is_noticed()
    {
        using var file = await Open();
        _server.Misbehave = (_, from) =>
        {
            long to = Math.Min(from + Piece, Stream.Length) - 1;
            var answer = Server.Answer(from, to, (int)(to - from + 1));
            answer.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, Stream.Length + 1);
            return answer;
        };
        await Assert.ThrowsAsync<StreamChangedException>(() => file.FetchAsync(ByteRange.All, null, CancellationToken.None));
    }

    [Fact]
    public async Task Refusals_between_broken_connections_still_come_to_an_end()
    {
        int asked = 0;
        _server.Misbehave = (_, _) => Interlocked.Increment(ref asked) % 2 == 1
            ? throw new HttpRequestException("reset")
            : new HttpResponseMessage(HttpStatusCode.Forbidden);
        var error = await Assert.ThrowsAsync<ToolException>(Open).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains("403", error.Message);
        Assert.InRange(asked, 2, 6);
    }

    [Fact]
    public async Task A_refused_address_is_renewed_once_for_all_connections()
    {
        using var file = await Open();
        _server.Misbehave = (request, _) => request.RequestUri!.AbsolutePath == "/0" ? new HttpResponseMessage(HttpStatusCode.Forbidden) : null;
        await file.FetchAsync(ByteRange.All, null, CancellationToken.None);
        Assert.Equal(2, _renewed);
        file.Dispose();
        Assert.Equal(Stream, File.ReadAllBytes(FilePath));
    }

    [Fact]
    public async Task A_broken_connection_is_tried_again_and_not_counted_twice()
    {
        using var file = await Open();
        var broken = new ConcurrentDictionary<long, bool>();
        _server.Misbehave = (_, from) => !broken.TryAdd(from, true) ? null
            : from == Piece ? throw new HttpRequestException("reset")
            : Server.Answer(from, Math.Min(from + Piece, Stream.Length) - 1, 100);
        long received = 0;
        await file.FetchAsync(ByteRange.All, n => Interlocked.Add(ref received, n), CancellationToken.None);
        Assert.Equal(Stream.Length - Piece, received);
        file.Dispose();
        Assert.Equal(Stream, File.ReadAllBytes(FilePath));
    }

    [Fact]
    public async Task A_server_that_keeps_failing_ends_the_download_but_keeps_the_rest()
    {
        using (var file = await Open())
        {
            await file.FetchAsync(new ByteRange(0, Piece * 2), null, CancellationToken.None);
            _server.Misbehave = (_, _) => new HttpResponseMessage(HttpStatusCode.Forbidden);
            var error = await Assert.ThrowsAsync<ToolException>(() => file.FetchAsync(ByteRange.All, null, CancellationToken.None));
            Assert.Contains("403", error.Message);
        }
        Assert.True(PieceFile.AnyStarted(_dir));
    }

    [Fact]
    public async Task Too_many_requests_stops_at_once_and_pauses_the_queue()
    {
        _server.Misbehave = (_, _) => new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        var error = await Assert.ThrowsAsync<ToolException>(Open);
        Assert.True(ErrorText.HitsEveryVideo(error));
        Assert.Single(_server.Asked);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task A_server_that_ignores_the_range_is_refused()
    {
        _server.Misbehave = (_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Stream) };
        await Assert.ThrowsAsync<ToolException>(Open);
    }

    [Fact]
    public async Task Pieces_are_kept_when_a_download_is_paused()
    {
        string? kept;
        await using (var work = await WorkFolder.CreateAsync(_dir))
        {
            using (var file = await PieceFile.OpenAsync(_http, Source(), Path.Combine(work.Streams, "1.mp4" + PieceFile.Extension), CancellationToken.None))
            {
                using var stop = new CancellationTokenSource();
                _server.Misbehave = (_, from) => { if (from >= Piece * 3) stop.Cancel(); return null; };
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => file.FetchAsync(ByteRange.All, null, stop.Token));
            }
            kept = await work.SetAsideAsync("x");
        }
        await using var again = await WorkFolder.CreateAsync(_dir, kept, "x");
        Assert.Equal(["1.mp4.pieces", "1.mp4.pieces.done"], Directory.GetFiles(again.Streams).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal));
        PieceFile.DeleteAll(again.Streams);
        Assert.False(again.HasStreams);
    }

    // ---- Finding a section ----

    [Fact]
    public void A_section_is_looked_up_with_room_around_it()
    {
        var address = new StreamAddress("https://v", new Dictionary<string, string> { ["User-Agent"] = "UA", ["Accept"] = "x" });
        var video = CutPlanner.PlaceProbeArgs(address, sound: false, 2530);
        Assert.Equal("2530%+#1", video[Array.IndexOf(video, "-read_intervals") + 1]);
        Assert.Equal("User-Agent: UA\r\nAccept: x\r\n", video[Array.IndexOf(video, "-headers") + 1]);
        Assert.Equal("v:0", video[Array.IndexOf(video, "-select_streams") + 1]);
        Assert.Equal("https://v", video[^1]);
        var sound = CutPlanner.PlaceProbeArgs(address with { Headers = new Dictionary<string, string>() }, sound: true, 0);
        Assert.Equal([700, 2530, 2580], CutPlanner.PlacesToFind(sound: false, new TimeRange(710, 2520)));
        Assert.Equal([0, 100, 150], CutPlanner.PlacesToFind(sound: true, new TimeRange(60, 90)));
        Assert.Equal("0%+#1", sound[Array.IndexOf(sound, "-read_intervals") + 1]);
        Assert.DoesNotContain("-headers", sound);
    }

    [Fact]
    public void Unclear_places_reach_to_the_ends_of_the_stream()
    {
        const long MB = 1 << 20;
        var range = new TimeRange(710, 2520);
        Assert.Equal(new ByteRange(499 * MB, 3001 * MB), CutPlanner.ParsePlaces($"700.000000,{500 * MB}\r\n2530.000000,{3000 * MB}\r\n2580.0,{3100 * MB}\r\n", range));
        // Keyframes so far apart that the first one lands before the end of the section.
        Assert.Equal(3101 * MB, CutPlanner.ParsePlaces($"700.0,{500 * MB}\n2500.0,{2900 * MB}\n2580.0,{3100 * MB}\n", range).To);
        // Past the end of the video a seek lands on its last keyframe, which is before the end of the section.
        Assert.Equal(long.MaxValue, CutPlanner.ParsePlaces($"700.0,{500 * MB}\n2500.0,{2900 * MB}\n2500.0,{2900 * MB}\n", range).To);
        Assert.Equal(0, CutPlanner.ParsePlaces($"0.000000,18573\n55.0,{50 * MB}\n", new TimeRange(5, 45)).From);
        Assert.Equal(0, CutPlanner.ParsePlaces($"715.0,{500 * MB}\n2530.0,{3000 * MB}\n", range).From);
        Assert.Equal(ByteRange.All, CutPlanner.ParsePlaces("", range));
        Assert.Equal(ByteRange.All, CutPlanner.ParsePlaces("N/A,N/A\n", range));
    }

    [Fact]
    public void An_incomplete_cut_is_noticed()
    {
        CutPlanner.CheckComplete("705.000000,2519.983000", 710, 2520);
        CutPlanner.CheckComplete("0.021000,1810.5\r\n", 0, 1815);
        Assert.Throws<ToolException>(() => CutPlanner.CheckComplete("705.0,1900.0", 710, 2520));
        Assert.Throws<ToolException>(() => CutPlanner.CheckComplete("800.0,2520.0", 710, 2520));
        Assert.Throws<ToolException>(() => CutPlanner.CheckComplete("N/A,N/A", 710, 2520));
        Assert.Throws<ToolException>(() => CutPlanner.CheckComplete("", 0, 30));
    }
    /// <summary>Says that every file has twenty pieces, sends the first, and never answers for the others.</summary>
    sealed class Silent : HttpMessageHandler
    {
        int _waiting;
        public int Waiting => Volatile.Read(ref _waiting);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Headers.Range!.Ranges.Single().From != 0)
            {
                Interlocked.Increment(ref _waiting);
                await Task.Delay(Timeout.Infinite, ct);
            }
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[PieceFile.PieceSize]) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, PieceFile.PieceSize - 1, PieceFile.PieceSize * 20L);
            return response;
        }
    }

    [Fact]
    public async Task Several_downloads_share_the_connections_of_one()
    {
        var server = new Silent();
        using var http = new HttpClient(server);
        using var stop = new CancellationTokenSource();
        var files = await Task.WhenAll(Enumerable.Range(0, 2).Select(i => PieceFile.OpenAsync(http, Source(), $"{FilePath}.{i}", CancellationToken.None, TimeSpan.Zero)));
        var downloads = files.Select(f => f.FetchAsync(ByteRange.All, null, stop.Token)).ToList();
        Assert.True(SpinWait.SpinUntil(() => server.Waiting == 16, TimeSpan.FromSeconds(30)));
        await Task.Delay(100);
        Assert.Equal(16, server.Waiting);

        await stop.CancelAsync();
        foreach (var download in downloads) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        foreach (var file in files) file.Dispose();
    }
}
