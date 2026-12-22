using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using YtDownloader.Core;

namespace YtDownloader.Core.Tests;

/// <summary>What keeps downloads quick: waiting for addresses instead of being refused, and catching up with a live stream.</summary>
public sealed class SpeedTests : IDisposable
{
    readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ytd-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    static StreamAddress Address(string url, DateTimeOffset? from = null) => new(url, new Dictionary<string, string>(), from);

    // ---- Addresses that don't work at once ----

    [Fact]
    public void The_time_an_address_starts_to_work_is_read()
    {
        var parsed = StreamSources.Parse("1\thttps://x/1\t{}\t1797950000\n2\thttps://x/2\t{}\tNA\n3\thttps://x/3\t{}\n");
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1797950000), parsed["1"].WorksFrom);
        Assert.Null(parsed["2"].WorksFrom);
        Assert.Null(parsed["3"].WorksFrom);

        var info = YtDlpJson.Parse(
            """{"id":"x","formats":[{"format_id":"1","vcodec":"av01","url":"https://x/1","available_at":1797950000},{"format_id":"2","vcodec":"av01","url":"https://x/2"}]}""").Video!;
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1797950000), info.Addresses!["1"].WorksFrom);
        Assert.Null(info.Addresses["2"].WorksFrom);
    }

    [Fact]
    public async Task An_address_is_only_used_once_it_works()
    {
        var from = DateTimeOffset.UtcNow.AddMilliseconds(400);
        var source = StreamSources.Renewing(_ => throw new InvalidOperationException("not needed"), new Dictionary<string, StreamAddress>
        {
            ["1"] = Address("https://x/1", from), ["2"] = Address("https://x/2", from.AddDays(-1)), ["3"] = Address("https://x/3", from.AddDays(1)),
        });
        await source("1")(null, CancellationToken.None);
        Assert.True(DateTimeOffset.UtcNow >= from.AddMilliseconds(-20));
        // One that works already, and one with a time that makes no sense, aren't waited for.
        var clock = Stopwatch.StartNew();
        await source("2")(null, CancellationToken.None);
        await source("3")(null, CancellationToken.None);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Waiting_for_an_address_can_be_cancelled()
    {
        var source = StreamSources.Renewing(_ => throw new InvalidOperationException("not needed"),
            new Dictionary<string, StreamAddress> { ["1"] = Address("https://x/1", DateTimeOffset.UtcNow.AddMinutes(1)) });
        using var stop = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source("1")(null, stop.Token));
    }

    [Fact]
    public async Task Connections_that_need_a_new_address_share_the_answer_that_there_is_none()
    {
        int asked = 0;
        var known = Address("https://x/1");
        var source = StreamSources.Renewing(_ => { asked++; throw new ToolException("no"); }, new Dictionary<string, StreamAddress> { ["1"] = known })("1");
        for (int i = 0; i < 20; i++) await Assert.ThrowsAsync<ToolException>(() => source(known, CancellationToken.None));
        Assert.Equal(1, asked);
        Assert.Same(known, await source(null, CancellationToken.None));
    }

    // ---- Fragments that don't say how long they are ----

    [Fact]
    public void The_times_of_a_webm_fragment_are_read_from_its_packets()
    {
        Assert.Equal((7000.067, 7001.067), CutPlanner.ParsePackets("7000.067000,0.033000\r\n7001.034000,0.033000\r\n"));
        // The last one often has no length, and pictures needn't be in order.
        var (start, end) = CutPlanner.ParsePackets("10.0,N/A\n10.4,N/A\n10.2,N/A\n10.6,N/A\n10.8,N/A\n");
        Assert.Equal(10, start);
        Assert.Equal(11, end, 6);
        Assert.Throws<ToolException>(() => CutPlanner.ParsePackets(""));
        Assert.Throws<ToolException>(() => CutPlanner.ParsePackets("N/A,N/A"));
    }

    // ---- Several files over the same connections ----

    sealed class Files : HttpMessageHandler
    {
        public static byte[] Bytes(string name) => [.. Enumerable.Range(0, PieceFile.PieceSize * 2 + 1000).Select(i => (byte)(i * 7 + name[0]))];
        readonly ConcurrentDictionary<string, byte[]> _all = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var bytes = _all.GetOrAdd(request.RequestUri!.AbsolutePath.Trim('/'), Bytes);
            var range = request.Headers.Range!.Ranges.Single();
            int from = (int)range.From!.Value, to = (int)Math.Min(range.To!.Value, bytes.Length - 1);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(bytes, from, to - from + 1) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, bytes.Length);
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task Files_fetched_together_each_get_their_own_bytes()
    {
        using var http = new HttpClient(new Files());
        Task<PieceFile> Open(string name) => PieceFile.OpenAsync(http, (_, _) => Task.FromResult(Address("https://x/" + name)), Path.Combine(_dir, name), CancellationToken.None, TimeSpan.Zero);
        var files = await Task.WhenAll(Open("v"), Open("a"));
        long received = 0;
        await PieceFile.FetchAllAsync(files.Select(f => (f, ByteRange.All)), n => Interlocked.Add(ref received, n), CancellationToken.None);
        foreach (var f in files) f.Dispose();
        Assert.Equal(Files.Bytes("v"), File.ReadAllBytes(Path.Combine(_dir, "v")));
        Assert.Equal(Files.Bytes("a"), File.ReadAllBytes(Path.Combine(_dir, "a")));
        Assert.Equal(2 * (PieceFile.PieceSize + 1000), received);
    }

    // ---- Recording a live stream from its start ----

    /// <summary>A live stream of 2-second fragments. Every answer says how far it has got, also that a fragment isn't there.</summary>
    sealed class Live : HttpMessageHandler
    {
        public int Head = 300, Oldest;
        public readonly ConcurrentQueue<int> Asked = new();
        public Func<string, int, HttpResponseMessage?> Misbehave = (_, _) => null;
        int _now, _most;
        public int MostAtOnce => _most;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!;
            string stream = url.AbsolutePath.Trim('/');
            var sq = url.Query.Split("sq=");
            int? number = sq.Length > 1 ? int.Parse(sq[1], CultureInfo.InvariantCulture) : null;
            int now = Interlocked.Increment(ref _now);
            InterlockedMax(ref _most, now);
            try { await Task.Delay(1, ct); }
            finally { Interlocked.Decrement(ref _now); }
            if (number is int n)
            {
                Asked.Enqueue(n);
                if (Misbehave(stream, n) is { } odd) return odd;
            }
            bool there = number is null || (number >= Oldest && number <= Head);
            return Say(new HttpResponseMessage(there ? HttpStatusCode.OK : HttpStatusCode.NotFound) { Content = new StringContent(there ? $"{stream}{number};" : "") });
        }

        public HttpResponseMessage Say(HttpResponseMessage response)
        {
            response.Headers.Add("X-Head-Seqnum", Head.ToString(CultureInfo.InvariantCulture));
            response.Headers.Add("X-Head-Time-Millis", (Head * 2000L).ToString(CultureInfo.InvariantCulture));
            return response;
        }

        static void InterlockedMax(ref int most, int value)
        {
            for (int seen = most; value > seen && Interlocked.CompareExchange(ref most, value, seen) is var was && was != seen; seen = was) { }
        }
    }

    static readonly string[] Names = ["v", "a"];

    Task<LiveCatchUp> Open(HttpClient http, Func<bool> isLive) => LiveCatchUp.OpenAsync(http,
        [.. Names.Select(n => ((AddressSource)((_, _) => Task.FromResult(Address("https://x/" + n + "?x=1"))), Path.Combine(_dir, $"rec.f{n}.mp4")))],
        _ => Task.FromResult(isLive()), CancellationToken.None, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(50));

    /// <summary>Holds an answer back until the recording has begun, so that there is something in it however slow the disk is.</summary>
    void WaitForTheRecordingToBegin() => Assert.True(SpinWait.SpinUntil(() => Names.All(n =>
    {
        using var file = new FileStream(Path.Combine(_dir, $"rec.f{n}.mp4"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return file.Length > 0;
    }), TimeSpan.FromSeconds(20)));

    string Recorded(string stream) => File.ReadAllText(Path.Combine(_dir, $"rec.f{stream}.mp4"));
    static string Expected(string stream, int first, int last, params int[] without) =>
        string.Concat(Enumerable.Range(first, last - first + 1).Except(without).Select(n => $"{stream}{n};"));

    [Fact]
    public async Task A_stream_is_recorded_from_its_start_over_many_connections_until_it_ends()
    {
        var server = new Live();
        using var http = new HttpClient(server);
        int asked = 0;
        // The stream goes on for a while after the recording has caught up, then ends.
        using var live = await Open(http, () =>
        {
            if (++asked > 1) return false;
            server.Head += 25;
            return true;
        });
        Assert.InRange(live.Behind.TotalSeconds, 599, 660);
        Assert.Null(await live.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(Expected("v", 0, 325), Recorded("v"));
        Assert.Equal(Expected("a", 0, 325), Recorded("a"));
        Assert.Equal(Recorded("v").Length + Recorded("a").Length, live.Bytes);
        Assert.InRange(server.MostAtOnce, 8, FragmentStream.Connections + 2);
        Assert.InRange(live.Behind.TotalSeconds, 0, 30);
        // Only the recording is left.
        Assert.Equal(["rec.fa.mp4", "rec.fv.mp4"], Directory.GetFiles(_dir).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Stopping_keeps_what_was_recorded_with_picture_and_sound_in_step()
    {
        using var stop = new CancellationTokenSource();
        var server = new Live { Head = 5000 };
        server.Misbehave = (_, n) =>
        {
            if (n != 200) return null;
            WaitForTheRecordingToBegin();
            stop.Cancel();
            return null;
        };
        using var http = new HttpClient(server);
        using var live = await Open(http, () => true);
        Assert.Null(await live.RunAsync(stop.Token).WaitAsync(TimeSpan.FromSeconds(30)));
        int count = Recorded("v").Count(c => c == ';');
        Assert.InRange(count, 1, 1000);
        // Recorded up to the first fragment that one of the streams didn't have yet, and no less.
        Assert.False(Names.Select((_, i) => File.Exists(Path.Combine(_dir, $"piece-{i}.sq{count}"))).All(there => there));
        Assert.Equal(Expected("v", 0, count - 1), Recorded("v"));
        Assert.Equal(Expected("a", 0, count - 1), Recorded("a"));
    }

    [Fact]
    public async Task A_fragment_that_does_not_exist_is_left_out()
    {
        var server = new Live();
        server.Misbehave = (stream, n) => stream == "v" && n == 7 ? server.Say(new HttpResponseMessage(HttpStatusCode.NotFound)) : null;
        using var http = new HttpClient(server);
        using var live = await Open(http, () => false);
        Assert.Null(await live.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(Expected("v", 0, 300, 7), Recorded("v"));
        Assert.Equal(Expected("a", 0, 300), Recorded("a"));
    }

    [Fact]
    public async Task A_connection_that_comes_back_does_not_end_the_recording()
    {
        var server = new Live();
        int broken = 0;
        // Each fragment is asked for 6 times before it counts as trouble. These 6 use up 36, and the rest is the wait for the connection.
        server.Misbehave = (_, n) => n is >= 100 and < 103 && Interlocked.Increment(ref broken) < 50 ? throw new HttpRequestException("reset") : null;
        using var http = new HttpClient(server);
        using var live = await Open(http, () => false);
        Assert.Null(await live.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.True(broken >= 50);
        Assert.Equal(Expected("v", 0, 300), Recorded("v"));
        Assert.Equal(Expected("a", 0, 300), Recorded("a"));
    }

    [Fact]
    public async Task Fragments_that_come_at_once_are_not_asked_for_too_fast()
    {
        using var http = new HttpClient(new Live());
        // A tenth of the usual pause makes that 600 a second.
        var stream = FragmentStream.Known(http, (_, _) => Task.FromResult(Address("https://x/v?x=1")), Path.Combine(_dir, "v"), 300, TimeSpan.FromMilliseconds(100));
        var clock = Stopwatch.StartNew();
        await Parallel.ForEachAsync(Enumerable.Range(0, 301), new ParallelOptions { MaxDegreeOfParallelism = FragmentStream.Connections },
            async (n, ct) => await stream.FetchAsync(n, null, ct));
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(480), $"{clock.Elapsed}");
    }

    [Fact]
    public async Task Being_asked_to_slow_down_does_not_cost_a_new_address()
    {
        int left = 0, renewed = 0;
        var server = new Live();
        server.Misbehave = (_, _) => left-- > 0 ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : null;
        using var http = new HttpClient(server);
        AddressSource address = (refused, _) => { if (refused is not null) renewed++; return Task.FromResult(Address("https://x/v?x=1")); };
        var stream = FragmentStream.Known(http, address, Path.Combine(_dir, "v"), 300, TimeSpan.Zero);
        left = 2;
        await stream.FetchAsync(5, null, CancellationToken.None);
        Assert.True(stream.Has(5));
        Assert.Equal(0, renewed);
        // When it goes on, the whole queue waits, as after any other sign of too many requests.
        left = int.MaxValue;
        Assert.True(ErrorText.HitsEveryVideo(await Assert.ThrowsAsync<ToolException>(() => stream.FetchAsync(6, null, CancellationToken.None))));
    }

    [Fact]
    public async Task What_came_in_before_a_refusal_is_kept()
    {
        var server = new Live();
        server.Misbehave = (_, n) =>
        {
            if (n != 150) return null;
            WaitForTheRecordingToBegin();
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        };
        using var http = new HttpClient(server);
        using var live = await Open(http, () => true);
        Assert.Contains("403", (await live.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)))!.Message);
        int count = Recorded("a").Count(c => c == ';');
        Assert.InRange(count, 1, 150);
        Assert.Equal(Expected("a", 0, count - 1), Recorded("a"));
        Assert.Equal(Expected("v", 0, count - 1), Recorded("v"));
    }

    [Theory]
    [InlineData(1_000_000, 900_123)] // Less than 120 hours are kept.
    [InlineData(1_000_000, 100)]     // More than that, but no more is taken.
    [InlineData(50, 37)]
    public async Task A_recording_begins_at_the_oldest_fragment_there_is(int head, int oldest)
    {
        var server = new Live { Head = head, Oldest = oldest };
        using var http = new HttpClient(server);
        using var live = await Open(http, () => false);
        int first = Math.Max(oldest, head - 120 * 3600 / 2);
        Assert.InRange(server.Asked.Count, 1, 120);
        Assert.InRange(live.Behind.TotalSeconds, (head - first) * 2, (head - first) * 2 + 30);
    }

    [Fact]
    public async Task A_missing_fragment_does_not_ask_for_a_new_address()
    {
        var server = new Live();
        using var http = new HttpClient(server);
        int renewed = 0;
        var stream = FragmentStream.Known(http, (refused, _) => { if (refused is not null) renewed++; return Task.FromResult(Address("https://x/v?x=1")); },
            Path.Combine(_dir, "v"), 300, TimeSpan.Zero);
        await Assert.ThrowsAsync<MissingFragmentException>(() => stream.FetchAsync(400, null, CancellationToken.None));
        Assert.Equal(0, renewed);
        Assert.False(stream.Has(400));
    }
}
