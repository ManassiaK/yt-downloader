using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using YtDownloader.Core;

namespace YtDownloader.Core.Tests;

/// <summary>Recording a stream that is live, and saving a part of it that has aired, up to the saved file.</summary>
public sealed class LiveTests : IDisposable
{
    readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ytd-" + Guid.NewGuid().ToString("N"))).FullName;
    readonly Scenario _tools;
    readonly Stream _stream = new();
    readonly HttpClient _http;

    public LiveTests()
    {
        _tools = new Scenario(Path.Combine(_dir, "yt-dlp"));
        _http = new HttpClient(_stream);
    }

    public void Dispose()
    {
        _http.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    string Saved => Path.Combine(_dir, "saved");

    /// <summary>A live stream that has got to fragment 10, each of 5 seconds.</summary>
    sealed class Stream : HttpMessageHandler
    {
        public const int Head = 10;
        public readonly ConcurrentQueue<string> Asked = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!;
            string name = url.AbsolutePath.Trim('/') + url.Query.Split("sq=").ElementAtOrDefault(1);
            Asked.Enqueue(name);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{name};") };
            response.Headers.Add("X-Head-Seqnum", Head.ToString(CultureInfo.InvariantCulture));
            response.Headers.Add("X-Head-Time-Millis", (Head * 5000).ToString(CultureInfo.InvariantCulture));
            return Task.FromResult(response);
        }
    }

    const string Url = "https://www.youtube.com/watch?v=live";

    static string Json(string state) => $$"""
        {"id":"live","title":"Stream","live_status":"{{state}}","webpage_url":"{{Url}}","thumbnail":"https://img.test/cover","formats":[
          {"format_id":"299","ext":"mp4","vcodec":"avc1","acodec":"none","width":1920,"height":1080,"protocol":"http_dash_segments","url":"https://live.test/v?x=1"},
          {"format_id":"140","ext":"m4a","vcodec":"none","acodec":"mp4a","protocol":"http_dash_segments","url":"https://live.test/a?x=1"}]}
        """;

    Task<DownloadResult> Record(LiveStart start, CancellationToken stop, Action<LiveProgress>? progress = null) =>
        new LiveRecorder(_tools.Tools, _http).RunAsync(YtDlpJson.Parse(Json("is_live")).Video!, QualityPreference.Best, start, Saved, progress is null ? null : new SyncProgress<LiveProgress>(progress), stop);

    static string Fragments(string stream, int first, int last) => string.Concat(Enumerable.Range(first, last - first + 1).Select(n => $"{stream}{n};"));

    // ---- Recording ----

    [Fact]
    public async Task A_recording_from_the_start_has_everything_that_aired()
    {
        _tools.Answer("video-from-start", Json("is_live"));
        using var stop = new CancellationTokenSource();
        // The recording has caught up once it isn't behind by more than what is airing.
        var result = await Record(LiveStart.Beginning, stop.Token, p => { if (p.Behind < TimeSpan.FromSeconds(10)) stop.Cancel(); });
        Assert.Null(result.Note);
        Assert.Equal(["Stream.mkv"], Directory.GetFileSystemEntries(Saved).Select(f => Path.GetFileName(f)));
        var file = File.ReadAllText(result.Path);
        // The newest one may not be finished yet.
        Assert.Contains($"<{Fragments("v", 0, Stream.Head - 1)}>", file);
        Assert.Contains($"<{Fragments("a", 0, Stream.Head - 1)}>", file);
        Assert.Contains("title=Stream", file);
        Assert.Equal(["video-from-start"], _tools.Calls);
    }

    [Fact]
    public async Task What_cannot_be_recorded_from_its_start_here_is_left_to_yt_dlp()
    {
        _tools.Fail("video-from-start", "ERROR: not this one");
        _tools.Save("download-from-start", "rec.mp4", Encoding.ASCII.GetBytes("recorded by yt-dlp"));
        var result = await Record(LiveStart.Beginning, CancellationToken.None);
        Assert.Equal(["video-from-start", "download-from-start"], _tools.Calls);
        Assert.Contains("<recorded by yt-dlp>", File.ReadAllText(result.Path));
    }

    [Fact]
    public async Task Too_many_requests_do_not_lead_to_another_try()
    {
        _tools.Fail("video-from-start", "ERROR: HTTP Error 429: Too Many Requests");
        Assert.True(ErrorText.HitsEveryVideo(await Assert.ThrowsAsync<ToolException>(() => Record(LiveStart.Beginning, CancellationToken.None))));
        Assert.Equal(["video-from-start"], _tools.Calls);
        Assert.Empty(Directory.GetFileSystemEntries(Saved));
    }

    [Fact]
    public async Task Stopping_a_recording_saves_it()
    {
        _tools.Save("download", "rec.mp4.part", Encoding.ASCII.GetBytes("recorded so far"));
        _tools.RecordUntilStopped();
        using var stop = new CancellationTokenSource();
        var result = await Record(LiveStart.Now, stop.Token, p => { if (p.Bytes >= "recorded so far".Length) stop.Cancel(); });
        Assert.Null(result.Note);
        Assert.Contains("<recorded so far>", File.ReadAllText(result.Path));
        Assert.Equal(["Stream.mkv"], Directory.GetFileSystemEntries(Saved).Select(f => Path.GetFileName(f)));
    }

    [Fact]
    public async Task A_recording_that_never_began_says_why()
    {
        _tools.Fail("download", "ERROR: the stream is offline");
        Assert.Contains("the stream is offline", (await Assert.ThrowsAsync<ToolException>(() => Record(LiveStart.Now, CancellationToken.None))).Message);
        Assert.Empty(Directory.GetFileSystemEntries(Saved));
    }

    // ---- A part that aired already ----

    Task<DownloadResult> SavePart(AiredRange aired) =>
        new LiveSectionDownloader(_tools.Tools, _http).RunAsync(Url, "Stream", QualityPreference.Best, aired, Saved);

    [Fact]
    public async Task A_part_that_aired_is_saved_under_the_time_it_aired_at()
    {
        _tools.Answer("video-from-start", Json("is_live"));
        var now = DateTimeOffset.Now;
        var aired = new AiredRange(now.AddSeconds(-20.5), now.AddSeconds(-10.5));
        var result = await SavePart(aired);
        Assert.Null(result.Note);
        Assert.Equal(string.Create(CultureInfo.InvariantCulture, $"Stream [{aired.From:HH.mm.ss}-{aired.To:HH.mm.ss}].mp4"), Path.GetFileName(result.Path));
        Assert.Single(Directory.GetFileSystemEntries(Saved));
        // Each is 5 seconds long, so 20.5 seconds ago was number 6 and 10.5 seconds ago number 8. One more in front makes up for the delay.
        var file = File.ReadAllText(result.Path);
        Assert.Contains($"<{Fragments("v", 5, 8)}>", file);
        Assert.Contains($"<{Fragments("a", 5, 8)}>", file);
    }

    [Fact]
    public async Task A_part_of_a_stream_that_has_ended_says_what_to_do()
    {
        _tools.Answer("video-from-start", Json("was_live"));
        var now = DateTimeOffset.Now;
        Assert.Contains("has ended", (await Assert.ThrowsAsync<ToolException>(() => SavePart(new AiredRange(now.AddMinutes(-2), now.AddMinutes(-1))))).Message);
        Assert.Empty(Directory.GetFileSystemEntries(Saved));
    }
}
