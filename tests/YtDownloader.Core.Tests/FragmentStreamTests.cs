using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using YtDownloader.Core;

namespace YtDownloader.Core.Tests;

/// <summary>Fetching a stream that comes as numbered fragments, as a live stream does for some hours after it has ended.</summary>
public sealed class FragmentStreamTests : IDisposable
{
    const int Count = 40;

    readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ytd-" + Guid.NewGuid().ToString("N"))).FullName;
    readonly Server _server = new();
    readonly HttpClient _http;
    int _renewed;

    public FragmentStreamTests() => _http = new HttpClient(_server);

    public void Dispose()
    {
        _http.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    /// <summary>The first fragment is 4.6 seconds long and the others 5, as YouTube's are. Each one's file says which it is.</summary>
    static (double Start, double End) Times(int number) => number == 0 ? (0, 4.6) : (4.6 + 5 * (number - 1), 4.6 + 5 * number);

    static string Text(int number) => $"fragment {number};";

    sealed class Server : HttpMessageHandler
    {
        public readonly ConcurrentQueue<int> Asked = new();
        public Func<HttpRequestMessage, int, HttpResponseMessage?> Misbehave = (_, _) => null;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            int number = int.Parse(request.RequestUri!.Query.Split("sq=")[1], CultureInfo.InvariantCulture);
            Asked.Enqueue(number);
            return Task.FromResult(Misbehave(request, number) ?? Answer(number));
        }

        public static HttpResponseMessage Answer(int number, string? text = null)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text ?? Text(number)) };
            response.Headers.Add("X-Head-Seqnum", (Count - 1).ToString(CultureInfo.InvariantCulture));
            response.Headers.Add("X-Head-Time-Millis", ((int)(Times(Count - 1).Start * 1000)).ToString(CultureInfo.InvariantCulture));
            return response;
        }
    }

    string Prefix => Path.Combine(_dir, "400.mp4");

    static Task<(double Start, double End)> SpanOf(string file, CancellationToken ct) =>
        Task.FromResult(Times(int.Parse(File.ReadAllText(file).Split(' ', ';')[1], CultureInfo.InvariantCulture)));

    Task<FragmentStream> Open(Func<string, CancellationToken, Task<(double Start, double End)>>? spanOf = null) => FragmentStream.OpenAsync(_http,
        StreamSources.Renewing(_ => Task.FromResult(new Dictionary<string, StreamAddress> { ["400"] = new($"https://video.example/play?v={_renewed++}", new Dictionary<string, string>()) }))("400"),
        Prefix, spanOf ?? SpanOf, CancellationToken.None, TimeSpan.Zero);

    string[] Files() => Directory.GetFiles(_dir).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task The_first_fragment_says_how_many_there_are()
    {
        var stream = await Open();
        Assert.Equal(Count - 1, stream.Last);
        Assert.Equal(["400.mp4.sq0"], Files());
        Assert.True(stream.Has(0));
        Assert.False(stream.Has(1));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(4.59, 0)]
    [InlineData(4.6, 1)]
    [InlineData(100, 20)]
    [InlineData(189.59, 37)]
    [InlineData(199.5, 39)]
    [InlineData(5000, 39)]
    public async Task The_fragment_that_holds_a_time_is_found(double time, int expected)
    {
        var stream = await Open();
        Assert.Equal(expected, await stream.FindAsync(time, CancellationToken.None));
        // It doesn't take the whole stream to find one.
        Assert.InRange(_server.Asked.Count, 1, 5);
    }

    [Fact]
    public async Task Fragments_that_are_not_in_order_are_given_up_on()
    {
        // Every other fragment claims a time long after the rest, so the search is sent back and forth.
        var stream = await Open(async (file, ct) => (await SpanOf(file, ct)) is var real && real.Start % 10 < 5 ? real : (real.Start + 1000, real.End + 1000));
        await Assert.ThrowsAsync<ToolException>(() => stream.FindAsync(52, CancellationToken.None));
    }

    [Fact]
    public async Task A_time_outside_the_stream_gives_its_first_or_last_fragment()
    {
        var stream = await Open(async (file, ct) => (await SpanOf(file, ct)) is var real ? (real.Start + 30, real.End + 30) : default);
        Assert.Equal(0, await stream.FindAsync(10, CancellationToken.None));
        Assert.Equal(Count - 1, await stream.FindAsync(9999, CancellationToken.None));
    }

    [Fact]
    public async Task A_run_of_fragments_is_joined_in_order()
    {
        var stream = await Open();
        long received = 0;
        await Parallel.ForEachAsync(Enumerable.Range(5, 6).Reverse(), async (n, ct) => await stream.FetchAsync(n, b => Interlocked.Add(ref received, b), ct));
        Assert.Equal(Enumerable.Range(5, 6).Sum(n => Text(n).Length), received);
        Assert.True(FragmentStream.AnyStarted(_dir));
        var joined = Path.Combine(_dir, "joined.mp4");
        await stream.JoinAsync(5, 10, joined, CancellationToken.None);
        Assert.Equal(string.Concat(Enumerable.Range(5, 6).Select(Text)), File.ReadAllText(joined));
        // They don't take up their room twice.
        Assert.Equal(["400.mp4.sq0", "joined.mp4"], Files());
    }

    [Fact]
    public async Task A_stream_that_is_one_file_by_now_is_not_read_as_a_fragment()
    {
        // YouTube turns the fragments into an ordinary video after some hours. Asked for a fragment, that sends all of itself.
        bool read = false;
        _server.Misbehave = (_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Watched(() => read = true)) };
        await Assert.ThrowsAsync<ToolException>(() => Open());
        Assert.False(read);
        Assert.Empty(Files());
        Assert.False(FragmentStream.AnyStarted(_dir));
    }

    sealed class Watched(Action read) : MemoryStream(new byte[1 << 20])
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) { read(); return base.ReadAsync(buffer, ct); }
        public override int Read(byte[] buffer, int offset, int count) { read(); return base.Read(buffer, offset, count); }
    }

    [Fact]
    public async Task What_is_there_already_is_not_fetched_again()
    {
        var stream = await Open();
        await stream.FetchAsync(7, null, CancellationToken.None);
        _server.Asked.Clear();
        var again = await Open();
        await again.FetchAsync(7, null, CancellationToken.None);
        await again.FetchAsync(8, null, CancellationToken.None);
        // The first one is, because only it says how long the stream is by now.
        Assert.Equal([0, 8], _server.Asked);
    }

    [Fact]
    public async Task A_refused_address_is_renewed_and_a_broken_connection_tried_again()
    {
        var stream = await Open();
        int broken = 0;
        _server.Misbehave = (request, number) =>
            request.RequestUri!.Query.Contains("v=0") ? new HttpResponseMessage(HttpStatusCode.Forbidden)
            : number == 3 && broken++ == 0 ? throw new HttpRequestException("reset") : null;
        await stream.FetchAsync(3, null, CancellationToken.None);
        Assert.Equal(2, _renewed);
        Assert.Equal(Text(3), File.ReadAllText(Prefix + ".sq3"));
        Assert.Equal(["400.mp4.sq0", "400.mp4.sq3"], Files());
    }

    [Fact]
    public async Task A_connection_that_keeps_failing_is_told_apart_from_a_refusal()
    {
        var stream = await Open();
        _server.Misbehave = (_, _) => throw new HttpRequestException("reset");
        await Assert.ThrowsAsync<ConnectionLostException>(() => stream.FetchAsync(3, null, CancellationToken.None));
        _server.Misbehave = (_, _) => new HttpResponseMessage(HttpStatusCode.Forbidden);
        var refused = await Assert.ThrowsAsync<ToolException>(() => stream.FetchAsync(3, null, CancellationToken.None));
        Assert.Contains("403", refused.Message);
        _server.Misbehave = (_, _) => Server.Answer(3, "");
        await Assert.ThrowsAsync<ConnectionLostException>(() => stream.FetchAsync(3, null, CancellationToken.None));
        _server.Misbehave = (_, _) => new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        Assert.True(ErrorText.HitsEveryVideo(await Assert.ThrowsAsync<ToolException>(() => stream.FetchAsync(3, null, CancellationToken.None))));
        // Nothing half-fetched is taken for a fragment.
        Assert.False(stream.Has(3));
    }

    [Fact]
    public async Task A_disk_that_cannot_be_written_is_not_tried_again()
    {
        var stream = await Open();
        _server.Asked.Clear();
        // A folder where the fragment's file should go stands in for a disk that can't be written.
        Directory.CreateDirectory(Prefix + ".temp.sq4");
        await Assert.ThrowsAnyAsync<Exception>(() => stream.FetchAsync(4, null, CancellationToken.None));
        Assert.Equal([4], _server.Asked);
    }

    [Fact]
    public async Task Only_finished_fragments_are_kept_when_a_download_is_paused()
    {
        string? kept;
        await using (var work = await WorkFolder.CreateAsync(_dir))
        {
            var prefix = Path.Combine(work.Streams, "400.mp4");
            foreach (var n in new[] { 0, 1, 2 }) File.WriteAllText($"{prefix}.sq{n}", Text(n));
            File.WriteAllText($"{prefix}.temp.sq3", "half");
            File.WriteAllText(work.PathOf("joined-0.mp4"), "joined");
            Assert.True(FragmentStream.AnyStarted(work.Streams));
            kept = await work.SetAsideAsync("x");
        }
        await using var again = await WorkFolder.CreateAsync(_dir, kept, "x");
        Assert.Equal(["400.mp4.sq0", "400.mp4.sq1", "400.mp4.sq2"], Directory.GetFiles(again.Streams).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal));
        Assert.False(File.Exists(again.PathOf("joined-0.mp4")));
        File.WriteAllText(Path.Combine(again.Streams, "400.mp4.pieces"), "another kind of file");
        FragmentStream.DeleteAll(again.Streams);
        Assert.Equal(["400.mp4.pieces"], Directory.GetFiles(again.Streams).Select(f => Path.GetFileName(f)));
        Assert.False(FragmentStream.AnyStarted(again.Streams));
    }

    // ---- Telling such a stream apart, and cutting it ----

    [Fact]
    public void A_stream_in_fragments_is_recognized()
    {
        static MediaInfo Read(string protocol) => YtDlpJson.Parse(
            $$"""{"id":"x","title":"t","live_status":"post_live","formats":[{"format_id":"400","ext":"mp4","vcodec":"av01","acodec":"none","height":1440,"width":2560,"protocol":"{{protocol}}"}]}""").Video!;
        var live = Read("http_dash_segments").Formats.Single();
        Assert.True(live.IsFragmented);
        Assert.True(live.IsDirect);
        Assert.False(Read("https").Formats.Single().IsFragmented);
        Assert.Equal(LiveState.WasLive, Read("https").Live);
    }

    [Fact]
    public void A_file_that_begins_at_the_section_is_cut_without_seeking()
    {
        var v = CutPlanner.LosslessVideoArgs("v.mp4", "vc.mkv", new TimeRange(753, 3327), seek: false);
        Assert.DoesNotContain("-ss", v);
        Assert.Contains("-copyts", v);
        Assert.Equal("3327", v[Array.IndexOf(v, "-to") + 1]);
        var a = CutPlanner.AudioArgs("a.m4a", "ac.mka", 748.667, 3327, seek: false);
        Assert.Equal("748.667", a[Array.IndexOf(a, "-ss") + 1]);
        Assert.Equal(Array.IndexOf(a, "-ss"), Array.LastIndexOf(a, "-ss"));
        Assert.True(Array.IndexOf(a, "-ss") > Array.IndexOf(a, "-i"));
        Assert.True(Array.IndexOf(a, "-copyts") < Array.IndexOf(a, "-i"));
    }

    [Fact]
    public void The_times_of_a_fragment_are_read()
    {
        Assert.Equal((748.666667, 753.666667), CutPlanner.ParseSpan("748.666667,753.666667\r\n"));
        Assert.Equal((0, 4.6), CutPlanner.ParseSpan("0.000000,4.600000"));
        Assert.Throws<ToolException>(() => CutPlanner.ParseSpan("N/A,N/A"));
        Assert.Throws<ToolException>(() => CutPlanner.ParseSpan(""));
        Assert.Throws<ToolException>(() => CutPlanner.ParseSpan("10.0,5.0"));
    }

    [Fact]
    public void Progress_counted_in_fragments_still_shows_a_speed()
    {
        var shown = new List<DownloadProgress>();
        var meter = new ProgressMeter(10, 20, 0.5, new Inline(shown.Add), inSteps: true);
        meter.Add(1000);
        Assert.Equal(0.25, shown.Single().Fraction);
        Thread.Sleep(300);
        meter.Step();
        Assert.Equal(0.275, shown[^1].Fraction!.Value, 6);
        Assert.True(shown[^1].BytesPerSecond > 0);
        Assert.True(shown[^1].Eta > TimeSpan.Zero);
    }

    sealed class Inline(Action<DownloadProgress> report) : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => report(value);
    }
}
