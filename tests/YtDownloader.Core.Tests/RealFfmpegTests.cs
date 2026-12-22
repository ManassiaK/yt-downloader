using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using YtDownloader.Core;

namespace YtDownloader.Core.Tests;

/// <summary>A test that needs ffmpeg. It is shown as skipped on a PC without it.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class FfmpegFactAttribute : FactAttribute
{
    static readonly bool Installed = new[] { "ffmpeg.exe", "ffprobe.exe" }.All(program =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Any(folder => File.Exists(Path.Combine(folder.Trim(), program))));

    public FfmpegFactAttribute()
    {
        if (!Installed) Skip = "ffmpeg isn't installed.";
    }
}

/// <summary>A minute of video and sound made by ffmpeg, served over a real connection because ffprobe reads it too.</summary>
public sealed class VideoOnAServer : IAsyncLifetime, IDisposable
{
    readonly HttpListener _listener = new();
    readonly ConcurrentQueue<long> _pieces = new();

    public string Folder { get; } = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ytd-" + Guid.NewGuid().ToString("N"))).FullName;
    public string Address { get; private set; } = "";

    /// <summary>Which pieces of the picture were fetched by the app. What ffprobe reads to look something up isn't counted.</summary>
    public IEnumerable<long> Pieces => _pieces.Order();
    public void Forget() => _pieces.Clear();

    public long SizeOf(string name) => new FileInfo(Path.Combine(Folder, name)).Length;

    public async Task InitializeAsync()
    {
        if (new FfmpegFactAttribute().Skip is not null) return;
        // Noise makes it large, about 25 MB. A keyframe every 2 seconds.
        var made = await ProcessRunner.RunAsync("ffmpeg",
        [
            "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=30:d=60,noise=alls=60:allf=t", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=60",
            "-map", "0:v", "-c:v", "libx264", "-preset", "ultrafast", "-b:v", "3500k", "-g", "60", "-keyint_min", "60", "-sc_threshold", "0", "-pix_fmt", "yuv420p",
            "-movflags", "+faststart", Path.Combine(Folder, "v.mp4"),
            "-map", "1:a", "-c:a", "aac", "-movflags", "+faststart", Path.Combine(Folder, "a.m4a"),
            "-map", "1:a", "-c:a", "libopus", Path.Combine(Folder, "o.webm"),
            "-map", "0:v", "-frames:v", "1", Path.Combine(Folder, "cover.png"),
        ]);
        Assert.True(made.ExitCode == 0, made.StdErr);

        using (var free = new TcpListener(IPAddress.Loopback, 0))
        {
            free.Start();
            Address = $"http://localhost:{((IPEndPoint)free.LocalEndpoint).Port}/";
        }
        _listener.Prefixes.Add(Address);
        _listener.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                _ = Task.Run(() => AnswerAsync(context));
            }
        });
    }

    async Task AnswerAsync(HttpListenerContext context)
    {
        try
        {
            using var response = context.Response;
            using var file = File.OpenRead(Path.Combine(Folder, Path.GetFileName(context.Request.Url!.AbsolutePath)));
            long from = 0, to = file.Length - 1;
            if (context.Request.Headers["Range"] is { } range)
            {
                var ends = range["bytes=".Length..].Split('-');
                from = long.Parse(ends[0], CultureInfo.InvariantCulture);
                if (ends[1].Length > 0) to = Math.Min(to, long.Parse(ends[1], CultureInfo.InvariantCulture));
                response.StatusCode = (int)HttpStatusCode.PartialContent;
                response.Headers["Content-Range"] = $"bytes {from}-{to}/{file.Length}";
                // The app asks for whole pieces, and ffprobe for all from a place on.
                if (ends[1].Length > 0 && context.Request.Url.AbsolutePath == "/v.mp4") _pieces.Enqueue(from / PieceFile.PieceSize);
            }
            response.Headers["Accept-Ranges"] = "bytes";
            response.ContentLength64 = to - from + 1;
            file.Position = from;
            var buffer = new byte[1 << 16];
            for (long left = to - from + 1; left > 0;)
            {
                int read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(left, buffer.Length)));
                await response.OutputStream.WriteAsync(buffer.AsMemory(0, read));
                left -= read;
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException or InvalidOperationException) { } // ffprobe hangs up once it knows enough.
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        _listener.Close();
        Directory.Delete(Folder, recursive: true);
    }
}

/// <summary>Downloads that are cut and joined by the real ffmpeg, so that what is saved can be checked as the video it is.</summary>
public sealed class RealFfmpegTests(VideoOnAServer server) : IClassFixture<VideoOnAServer>, IDisposable
{
    readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ytd-" + Guid.NewGuid().ToString("N"))).FullName;
    readonly HttpClient _http = new();

    public void Dispose()
    {
        _http.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    MediaInfo Info() => new("abc", "Clip = 1", "Channel", 60, LiveState.NotLive, "https://www.youtube.com/watch?v=abc", server.Address + "cover.png",
        [new Chapter("One", 0, 30), new Chapter("Two", 30, 60)],
        [
            new("137", "mp4", 640, 360, 30, "avc1.64001e", null, 3500, server.SizeOf("v.mp4"), "https", "SDR", null, -1),
            new("140", "m4a", null, null, null, null, "mp4a.40.2", 70, server.SizeOf("a.m4a"), "https", null, 2, -1),
            new("251", "webm", null, null, null, null, "opus", 90, server.SizeOf("o.webm"), "https", null, 2, -1),
        ],
        Addresses: new[] { ("137", "v.mp4"), ("140", "a.m4a"), ("251", "o.webm") }
            .ToDictionary(a => a.Item1, a => new StreamAddress(server.Address + a.Item2, new Dictionary<string, string> { ["User-Agent"] = "UA" })));

    async Task<string> Save(QualityKind quality, TimeRange? range = null, CutMode cut = CutMode.Lossless, SubtitleTrack? subtitles = null)
    {
        var info = Info();
        var tools = new Scenario(Path.Combine(_dir, "yt-dlp"));
        tools.Save("subtitles", "subs.en.json3", Encoding.UTF8.GetBytes("""{"events":[{"tStartMs":43000,"dDurationMs":2000,"segs":[{"utf8":"Hello"}]}]}"""));
        var result = await new Downloader(tools.Tools with { Ffmpeg = "ffmpeg", Ffprobe = "ffprobe" }, _http)
            .RunAsync(new DownloadRequest(info, QualityCatalog.Resolve(QualityCatalog.Build(info), new QualityPreference(quality)), range, cut, Path.Combine(_dir, "saved"), subtitles));
        Assert.Null(result.Note);
        Assert.Empty(tools.Calls.Except(["subtitles"]));
        // Every frame of it can be played.
        var played = await ProcessRunner.RunAsync("ffmpeg", ["-v", "error", "-i", result.Path, "-map", "0:v:0?", "-map", "0:a:0", "-f", "null", "-"]);
        Assert.Equal((0, ""), (played.ExitCode, played.StdErr));
        return result.Path;
    }

    static async Task<JsonElement> Look(string file)
    {
        var probe = await ProcessRunner.RunAsync("ffprobe", ["-v", "error", "-show_format", "-show_streams", "-show_chapters", "-of", "json", file]);
        using var doc = JsonDocument.Parse(probe.StdOut);
        return doc.RootElement.Clone();
    }

    static double Seconds(JsonElement e, string name) => double.Parse(e.GetProperty(name).GetString()!, CultureInfo.InvariantCulture);
    static double Length(JsonElement file) => Seconds(file.GetProperty("format"), "duration");
    static string? Title(JsonElement e) => e.GetProperty("tags").EnumerateObject().First(t => t.Name.Equals("title", StringComparison.OrdinalIgnoreCase)).Value.GetString();
    static List<string?> Codecs(JsonElement file) => file.GetProperty("streams").EnumerateArray().Select(s => s.GetProperty("codec_name").GetString())
        .Where(c => c != "bin_data").ToList(); // An MP4 file keeps its chapters' names in one of those.

    [FfmpegFact]
    public async Task A_lossless_section_starts_at_the_keyframe_before_with_everything_in_step()
    {
        server.Forget();
        var path = await Save(QualityKind.Compatible, new TimeRange(43, 48), subtitles: new SubtitleTrack("en", "English", false));
        var file = await Look(path);
        // The keyframes are at even seconds, so it runs from 42 to 48. Which one ffmpeg takes isn't certain.
        double length = Length(file);
        Assert.InRange(length, 5.9, 8.2);
        double early = length - 5;
        Assert.Equal(["h264", "aac", "mjpeg"], Codecs(file));
        // Picture and sound start and end together.
        var streams = file.GetProperty("streams").EnumerateArray().Take(2).ToList();
        Assert.InRange(Math.Abs(Seconds(streams[0], "start_time") - Seconds(streams[1], "start_time")), 0, 0.1);
        Assert.InRange(Math.Abs(Seconds(streams[0], "duration") - Seconds(streams[1], "duration")), 0, 0.1);
        Assert.Equal("Clip = 1 [0:00:43-0:00:48]", Title(file.GetProperty("format")));
        Assert.Equal("Two", Title(Assert.Single(file.GetProperty("chapters").EnumerateArray())));
        // The subtitle is at 43 seconds of the video, which is as far in as the cut starts early.
        var cue = File.ReadAllLines(Path.ChangeExtension(path, ".srt"))[1];
        Assert.InRange(TimeSpan.Parse(cue[..12].Replace(',', '.'), CultureInfo.InvariantCulture).TotalSeconds, early - 0.1, early + 0.1);
        // Neither the beginning nor the end of the video was fetched, only its index.
        Assert.True(server.Pieces.Count() < (server.SizeOf("v.mp4") + PieceFile.PieceSize - 1) / PieceFile.PieceSize, string.Join(' ', server.Pieces));
        Assert.DoesNotContain(1, server.Pieces);
    }

    [FfmpegFact]
    public async Task An_exact_section_is_as_long_as_it_was_asked_to_be()
    {
        var file = await Look(await Save(QualityKind.Compatible, new TimeRange(43, 46), CutMode.Exact));
        Assert.InRange(Length(file), 2.95, 3.1);
    }

    [FfmpegFact]
    public async Task A_whole_video_keeps_its_length_and_chapters()
    {
        var file = await Look(await Save(QualityKind.Best));
        Assert.InRange(Length(file), 59.9, 60.2);
        Assert.Equal(["h264", "opus"], Codecs(file).Take(2));
        Assert.Equal(["One", "Two"], file.GetProperty("chapters").EnumerateArray().Select(Title));
        Assert.Equal("Clip = 1", Title(file.GetProperty("format")));
    }

    [FfmpegFact]
    public async Task Sound_alone_has_its_cover_and_title()
    {
        var file = await Look(await Save(QualityKind.AudioOnly, new TimeRange(10, 20)));
        Assert.InRange(Length(file), 9.9, 10.1);
        // In an Ogg file the cover shows up as a picture beside the sound, whose labels are the file's.
        Assert.Equal(["opus", "mjpeg"], Codecs(file));
        Assert.Equal("Clip = 1 [0:00:10-0:00:20]", Title(file.GetProperty("streams")[0]));
    }
    [FfmpegFact]
    public async Task An_mp3_has_its_cover_title_and_chapters()
    {
        var section = await Look(await Save(QualityKind.Mp3, new TimeRange(20, 40)));
        Assert.InRange(Length(section), 19.9, 20.1);
        Assert.Equal(["mp3", "mjpeg"], Codecs(section));
        Assert.Equal("Clip = 1 [0:00:20-0:00:40]", Title(section.GetProperty("format")));
        var chapters = section.GetProperty("chapters").EnumerateArray().ToList();
        Assert.Equal(["One", "Two"], chapters.Select(Title));
        Assert.InRange(Seconds(chapters[1], "start_time"), 9.9, 10.1);

        var whole = await Look(await Save(QualityKind.Mp3));
        Assert.InRange(Length(whole), 59.9, 60.1);
        Assert.Equal("Cover (front)", whole.GetProperty("streams")[1].GetProperty("tags").GetProperty("comment").GetString());
    }
}
