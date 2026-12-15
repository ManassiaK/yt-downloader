using YtDownloader.Core;

namespace YtDownloader.Core.Tests;

public class EngineTests
{
    static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));
    static MediaInfo Video() => YtDlpJson.Parse(Fixture("video.json")).Video!;

    [Theory]
    [InlineData("75", 75)]
    [InlineData("12:30", 750)]
    [InlineData("1:02:03", 3723)]
    [InlineData("1:02:03.5", 3723.5)]
    public void Timecode_parses(string text, double expected)
    {
        Assert.True(Timecode.TryParse(text, out var s));
        Assert.Equal(expected, s, 3);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1:75")]
    [InlineData("1:2:3:4")]
    [InlineData("-5")]
    public void Timecode_rejects(string text) => Assert.False(Timecode.TryParse(text, out _));

    [Fact]
    public void Timecode_formats() => Assert.Equal("1:02:03", Timecode.Format(3723.9));

    [Fact]
    public void Reads_video()
    {
        var v = Video();
        Assert.Equal("aqz-KE-bpKQ", v.Id);
        Assert.Equal(635, v.Duration);
        Assert.Equal(LiveState.NotLive, v.Live);
        Assert.Empty(v.Chapters);
        var f = v.Formats.Single(x => x.Id == "401");
        Assert.Equal(2160, f.Height);
        Assert.Equal("AV1", f.VideoCodecName);
        Assert.False(f.HasAudio);
        Assert.True(f.IsDirect);
        Assert.False(v.Formats.Single(x => x.Id == "628").IsDirect);
    }

    [Fact]
    public void Reads_playlist()
    {
        var p = YtDlpJson.Parse(Fixture("playlist.json")).Playlist!;
        Assert.Equal(4, p.Entries.Count);
        Assert.All(p.Entries, e => Assert.StartsWith("https://www.youtube.com/watch?v=", e.Url));
        Assert.True(p.Entries[0].Duration > 0);
    }

    [Fact]
    public void Reads_chapters_and_live_state()
    {
        var json = """{"id":"x","title":"t","live_status":"is_live","chapters":[{"title":"Intro","start_time":0,"end_time":12.5}],"formats":[]}""";
        var v = YtDlpJson.Parse(json).Video!;
        Assert.Equal(LiveState.IsLive, v.Live);
        Assert.Equal(new Chapter("Intro", 0, 12.5), v.Chapters.Single());
    }

    [Fact]
    public void Quality_list_is_best_first()
    {
        var options = QualityCatalog.Build(Video());
        var best = options[0];
        Assert.Equal("Best available", best.Label);
        Assert.Equal("401", best.Video!.Id);
        Assert.Equal("251", best.Audio!.Id);
        Assert.Equal("mkv", best.Container);
        Assert.Equal("2160p60 · AV1 + Opus", best.Detail);

        var compat = options.Single(o => o.IsCompatible);
        Assert.Equal("299", compat.Video!.Id);
        Assert.Equal("AAC", compat.Audio!.AudioCodecName);
        Assert.Equal("mp4", compat.Container);

        var audio = options[^1];
        Assert.True(audio.IsAudioOnly);
        Assert.Equal("opus", audio.Container);

        var heights = options.Where(o => !o.IsAudioOnly).Select(o => o.Video!.Height!.Value).ToList();
        Assert.Equal(heights.OrderByDescending(h => h), heights);
    }

    [Fact]
    public void Quality_never_picks_surround_or_hls()
    {
        var options = QualityCatalog.Build(Video());
        Assert.All(options, o => Assert.True((o.Audio?.AudioChannels ?? 2) <= 2));
        Assert.All(options, o => Assert.True(o.Video?.IsDirect ?? true));
    }

    [Fact]
    public void Size_estimate_follows_bitrate()
    {
        var best = QualityCatalog.Build(Video())[0];
        long bytes = best.EstimateBytes(60);
        Assert.InRange(bytes, 60_000_000, 75_000_000);
    }

    [Fact]
    public void Preference_resolves()
    {
        var options = QualityCatalog.Build(Video());
        Assert.Equal(2160, QualityCatalog.Resolve(options, QualityPreference.Best).Video!.Height);
        var p1080 = QualityCatalog.Resolve(options, new QualityPreference(QualityKind.MaxHeight, 1080));
        Assert.Equal(1080, p1080.Video!.Height);
        Assert.False(p1080.IsCompatible);
        Assert.Equal(144, QualityCatalog.Resolve(options, new QualityPreference(QualityKind.MaxHeight, 100)).Video!.Height);
        Assert.True(QualityCatalog.Resolve(options, new QualityPreference(QualityKind.Compatible)).IsCompatible);
        Assert.True(QualityCatalog.Resolve(options, new QualityPreference(QualityKind.AudioOnly)).IsAudioOnly);
    }

    [Fact]
    public void Range_is_validated_and_clamped()
    {
        Assert.Equal(635, TimeRange.Create(600, 9999, 635).End);
        Assert.Throws<ArgumentException>(() => TimeRange.Create(50, 50));
        Assert.Throws<ArgumentException>(() => TimeRange.Create(-1, 50));
        Assert.Throws<ArgumentException>(() => TimeRange.Create(700, 800, 635));
    }

    [Fact]
    public void Progress_line_parses()
    {
        var p = ProgressLine.TryParse("YTDL|1048576|NA|4194304.0|524288.5|6")!;
        Assert.Equal(1048576, p.Downloaded);
        Assert.Equal(4194304, p.Total);
        Assert.Equal(524288.5, p.Speed);
        Assert.Equal(TimeSpan.FromSeconds(6), p.Eta);
        Assert.Null(ProgressLine.TryParse("[download] something else"));
        Assert.Null(ProgressLine.TryParse("YTDL|NA|NA|NA|NA|NA"));
    }

    [Fact]
    public void File_name_is_safe()
    {
        Assert.Equal("a b c", FileNames.Build("a/b:c?", null));
        Assert.Equal("video", FileNames.Build("???", null));
        Assert.Equal("Clip [0.05.00-0.06.00]", FileNames.Build("Clip", new TimeRange(300, 360)));
        Assert.True(FileNames.Build(new string('x', 300), null).Length <= 120);
    }

    [Fact]
    public void Cut_start_is_read_back_with_a_safe_fallback()
    {
        Assert.Equal(296.6, CutPlanner.ParseStartTime("296.600000\r\n", 300), 6);
        Assert.Equal(300, CutPlanner.ParseStartTime("", 300));
        Assert.Equal(300, CutPlanner.ParseStartTime("N/A", 300));
        Assert.Equal(300, CutPlanner.ParseStartTime("305.2", 300));
    }

    [Fact]
    public void Lossless_cut_copies_video_and_trims_audio_exactly()
    {
        var v = CutPlanner.LosslessVideoArgs("v.mp4", "vc.mkv", new TimeRange(300, 360));
        var a = CutPlanner.AudioArgs("a.webm", "ac.mka", 296.6, 360);
        Assert.Equal("300", v[Array.IndexOf(v, "-ss") + 1]);
        Assert.Equal("360", v[Array.IndexOf(v, "-to") + 1]);
        Assert.Contains("-copyts", v);
        Assert.Equal("296.6", a[Array.IndexOf(a, "-ss") + 1]);
        Assert.Equal("63.4", a[Array.IndexOf(a, "-t") + 1]);
        Assert.True(Array.IndexOf(v, "-ss") < Array.IndexOf(v, "-i"), "video seeks before reading");
        Assert.True(Array.IndexOf(a, "-ss") > Array.IndexOf(a, "-i"), "audio trims exactly after reading");
        Assert.Contains("copy", v);
        Assert.DoesNotContain("libx264", v);
    }

    [Fact]
    public void Checksum_is_found_by_file_name()
    {
        var a = new string('a', 64);
        var b = new string('b', 64);
        var sums = $"{a}  yt-dlp\n{b}  yt-dlp.exe\nshort  yt-dlp.exe\n";
        Assert.Equal(b, ToolSetup.FindChecksum(sums, "yt-dlp.exe"));
        Assert.Null(ToolSetup.FindChecksum(sums, "yt-dlp_macos"));
    }

    [Theory]
    [InlineData("v24.19.0", 24)]
    [InlineData("deno 2.3.1 (stable)", 2)]
    [InlineData("", 0)]
    [InlineData(null, 0)]
    public void Major_version_parses(string? text, int expected) => Assert.Equal(expected, ToolSetup.ParseMajor(text));

    [Fact]
    public void Live_arguments_follow_the_choices()
    {
        var now = LiveRecorder.BuildArgs(new ToolPaths("yt-dlp", "ffmpeg", "ffprobe"), "https://x", QualityPreference.Best, LiveStart.Now, "w");
        Assert.DoesNotContain("--live-from-start", now);
        Assert.DoesNotContain("-S", now);
        var start = LiveRecorder.BuildArgs(new ToolPaths("yt-dlp", "ffmpeg", "ffprobe"), "https://x", new QualityPreference(QualityKind.MaxHeight, 720), LiveStart.Beginning, "w");
        Assert.Contains("--live-from-start", start);
        Assert.Equal("res:720", start[Array.IndexOf(start, "-S") + 1]);
        Assert.Equal("https://x", start[^1]);
    }

    [Fact]
    public void Remux_maps_every_recorded_stream()
    {
        var args = LiveRecorder.RemuxArgs(["v.part", "a.part"], "out.mkv");
        Assert.Equal(2, args.Count(a => a == "-i"));
        Assert.Equal(2, args.Count(a => a == "-map"));
        Assert.Contains("copy", args);
        Assert.Equal("out.mkv", args[^1]);
    }

    [Fact]
    public void Slice_fetch_is_only_used_when_it_beats_a_full_download()
    {
        // One minute out of an 8 GB video: the slice takes under a minute, the full download about nine.
        Assert.True(CutPlanner.ShouldFetchSlice(new TimeRange(0, 60), 8_000_000_000));
        // One minute out of a 400 MB video: the full download takes under half a minute.
        Assert.False(CutPlanner.ShouldFetchSlice(new TimeRange(0, 60), 400_000_000));
        // An hour out of an 8 GB video plays for longer than the full download takes.
        Assert.False(CutPlanner.ShouldFetchSlice(new TimeRange(0, 3600), 8_000_000_000));
        Assert.False(CutPlanner.ShouldFetchSlice(null, 8_000_000_000));
        Assert.False(CutPlanner.ShouldFetchSlice(new TimeRange(0, 60), 0));
    }

    [Fact]
    public void Slice_arguments_seek_before_reading_and_send_headers()
    {
        var headers = new Dictionary<string, string> { ["User-Agent"] = "UA", ["Accept"] = "x" };
        var v = CutPlanner.SliceVideoArgs("https://v", headers, "vc.mkv", new TimeRange(300, 360));
        Assert.Equal("User-Agent: UA\r\nAccept: x\r\n", v[Array.IndexOf(v, "-headers") + 1]);
        Assert.True(Array.IndexOf(v, "-headers") < Array.IndexOf(v, "-i"));
        Assert.True(Array.IndexOf(v, "-ss") < Array.IndexOf(v, "-i"));
        Assert.Contains("-copyts", v);
        Assert.Equal("360", v[Array.IndexOf(v, "-to") + 1]);

        var a = CutPlanner.SliceAudioArgs("https://a", new Dictionary<string, string>(), "ac.mka", 299.933, 360);
        Assert.DoesNotContain("-headers", a);
        Assert.Equal("269.933", a[Array.IndexOf(a, "-ss") + 1]);
        Assert.Equal("299.933", a[Array.LastIndexOf(a, "-ss") + 1]);
        Assert.True(Array.LastIndexOf(a, "-ss") > Array.IndexOf(a, "-i"));
        var early = CutPlanner.SliceAudioArgs("https://a", headers, "o", 10, 20);
        Assert.Equal("0", early[Array.IndexOf(early, "-ss") + 1]);
    }

    [Fact]
    public void Stream_addresses_are_read_per_format()
    {
        var output = "401\thttps://v.example/x?a=1\t{\"User-Agent\": \"UA\"}\r\n251\thttps://a.example/y\tnot json\nWARNING: noise\n";
        var sources = StreamSources.Parse(output);
        Assert.Equal(2, sources.Count);
        Assert.Equal("https://v.example/x?a=1", sources["401"].Url);
        Assert.Equal("UA", sources["401"].Headers["User-Agent"]);
        Assert.Empty(sources["251"].Headers);
    }

    [Fact]
    public void Ffmpeg_progress_size_parses()
    {
        Assert.Equal(1048576, CutPlanner.ParseProgressSize("total_size=1048576"));
        Assert.Null(CutPlanner.ParseProgressSize("total_size=N/A"));
        Assert.Null(CutPlanner.ParseProgressSize("out_time_us=5000"));
    }

    [Fact]
    public void Preview_frames_are_read_and_located()
    {
        var json = """
            {"id":"x","title":"t","formats":[
              {"format_id":"sb1","format_note":"storyboard","vcodec":"none","acodec":"none","width":160,"height":90,"rows":5,"columns":5,"fps":0.2,
               "fragments":[{"url":"https://img.example/small0.jpg","duration":125}]},
              {"format_id":"sb0","format_note":"storyboard","vcodec":"none","acodec":"none","width":320,"height":180,"rows":3,"columns":3,"fps":0.2,
               "fragments":[{"url":"https://img.example/M0.jpg","duration":45},{"url":"https://img.example/M1.jpg","duration":45},{"url":"https://img.example/M2.jpg","duration":10}]}
            ]}
            """;
        var board = YtDlpJson.Parse(json).Video!.Storyboard!;
        Assert.Equal(320, board.TileWidth);
        Assert.Equal(3, board.Sheets.Count);

        Assert.Equal(new StoryboardTile("https://img.example/M0.jpg", 0, 0), board.Locate(0));
        Assert.Equal(new StoryboardTile("https://img.example/M0.jpg", 1, 1), board.Locate(21));
        Assert.Equal(new StoryboardTile("https://img.example/M1.jpg", 2, 2), board.Locate(89.9));
        // The last sheet holds only two frames; times past the end stay on its last frame.
        Assert.Equal(new StoryboardTile("https://img.example/M2.jpg", 1, 0), board.Locate(99));
        Assert.Equal(new StoryboardTile("https://img.example/M2.jpg", 1, 0), board.Locate(5000));
    }

    [Fact]
    public void A_video_without_preview_frames_has_none()
    {
        Assert.Null(YtDlpJson.Parse("""{"id":"x","title":"t","formats":[{"format_id":"sb0","format_note":"storyboard","width":320,"height":180,"rows":3,"columns":3,"fps":0.2}]}""").Video!.Storyboard);
    }

    [Fact]
    public void Sign_in_choice_becomes_yt_dlp_arguments()
    {
        Assert.Empty(SignIn.ToArgs(null));
        Assert.Empty(SignIn.ToArgs(" "));
        Assert.Equal(["--cookies-from-browser", "firefox"], SignIn.ToArgs("Firefox"));
        Assert.Equal(["--cookies", @"C:\x\cookies.txt"], SignIn.ToArgs(@"C:\x\cookies.txt"));

        var tools = new ToolPaths("yt-dlp", "ffmpeg", "ffprobe", "deno");
        Assert.Equal(["--js-runtimes", "deno"], tools.YtDlpBase);
        Assert.Equal(["--js-runtimes", "deno", "--cookies-from-browser", "edge"], (tools with { SignInChoice = "edge" }).YtDlpBase);

        var live = LiveRecorder.BuildArgs(tools with { SignInChoice = "firefox" }, "https://x", QualityPreference.Best, LiveStart.Now, "w");
        Assert.Equal("firefox", live[Array.IndexOf(live, "--cookies-from-browser") + 1]);
        Assert.Equal("https://x", live[^1]);
    }

    [Fact]
    public void Settings_are_remembered_and_survive_a_damaged_file()
    {
        var path = Path.Combine(Path.GetTempPath(), "ytd-settings-" + Guid.NewGuid().ToString("N"), "settings.json");
        try
        {
            Assert.Equal(new AppSettings(), AppSettings.Load(path));
            new AppSettings(@"D:\Clips", "firefox").Save(path);
            Assert.Equal(new AppSettings(@"D:\Clips", "firefox"), AppSettings.Load(path));
            File.WriteAllText(path, "{ not json");
            Assert.Equal(new AppSettings(), AppSettings.Load(path));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void Typing_a_time_past_the_other_one_moves_the_section()
    {
        // 0:00-0:20 selected, start typed as 5:00: the 20 seconds move there.
        Assert.Equal((300.0, 320.0), RangeEdit.Apply(300, 20, 20, 635, startEdited: true));
        Assert.Equal((10.0, 30.0), RangeEdit.Apply(300, 30, 20, 635, startEdited: false));
        // Near the edges the section shortens instead of leaving the video.
        Assert.Equal((630.0, 635.0), RangeEdit.Apply(630, 20, 20, 635, startEdited: true));
        Assert.Equal((0.0, 5.0), RangeEdit.Apply(300, 5, 20, 635, startEdited: false));
        Assert.Equal((10.0, 635.0), RangeEdit.Apply(10, 9999, 20, 635, startEdited: false));
        Assert.Null(RangeEdit.Apply(700, 800, 20, 635, startEdited: true));
        Assert.Null(RangeEdit.Apply(5, 0, 20, 635, startEdited: false));
    }

    [Fact]
    public void The_apps_own_helper_programs_are_passed_to_yt_dlp()
    {
        var own = new ToolPaths("yt-dlp", @"C:\t\ffmpeg\ffmpeg.exe", @"C:\t\ffmpeg\ffprobe.exe", @"deno:C:\t\deno\deno.exe");
        Assert.Equal(["--js-runtimes", @"deno:C:\t\deno\deno.exe", "--ffmpeg-location", @"C:\t\ffmpeg"], own.YtDlpBase);
    }

    [Fact]
    public void Checksum_is_found_in_denos_format()
    {
        var hash = new string('A', 64);
        Assert.Equal(hash, ToolSetup.FindAnyChecksum($"\r\nAlgorithm : SHA256\r\nHash      : {hash}\r\nPath      : C:\\a\\deno.zip\r\n"));
        Assert.Null(ToolSetup.FindAnyChecksum("Not Found"));
    }

    [Fact]
    public void Recording_keeps_every_stream()
    {
        Assert.Equal(["rec.mp4"], LiveRecorder.PickInputs(["rec.mp4", "rec.f140.mp4", "rec.f299.mp4"]));
        Assert.Equal(["rec.mp4.part"], LiveRecorder.PickInputs(["rec.mp4.part", "rec.mp4.ytdl", "rec.mp4.part-Frag7.part"]));
        // The audio finished but the video was cut off: both are needed.
        Assert.Equal(["rec.f140.mp4", "rec.f299.mp4.part"], LiveRecorder.PickInputs(["rec.f140.mp4", "rec.f299.mp4.part"]));
    }

    [Fact]
    public void Subtitles_are_listed_and_picked()
    {
        var json = """
            {"id":"x","title":"t","language":"en-US","formats":[],
             "subtitles":{"de-DE":[{"ext":"json3","name":"German"}],"en":[{"ext":"json3","name":"English"}],"live_chat":[{"ext":"json"}]},
             "automatic_captions":{"en-orig":[{"ext":"json3","name":"English (Original)"}],"fr-orig":[{"ext":"json3","name":"French"}],"sv":[{"ext":"json3","name":"Swedish"}]}}
            """;
        var info = YtDlpJson.Parse(json).Video!;
        Assert.Equal(["German", "English", "English (automatic)"], info.Subtitles!.Select(t => t.Label));
        Assert.Equal("w:en", SubtitleTrack.Find(info, SubtitleTrack.AutoPick)!.Key);
        Assert.Equal("German", SubtitleTrack.Find(info, "w:de-DE")!.Name);
        Assert.True(SubtitleTrack.Find(info, "a:en-orig")!.Automatic);
        Assert.Null(SubtitleTrack.Find(info, null));
        Assert.Null(SubtitleTrack.Find(info, "w:xx"));
    }

    [Fact]
    public void Subtitles_are_shifted_to_the_section()
    {
        var json = """
            {"events":[{"tStartMs":0,"dDurationMs":9000},
              {"tStartMs":1000,"dDurationMs":4000,"segs":[{"utf8":"one "},{"utf8":"two"}]},
              {"tStartMs":3000,"aAppend":1,"segs":[{"utf8":"\n"}]},
              {"tStartMs":4000,"dDurationMs":4000,"segs":[{"utf8":"three\nfour"}]},
              {"tStartMs":20000,"dDurationMs":1000,"segs":[{"utf8":"late"}]}]}
            """;
        var cues = Subtitles.Parse(json);
        Assert.Equal(3, cues.Count);
        Assert.Equal(new SubtitleCue(1, 5, "one two"), cues[0]);
        var cut = Subtitles.Cut(cues, 2, 7, noOverlap: true);
        Assert.Equal([new SubtitleCue(0, 2, "one two"), new SubtitleCue(2, 5, "three\nfour")], cut);
        Assert.StartsWith("1\r\n00:00:00,000 --> 00:00:02,000\r\none two\r\n\r\n2\r\n", Subtitles.ToSrt(cut));
        Assert.Contains("01:00:01,500", Subtitles.ToSrt([new SubtitleCue(3601.5, 3602, "x")]));
    }

    [Fact]
    public void Live_pieces_cover_the_requested_time()
    {
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        var head = new LiveSectionDownloader.Head(1000, 5000);
        Assert.Equal((939, 976), LiveSectionDownloader.Pieces(head, now, new AiredRange(now.AddMinutes(-5), now.AddMinutes(-2))));
        Assert.Equal((987, 1000), LiveSectionDownloader.Pieces(head, now, new AiredRange(now.AddMinutes(-1), now)));
        // Reaching back past the start of the stream begins at its start.
        Assert.Equal(0, LiveSectionDownloader.Pieces(head, now, new AiredRange(now.AddHours(-9), now)).First);
        Assert.Throws<ToolException>(() => LiveSectionDownloader.Pieces(head, now, new AiredRange(now.AddHours(-9), now.AddHours(-8))));
        Assert.Equal("https://x/v?a=1&sq=7", LiveSectionDownloader.PieceUrl("https://x/v?a=1", 7));
        Assert.Equal("https://x/v/a/1/sq/7", LiveSectionDownloader.PieceUrl("https://x/v/a/1/", 7));
    }

    [Fact]
    public void Queue_survives_a_restart()
    {
        var path = Path.Combine(Path.GetTempPath(), "ytd-queue-" + Guid.NewGuid().ToString("N"), "queue.json");
        try
        {
            Assert.Empty(QueueStore.Load(path));
            var now = DateTimeOffset.Now;
            SavedDownload[] items =
            [
                new("a", "d", @"C:\x", "https://a", new QualityPreference(QualityKind.MaxHeight, 1080), new TimeRange(1.5, 20), CutMode.Exact, "w:en"),
                new("b", "d", @"C:\x", "https://b", QualityPreference.Best, Aired: new AiredRange(now.AddMinutes(-5), now)),
            ];
            QueueStore.Save(items, path);
            Assert.Equal(items, QueueStore.Load(path));
            File.WriteAllText(path, "[{\"Title\":\"no link\"}, null]");
            Assert.Empty(QueueStore.Load(path));
            File.WriteAllText(path, "broken");
            Assert.Empty(QueueStore.Load(path));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void Every_quality_row_is_found_again_after_a_restart()
    {
        var options = QualityCatalog.Build(Video());
        Assert.All(options, o => Assert.Equal(o, QualityCatalog.Resolve(options, QualityCatalog.PreferenceFor(o))));
    }

    [Fact]
    public void Only_a_newer_release_is_announced()
    {
        static string Json(string tag, string page = "https://github.com/a/b/releases/tag/x") => $$"""{"tag_name":"{{tag}}","html_url":"{{page}}"}""";
        var current = new Version(0, 3, 0, 0);
        Assert.Equal(new Version(0, 4, 0), UpdateCheck.Parse(Json("v0.4.0"), current)!.Version);
        Assert.Null(UpdateCheck.Parse(Json("v0.3.0"), current));
        Assert.Null(UpdateCheck.Parse(Json("v0.2.9"), current));
        Assert.Null(UpdateCheck.Parse(Json("v0.4.0", "https://evil.example/"), current));
        Assert.Null(UpdateCheck.Parse("{\"message\":\"Not Found\"}", current));
    }
}
