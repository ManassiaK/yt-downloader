using YtDownloader.Core;

namespace YtDownloader.Core.Tests;

/// <summary>One test for each mistake that was found in version 0.4.0.</summary>
public sealed class RegressionTests : IDisposable
{
    readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ytd-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    string Write(string name, string text = "x")
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    static StreamFormat Stream(string id, int width, int height, string codec, double kbps, bool premium = false) =>
        new(id, "mp4", width, height, 30, codec, null, kbps, null, "https", "SDR", null, -1, premium);

    static MediaInfo Info(LiveState live = LiveState.NotLive, double? duration = 100, params StreamFormat[] formats) =>
        new("x", "t", null, duration, live, "https://x", null, [], formats);

    [Fact]
    public void A_video_that_needs_a_sign_in_says_so()
    {
        const string hint = " Use --cookies-from-browser or --cookies for the authentication. See  https://github.com/yt-dlp";
        const string age = "ERROR: [youtube] abc: Sign in to confirm your age. This video may be inappropriate for some users." + hint;
        Assert.StartsWith("This video is age-restricted. Choose your sign-in", ErrorText.Friendly(age));
        Assert.Contains("didn't accept", ErrorText.Friendly(age, "firefox"));
        Assert.StartsWith("This video is private.", ErrorText.Friendly("ERROR: [youtube] abc: Private video. If the owner of this video has granted you access, please sign in." + hint));
        Assert.StartsWith("YouTube is checking for bots.", ErrorText.Friendly("ERROR: [youtube] abc: Sign in to confirm you’re not a bot." + hint));
        Assert.Equal("Please log in.", ErrorText.Friendly("ERROR: [youtube] abc: Please log in." + hint));
        Assert.Equal("This video is unavailable", ErrorText.Friendly("ERROR: [youtube] FzLpP9n7YqA: This video is unavailable"));
    }

    [Fact]
    public void A_sign_in_that_cannot_be_read_says_what_to_try()
    {
        var chrome = ErrorText.Friendly("ERROR: Failed to decrypt with DPAPI. See  https://github.com/yt-dlp/yt-dlp/issues/10927  for more info", "chrome");
        Assert.Contains("Chrome", chrome);
        Assert.Contains("use Firefox", chrome);
        Assert.DoesNotContain("Windows", ErrorText.Friendly("ERROR: could not find firefox cookies database in 'C:/x'", "firefox"));
        Assert.Contains("Netscape", ErrorText.Friendly("ERROR: 'C:/x.txt' does not look like a Netscape format cookies file", "C:/x.txt"));
        // The app's own message isn't rewritten.
        Assert.Equal("Your cookies file is missing. Pick it again under Sign in.", ErrorText.Friendly("Your cookies file is missing. Pick it again under Sign in.", "C:/x.txt"));
    }

    [Fact]
    public void An_upright_video_counts_its_width()
    {
        var options = QualityCatalog.Build(Info(formats:
        [
            Stream("a", 1080, 1920, "av01", 3000), Stream("b", 720, 1280, "av01", 1500), Stream("c", 608, 1080, "av01", 900), Stream("d", 360, 640, "av01", 400),
        ]));
        Assert.Equal(["1080p · AV1", "720p · AV1", "608p · AV1", "360p · AV1"], options.Select(o => o.Detail));
        string Pick(int height) => QualityCatalog.Resolve(options, new QualityPreference(QualityKind.MaxHeight, height)).Video!.Id;
        Assert.Equal("a", Pick(1080));
        Assert.Equal("b", Pick(720));
        Assert.All(options, o => Assert.Equal(o, QualityCatalog.Resolve(options, QualityCatalog.PreferenceFor(o))));
    }

    [Fact]
    public void Premium_beats_a_newer_codec_at_the_same_size()
    {
        var options = QualityCatalog.Build(Info(formats: [Stream("399", 1920, 1080, "av01", 1300), Stream("356", 1920, 1080, "vp09", 4500, premium: true)]));
        Assert.Equal("356", options[0].Video!.Id);
        Assert.Equal("1080p Premium · VP9", options[0].Detail);

        static bool Read(string marks) => YtDlpJson.Parse("""{"id":"x","title":"t","formats":[{"format_id":"356","vcodec":"vp09","height":1080,"protocol":"https" MARKS}]}"""
            .Replace("MARKS", marks)).Video!.Formats[0].IsPremium;
        Assert.True(Read(", \"format_note\":\"1080p Premium\""));
        Assert.True(Read(", \"source_preference\":99"));
        Assert.False(Read(", \"format_note\":\"1080p\", \"source_preference\":-1"));
    }

    [Fact]
    public void Finished_files_never_replace_earlier_ones()
    {
        // An MKV of the same part has subtitles; an MP4 must not take them over.
        Write("clip.mkv"); Write("clip.srt", "first");
        var saved = FileNames.Publish(_dir, "clip", Write("work/finished.mp4"), Write("work/finished.srt", "second"));
        Assert.Equal("clip (2).mp4", Path.GetFileName(saved));
        Assert.Equal("first", File.ReadAllText(Path.Combine(_dir, "clip.srt")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(_dir, "clip (2).srt")));
        Assert.Equal("clip.mp4", Path.GetFileName(FileNames.Publish(_dir, "clip", Write("work/finished.mp4"))));
        Assert.Equal("clip (3).mp4", Path.GetFileName(FileNames.Publish(_dir, "clip", Write("work/finished.mp4"))));
    }

    [Fact]
    public void A_long_title_is_not_cut_through_an_emoji()
    {
        var name = FileNames.Build(new string('a', 119) + "😀 end", null);
        Assert.Equal(new string('a', 119), name);
        Assert.Equal(120, FileNames.Build(new string('a', 118) + "😀 end", null).Length);
        Assert.False(FileNames.Build(new string('a', 119) + ". more", null).EndsWith('.'));
    }

    [Fact]
    public async Task Leftovers_of_a_crash_are_removed_but_nothing_else()
    {
        Write(".partial-crashed/in-use"); Write(".partial-crashed/video.part");
        Write(".partial-recording/in-use"); Write(".partial-recording/rec.mp4.part");
        Write(".partial-unmarked/video.part");
        Write(".partial-old/video.part");
        Directory.SetLastWriteTimeUtc(Path.Combine(_dir, ".partial-old"), DateTime.UtcNow.AddDays(-2));
        Write("My video/in-use");

        await using var running = await WorkFolder.CreateAsync(_dir);
        await using (var next = await WorkFolder.CreateAsync(_dir))
        {
            File.WriteAllText(next.PathOf("a.part"), "x");
            next.Clear();
            Assert.False(File.Exists(next.PathOf("a.part")));
        }
        Assert.True(Directory.Exists(running.FullName));
        Assert.Equal([".partial-recording", ".partial-unmarked", "My video"],
            Directory.GetDirectories(_dir).Where(d => d != running.FullName).Select(d => Path.GetFileName(d)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_users_cookies_file_is_only_read()
    {
        var mine = Write("mine.txt", "# my own note");
        var copies = Path.Combine(_dir, "copies");
        using (var copy = CookiesCopy.Create(mine, copies))
        {
            Assert.Equal("# my own note", File.ReadAllText(copy.FullName));
            File.WriteAllText(copy.FullName, "rewritten by yt-dlp");
        }
        Assert.Equal("# my own note", File.ReadAllText(mine));
        Assert.Empty(Directory.GetFiles(copies));

        var missing = Path.Combine(_dir, "missing.txt");
        Assert.Throws<ToolException>(() => CookiesCopy.Create(missing, copies));
        Assert.False(File.Exists(missing));
    }

    [Fact]
    public void Every_window_keeps_its_own_queue()
    {
        var name = "ytd-test-" + Guid.NewGuid().ToString("N");
        SavedDownload Job(string title) => new(title, "d", _dir, "https://" + title, QualityPreference.Best);

        var (first, none) = QueueSlot.Open(_dir, name);
        Assert.Empty(none);
        first!.Save([Job("a")]);
        var (second, others) = QueueSlot.Open(_dir, name);
        Assert.Empty(others); // The first window is still working on its own.
        second!.Save([Job("b"), Job("c")]);
        second.Dispose();
        first.Dispose();

        // Both are closed: the next window continues everything, once.
        var (next, unfinished) = QueueSlot.Open(_dir, name);
        Assert.Equal(["a", "b", "c"], unfinished.Select(j => j.Title));
        next!.Dispose();
        var (last, again) = QueueSlot.Open(_dir, name);
        Assert.Equal(["a", "b", "c"], again.Select(j => j.Title));
        last!.Save([]);
        last.Dispose();
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void A_channel_link_lists_the_videos_of_its_tabs()
    {
        var channel = YtDlpJson.Parse("""
            {"_type":"playlist","id":"@c","title":"C","entries":[
              {"_type":"playlist","title":"C - Videos","webpage_url":"https://y/@c/videos","entries":[
                {"_type":"url","ie_key":"Youtube","id":"1","url":"https://y/1","title":"one","duration":60},
                {"_type":"url","ie_key":"Youtube","id":"2","url":"https://y/2","title":"two"}]},
              {"_type":"playlist","title":"C - Live","webpage_url":"https://y/@c/streams","entries":[
                {"_type":"url","ie_key":"Youtube","id":"3","url":"https://y/3","title":"three","live_status":"is_live"},
                {"_type":"url","ie_key":"Youtube","id":"1","url":"https://y/1","title":"one"}]}]}
            """).Playlist!;
        Assert.Equal(["one", "two", "three"], channel.Entries.Select(e => e.Title));
        Assert.Equal(LiveState.IsLive, channel.Entries[2].Live);
        Assert.False(channel.ListsPlaylists);

        var lists = YtDlpJson.Parse("""{"_type":"playlist","id":"p","title":"P","entries":[{"_type":"url","ie_key":"YoutubeTab","id":"PL1","url":"https://y/playlist?list=PL1","title":"L"}]}""").Playlist!;
        Assert.Empty(lists.Entries);
        Assert.True(lists.ListsPlaylists);
    }

    [Fact]
    public void A_queued_stream_that_is_live_explains_itself()
    {
        var job = new SavedDownload("t", "d", _dir, "https://x", QualityPreference.Best);
        Assert.Contains("live right now", Assert.Throws<ToolException>(() => DownloadRequest.From(job, Info(LiveState.IsLive))).Message);
        Assert.Contains("hasn't started", Assert.Throws<ToolException>(() => DownloadRequest.From(job, Info(LiveState.Upcoming))).Message);

        var info = Info(duration: 634.6, formats: Stream("a", 1920, 1080, "av01", 1000));
        var (request, note) = DownloadRequest.From(job with { Range = new TimeRange(600, TimeRange.OpenEnd), Subtitles = SubtitleTrack.AutoPick }, info);
        Assert.Equal(new TimeRange(600, 634.6), request.Range);
        Assert.Equal("this video has no subtitles", note);
    }

    [Theory]
    [InlineData("", "", null, null, null)]
    [InlineData("1:00", "2:00", 60.0, 120.0, null)]
    [InlineData("1:00", "", 60.0, TimeRange.OpenEnd, null)]
    [InlineData("", "2:00", 0.0, 120.0, null)]
    [InlineData("1:00", "4:40", 60.0, TimeRange.OpenEnd, null)]
    [InlineData("30:00", "31:00", null, null, "Start is too late")]
    [InlineData("2:00", "1:00", null, null, "End is before start")]
    [InlineData("1;00", "2:00", null, null, "Can't read the start")]
    [InlineData("1:00", "2;00", null, null, "Can't read the end")]
    public void A_typed_section_is_checked_against_the_length(string start, string end, double? from, double? to, string? problem)
    {
        var (range, actual) = TimeRange.Read(start, end, 280);
        Assert.Equal(problem, actual);
        Assert.Equal(from is null ? null : new TimeRange(from.Value, to!.Value), range);
    }

    [Fact]
    public void A_start_past_the_end_is_named_as_the_problem() =>
        Assert.Contains("past the end", Assert.Throws<ArgumentException>(() => TimeRange.Create(1800, 1860, 280)).Message);

    [Fact]
    public void Sliders_move_in_seconds_and_reach_the_real_end()
    {
        Assert.Equal(299, RangeEdit.Snap(299, 634.4));
        Assert.Equal(301, RangeEdit.Snap(300.5, 634.4));
        Assert.Equal(634.4, RangeEdit.Snap(634.4, 634.4));
        Assert.Equal(633, RangeEdit.Snap(633.4, 634.4));
    }

    [Fact]
    public void An_absurd_time_ago_is_refused()
    {
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        Assert.Contains("120 hours", AiredRange.Read("99999999:00:00", "0:02:00", now).Problem);
        Assert.NotNull(AiredRange.Read("0:02:00", "0:05:00", now).Problem);
        Assert.Equal(new AiredRange(now.AddMinutes(-5), now.AddMinutes(-2)), AiredRange.Read("5:00", "2:00", now).Range);
    }

    sealed class SilentServer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.Delay(Timeout.Infinite, ct).ContinueWith<HttpResponseMessage>(_ => throw new TaskCanceledException(), TaskScheduler.Default);
    }

    [Fact]
    public async Task A_timeout_is_a_failure_and_not_a_cancel()
    {
        using var http = new HttpClient(new SilentServer()) { Timeout = TimeSpan.FromMilliseconds(50) };
        var live = new LiveSectionDownloader(new ToolPaths("yt-dlp", "ffmpeg", "ffprobe"), http);
        AddressSource address = (_, _) => Task.FromResult(new StreamAddress("https://x/", new Dictionary<string, string>()));
        await Assert.ThrowsAsync<ToolException>(() => live.ReadHeadAsync([address], CancellationToken.None, TimeSpan.Zero));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => live.ReadHeadAsync([address], cancelled.Token, TimeSpan.Zero));
    }

    [Fact]
    public void A_recording_that_broke_off_is_reported()
    {
        Assert.Null(LiveRecorder.NoteFor(null));
        Assert.Null(LiveRecorder.NoteFor(new ProcessResult(0, "", "")));
        Assert.Equal("The network went away", LiveRecorder.NoteFor(new ProcessResult(1, "", "ERROR: [youtube] x: The network went away")));
    }
}
