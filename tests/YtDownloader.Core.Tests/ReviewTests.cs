using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using YtDownloader.Core;

namespace YtDownloader.Core.Tests;

/// <summary>One test for each mistake that was found when the whole app was reviewed.</summary>
public sealed class ReviewTests : IDisposable
{
    readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ytd-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    static StreamAddress Address(string url) => new(url, new Dictionary<string, string>());

    // ---- Addresses that came with the video ----

    [Fact]
    public void The_addresses_of_the_streams_are_read_with_the_video()
    {
        const string json = """
            {
              "id": "abc", "title": "T", "duration": 10, "webpage_url": "https://www.youtube.com/watch?v=abc",
              "formats": [
                { "format_id": "137", "ext": "mp4", "vcodec": "avc1.640028", "acodec": "none", "width": 1920, "height": 1080,
                  "url": "https://r1.googlevideo.com/videoplayback?expire=1999999999&id=1", "http_headers": { "User-Agent": "UA" } },
                { "format_id": "140", "ext": "m4a", "vcodec": "none", "acodec": "mp4a.40.2", "url": "https://r1.googlevideo.com/videoplayback?id=2" },
                { "format_id": "999", "ext": "mp4", "vcodec": "avc1", "acodec": "none", "url": "file:///etc/passwd" },
                7
              ]
            }
            """;
        var info = YtDlpJson.Parse(json).Video!;
        Assert.Equal(3, info.Formats.Count);
        Assert.Equal(["137", "140"], info.Addresses!.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("UA", info.Addresses["137"].Headers["user-agent"]);
        Assert.Empty(info.Addresses["140"].Headers);
    }

    [Theory]
    [InlineData("https://x/videoplayback?expire=1000&id=1", 2000, true)]
    [InlineData("https://x/videoplayback?expire=1000&id=1", 500, false)]
    [InlineData("https://x/videoplayback/expire/1000/id/1", 2000, true)]
    [InlineData("https://x/videoplayback?id=1&expire=1000", 2000, true)]
    [InlineData("https://x/videoplayback?notexpire=1000", 2000, false)]
    [InlineData("https://x/videoplayback?id=1", 2000, false)]
    public void An_address_says_when_it_stops_working(string url, long now, bool expired) =>
        Assert.Equal(expired, Address(url).ExpiresBefore(DateTimeOffset.FromUnixTimeSeconds(now)));

    [Fact]
    public void Only_addresses_that_still_work_for_a_while_are_used()
    {
        long Soon(TimeSpan t) => DateTimeOffset.UtcNow.Add(t).ToUnixTimeSeconds();
        var known = new Dictionary<string, StreamAddress>
        {
            ["1"] = Address($"https://x/?expire={Soon(TimeSpan.FromHours(5))}"),
            ["2"] = Address($"https://x/?expire={Soon(TimeSpan.FromMinutes(5))}"),
        };
        Assert.Same(known, StreamSources.Usable(known, ["1"]));
        Assert.Null(StreamSources.Usable(known, ["1", "2"]));
        Assert.Null(StreamSources.Usable(known, ["1", "3"]));
        Assert.Null(StreamSources.Usable(null, ["1"]));
    }

    [Fact]
    public async Task Known_addresses_are_used_until_one_is_refused()
    {
        int asked = 0;
        var known = new Dictionary<string, StreamAddress> { ["1"] = Address("https://old/1") };
        var address = StreamSources.Renewing(_ =>
        {
            asked++;
            return Task.FromResult(new Dictionary<string, StreamAddress> { ["1"] = Address("https://new/1"), ["2"] = Address("https://new/2") });
        }, known);

        var first = await address("1")(null, CancellationToken.None);
        Assert.Equal("https://old/1", first.Url);
        Assert.Equal(0, asked);

        // A stream that wasn't known yet is asked for.
        Assert.Equal("https://new/2", (await address("2")(null, CancellationToken.None)).Url);
        Assert.Equal(1, asked);

        // The set that came then is used from there on, and an address that was refused before it came isn't asked for again.
        Assert.Equal("https://new/1", (await address("1")(first, CancellationToken.None)).Url);
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task A_stream_that_is_not_returned_says_so()
    {
        var address = StreamSources.Renewing(_ => Task.FromResult(new Dictionary<string, StreamAddress>()));
        await Assert.ThrowsAsync<ToolException>(() => address("1")(null, CancellationToken.None));
    }

    // ---- Cutting ----

    [Fact]
    public void A_section_to_the_listed_end_reaches_the_real_end()
    {
        Assert.Equal(TimeRange.OpenEnd, CutPlanner.ToTheEnd(new TimeRange(10, 600), 600).End);
        Assert.Equal(TimeRange.OpenEnd, CutPlanner.ToTheEnd(new TimeRange(10, 600), 599.9995).End);
        Assert.Equal(599, CutPlanner.ToTheEnd(new TimeRange(10, 599), 600).End);
        Assert.Equal(600, CutPlanner.ToTheEnd(new TimeRange(10, 600), null).End);
    }

    // ---- File names ----

    [Theory]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("Com1 ", "_Com1")]
    [InlineData("LPT¹", "_LPT¹")]
    [InlineData("aux.", "_aux")]
    [InlineData("Console", "Console")]
    [InlineData("CONTROL.mp4", "CONTROL.mp4")]
    [InlineData("  a:b?  c  ", "a b c")]
    [InlineData("...", "video")]
    public void A_title_never_makes_a_name_windows_keeps_for_itself(string title, string name) =>
        Assert.Equal(name, FileNames.Build(title, null));

    // ---- Subtitles ----

    [Fact]
    public void Subtitles_of_an_odd_shape_are_read_as_far_as_they_go()
    {
        const string json = """
            { "events": [
                { "tStartMs": "x", "dDurationMs": 100, "segs": [ { "utf8": "wrong start" } ] },
                5,
                { "tStartMs": 1000, "dDurationMs": 500, "segs": [ { "utf8": "Hi" }, { "utf8": 3 }, 4 ] },
                { "tStartMs": 0, "dDurationMs": 1, "segs": null },
                { "tStartMs": 2000 }
            ] }
            """;
        var cue = Assert.Single(Subtitles.Parse(json));
        Assert.Equal(new SubtitleCue(1, 1.5, "Hi"), cue);
        Assert.Empty(Subtitles.Parse("[]"));
        Assert.Empty(Subtitles.Parse("""{ "events": 3 }"""));
    }

    // ---- Helper programs ----

    sealed class SilentServer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.Delay(Timeout.Infinite, ct).ContinueWith<HttpResponseMessage>(_ => throw new TaskCanceledException(), TaskScheduler.Default);
    }

    [Fact]
    public async Task A_first_run_download_that_gets_no_answer_is_a_failure_and_not_a_cancel()
    {
        using var http = new HttpClient(new SilentServer()) { Timeout = TimeSpan.FromMilliseconds(50) };
        var setup = new ToolSetup(http, _dir);
        var destination = Path.Combine(_dir, "tools", "x.exe");
        var error = await Assert.ThrowsAsync<ToolException>(() =>
            setup.DownloadCheckedAsync("X", "https://x/x.exe", "https://x/sums", _ => "00", destination, null, CancellationToken.None));
        Assert.Contains("Couldn't download X", error.Message);
        Assert.False(File.Exists(destination));

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            setup.DownloadCheckedAsync("X", "https://x/x.exe", "https://x/sums", _ => "00", destination, null, cancelled.Token));
    }

    sealed class FileServer(byte[] file, string sums) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.AbsolutePath.EndsWith("sums", StringComparison.Ordinal) ? new StringContent(sums) : new ByteArrayContent(file),
            });
    }

    [Fact]
    public async Task A_download_is_only_kept_when_it_matches_its_checksum()
    {
        byte[] file = Encoding.ASCII.GetBytes("program");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file));
        var destination = Path.Combine(_dir, "tools", "x.exe");

        using (var http = new HttpClient(new FileServer(file, $"{hash}  x.exe\n")))
            await new ToolSetup(http, _dir).DownloadCheckedAsync("X", "https://x/x.exe", "https://x/sums", s => ToolSetup.FindChecksum(s, "x.exe"), destination, null, CancellationToken.None);
        Assert.Equal(file, File.ReadAllBytes(destination));

        File.Delete(destination);
        using (var http = new HttpClient(new FileServer(file, $"{new string('0', 64)}  x.exe\n")))
        {
            await Assert.ThrowsAsync<ToolException>(() => new ToolSetup(http, _dir).DownloadCheckedAsync(
                "X", "https://x/x.exe", "https://x/sums", s => ToolSetup.FindChecksum(s, "x.exe"), destination, null, CancellationToken.None));
        }
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "tools")));
    }

    [Theory]
    [InlineData("v24.11.1", 24)]
    [InlineData("deno 2.5.6 (stable, release, x86_64-pc-windows-msvc)", 2)]
    [InlineData("", 0)]
    [InlineData(null, 0)]
    [InlineData("v99999999999.1", 0)]
    public void A_version_number_is_read_without_failing(string? text, int major) => Assert.Equal(major, ToolSetup.ParseMajor(text));

    [Fact]
    public async Task A_cancelled_program_is_ended_at_once()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProcessRunner.RunAsync("ping", ["-n", "30", "127.0.0.1"], ct: stop.Token));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"Took {clock.Elapsed}");
    }

    // ---- Parts of live streams ----

    /// <summary>Serves numbered fragments. Some numbers can be missing.</summary>
    sealed class FragmentServer(Func<int, bool>? missing = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var query = request.RequestUri!.Query;
            int number = int.Parse(query.Split("sq=")[1], CultureInfo.InvariantCulture);
            string stream = query.Contains("itag=1", StringComparison.Ordinal) ? "v" : "a";
            return Task.FromResult(missing?.Invoke(number) == true
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{stream}{number};") });
        }
    }

    static Func<string, AddressSource> Streams() => StreamSources.Renewing(_ => Task.FromResult(new Dictionary<string, StreamAddress>
    {
        ["1"] = Address("https://x/live?itag=1"),
        ["2"] = Address("https://x/live?itag=2"),
    }));

    [Fact]
    public async Task A_part_of_a_live_stream_is_fetched_in_order_for_each_stream()
    {
        using var http = new HttpClient(new FragmentServer());
        var live = new LiveSectionDownloader(new ToolPaths("yt-dlp", "ffmpeg", "ffprobe"), http);
        var address = Streams();
        string video = Path.Combine(_dir, "1.mp4"), audio = Path.Combine(_dir, "2.m4a");
        var reports = new List<DownloadProgress>();
        await live.FetchAsync([(address("1"), video), (address("2"), audio)], 3, 40, new SyncProgress(reports.Add), CancellationToken.None, TimeSpan.Zero);
        Assert.Equal(string.Concat(Enumerable.Range(3, 38).Select(n => $"v{n};")), File.ReadAllText(video));
        Assert.Equal(string.Concat(Enumerable.Range(3, 38).Select(n => $"a{n};")), File.ReadAllText(audio));
        Assert.Equal(["1.mp4", "2.m4a"], Directory.GetFiles(_dir).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal));
        Assert.NotEmpty(reports);
        Assert.All(reports, r => Assert.InRange(r.Fraction ?? 0, 0, DownloadProgress.DownloadShare));
    }

    [Fact]
    public async Task A_part_of_a_live_stream_that_is_gone_says_how_far_back_streams_go()
    {
        using var http = new HttpClient(new FragmentServer(n => n == 5));
        var live = new LiveSectionDownloader(new ToolPaths("yt-dlp", "ffmpeg", "ffprobe"), http);
        var address = Streams();
        var error = await Assert.ThrowsAsync<ToolException>(() =>
            live.FetchAsync([(address("1"), Path.Combine(_dir, "1.mp4"))], 3, 8, null, CancellationToken.None, TimeSpan.Zero));
        Assert.Contains("120 hours", error.Message);
    }

    /// <summary>Reports at once, on the thread that reports, so a test sees every report by the time the work is done.</summary>
    sealed class SyncProgress(Action<DownloadProgress> report) : IProgress<DownloadProgress>
    {
        readonly Lock _lock = new();

        public void Report(DownloadProgress value)
        {
            lock (_lock) report(value);
        }
    }

    // ---- The error log ----

    [Fact]
    public void Errors_are_logged_and_the_log_stays_small()
    {
        var log = Path.Combine(_dir, "logs", "errors.log");
        ErrorLog.Write(new InvalidOperationException("first problem"), log);
        var text = File.ReadAllText(log);
        Assert.Contains("InvalidOperationException", text);
        Assert.Contains("first problem", text);

        File.WriteAllText(log, new string('x', 300 << 10));
        ErrorLog.Write(new InvalidOperationException("second problem"), log);
        Assert.InRange(new FileInfo(log).Length, 1, 200 << 10);
        Assert.Contains("second problem", File.ReadAllText(log));
    }

    [Fact]
    public void A_log_that_cannot_be_written_is_no_reason_to_fail()
    {
        var blocked = Path.Combine(_dir, "blocked");
        Directory.CreateDirectory(Path.Combine(blocked, "errors.log"));
        ErrorLog.Write(new InvalidOperationException("x"), Path.Combine(blocked, "errors.log"));
    }

    // ---- Small things ----

    [Theory]
    [InlineData(double.NaN, "0:00:00")]
    [InlineData(double.PositiveInfinity, "0:00:00")]
    [InlineData(-5, "0:00:00")]
    [InlineData(3725.9, "1:02:05")]
    public void A_time_is_always_shown_as_a_time(double seconds, string text) => Assert.Equal(text, Timecode.Format(seconds));

    [Fact]
    public void A_progress_line_with_an_endless_wait_has_no_time_left()
    {
        var line = ProgressLine.TryParse("YTDL|100|1000|NA|10.5|1e300");
        Assert.NotNull(line);
        Assert.Null(line.Eta);
        Assert.Null(ProgressLine.TryParse("YTDL|NaN|1000|NA|10|5"));
    }
}
