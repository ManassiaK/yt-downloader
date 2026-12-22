using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using YtDownloader.Core;

namespace YtDownloader.Core.Tests;

/// <summary>Whole downloads, from the request to the saved file, with a fake YouTube and fake programs.</summary>
public sealed class DownloaderTests : IDisposable
{
    const int Piece = PieceFile.PieceSize;
    const string Url = "https://www.youtube.com/watch?v=abc";

    readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ytd-" + Guid.NewGuid().ToString("N"))).FullName;
    readonly Scenario _tools;
    readonly YouTube _youTube = new();
    readonly HttpClient _http;
    readonly List<DownloadProgress> _progress = [];

    public DownloaderTests()
    {
        _tools = new Scenario(Path.Combine(_dir, "yt-dlp"));
        _http = new HttpClient(_youTube);
    }

    public void Dispose()
    {
        _http.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    string Saved => Path.Combine(_dir, "saved");
    string[] SavedNames => Directory.GetFileSystemEntries(Saved).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToArray();

    // ---- A fake YouTube ----

    /// <summary>100 seconds each: the picture has 200 kB for every second, which makes 4 pieces, and the sound has 1 kB.</summary>
    static readonly byte[] Picture = Media(0, 100, 200_000), Sound = Media(0, 100, 1_000);

    static byte[] Media(double start, double end, int rate, string mark = "")
    {
        var bytes = new byte[(int)((end - start) * rate)];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(128 + i % 101);
        Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"SPAN {start},{end} RATE {rate}\n{mark}")).CopyTo(bytes, 0);
        return bytes;
    }

    /// <summary>Serves files by ranges, and a stream that has just ended by fragments of 5 seconds.</summary>
    sealed class YouTube : HttpMessageHandler
    {
        public readonly ConcurrentQueue<string> Asked = new();
        public readonly Dictionary<string, byte[]> Files = new() { ["/137"] = Picture, ["/140"] = Sound };
        public Func<string, HttpResponseMessage?> Misbehave = _ => null;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var url = request.RequestUri!;
            if (url.Query.Split("sq=") is [_, var number])
            {
                var fragment = $"{url.AbsolutePath}#{number}";
                Asked.Enqueue(fragment);
                return Task.FromResult(Misbehave(fragment) ?? Fragment(url.AbsolutePath, int.Parse(number, CultureInfo.InvariantCulture)));
            }
            var range = request.Headers.Range!.Ranges.Single();
            var file = Files[url.AbsolutePath];
            int from = (int)range.From!.Value, to = (int)Math.Min(range.To!.Value, file.Length - 1);
            var piece = $"{url.AbsolutePath}#{from / Piece}";
            Asked.Enqueue(piece);
            if (Misbehave(piece) is { } odd) return Task.FromResult(odd);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(file, from, to - from + 1) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, file.Length);
            return Task.FromResult(response);
        }

        static HttpResponseMessage Fragment(string stream, int number)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(FragmentOf(stream, number)) };
            response.Headers.Add("X-Head-Seqnum", "19");
            response.Headers.Add("X-Head-Time-Millis", "95000");
            return response;
        }

        public static byte[] FragmentOf(string stream, int number) => Media(number * 5, number * 5 + 5, 100, $"{stream}#{number};");
    }

    // ---- Requests ----

    static StreamFormat Format(string id, bool sound, string protocol) => sound
        ? new(id, "m4a", null, null, null, null, "mp4a.40.2", 128, Sound.Length, protocol, null, 2, -1)
        : new(id, "mp4", 1920, 1080, 30, "avc1.640028", null, 1600, Picture.Length, protocol, "SDR", null, -1);

    static StreamAddress Address(string url) => new(url, new Dictionary<string, string>());

    /// <summary>A video as it is when it was just looked up, with addresses that work.</summary>
    static MediaInfo Info(string title = "Clip", string protocol = "https", string? thumbnail = "https://img.test/cover") =>
        new("abc", title, "Channel", 100, LiveState.NotLive, Url, thumbnail, [new Chapter("One", 0, 50), new Chapter("Two", 50, 100)],
            [Format("137", false, protocol), Format("140", true, protocol)], Addresses: new Dictionary<string, StreamAddress>
            {
                ["137"] = Address("https://video.test/137?rate=200000"), ["140"] = Address("https://video.test/140?rate=1000"),
            });

    DownloadRequest Request(MediaInfo info, TimeRange? range = null, CutMode cut = CutMode.Lossless, SubtitleTrack? subtitles = null, QualityKind quality = QualityKind.Best) =>
        new(info, QualityCatalog.Resolve(QualityCatalog.Build(info), new QualityPreference(quality)), range, cut, Saved, subtitles);

    Task<DownloadResult> Run(DownloadRequest request, PartialDownload? partial = null, CancellationToken ct = default) =>
        new Downloader(_tools.Tools, _http) { Pause = TimeSpan.Zero }.RunAsync(request, new SyncProgress<DownloadProgress>(_progress.Add), partial, ct);

    /// <summary>What yt-dlp says when it is asked for the addresses again. It isn't said where in them a section is.</summary>
    void OfferNewAddresses() => _tools.Answer("addresses", "137\thttps://video.test/137?new=1\t{}\tNA\n140\thttps://video.test/140?new=1\t{}\tNA\n");

    int[] AskedOf(string stream) => _youTube.Asked.Where(a => a.StartsWith(stream + "#", StringComparison.Ordinal))
        .Select(a => int.Parse(a.Split('#')[1], CultureInfo.InvariantCulture)).Order().ToArray();

    /// <summary>Holds an answer back until pieces 0 and 1 of the picture are on the disk, so that there is something to keep whatever else is slow.</summary>
    void WaitForTwoPieces() => Assert.True(SpinWait.SpinUntil(() =>
    {
        if (Directory.GetFiles(Saved, "137.mp4.pieces", SearchOption.AllDirectories) is not [var path]) return false;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        file.Position = 2 * Piece - 1;
        if (file.ReadByte() <= 0) return false;
        Thread.Sleep(50); // For the app to note down the piece that was just written.
        return true;
    }, TimeSpan.FromSeconds(20)));

    static HttpResponseMessage Refuse(HttpStatusCode code = HttpStatusCode.Forbidden) => new(code);

    static readonly SubtitleTrack English = new("en", "English", false);
    const string SubtitlesAsSent = """{"events":[{"tStartMs":21000,"dDurationMs":2000,"segs":[{"utf8":"Hello"}]},{"tStartMs":70000,"dDurationMs":2000,"segs":[{"utf8":"Later"}]}]}""";

    // ---- Whole videos ----

    [Fact]
    public async Task A_whole_video_is_saved_with_its_picture_sound_labels_cover_and_subtitles()
    {
        _tools.Save("subtitles", "subs.en.json3", Encoding.UTF8.GetBytes(SubtitlesAsSent));
        var result = await Run(Request(Info(), subtitles: English));

        Assert.Equal(Path.Combine(Saved, "Clip.mp4"), result.Path);
        Assert.Null(result.Note);
        // Nothing else is left in the folder.
        Assert.Equal(["Clip.mp4", "Clip.srt"], SavedNames);
        var file = File.ReadAllText(result.Path);
        Assert.Contains($"<{FakeTools.HashOf(Picture)}>", file);
        Assert.Contains($"<{FakeTools.HashOf(Sound)}>", file);
        Assert.Contains("title=Clip", file);
        Assert.Contains("title=Two", file);
        Assert.Contains("cover of https://img.test/cover", file);
        Assert.Contains("00:00:21,000 --> 00:00:23,000\r\nHello", File.ReadAllText(Path.Combine(Saved, "Clip.srt")));
        // The addresses came with the video, so YouTube wasn't asked for them again.
        Assert.Equal(["subtitles"], _tools.Calls);
    }

    [Fact]
    public async Task Progress_only_goes_forward_and_ends_at_the_end()
    {
        await Run(Request(Info(), new TimeRange(60, 70)));
        Assert.Equal(DownloadStage.Starting, _progress[0].Stage);
        Assert.Equal(new DownloadProgress(DownloadStage.Done, 1), _progress[^1]);
        Assert.Equal(_progress.Select(p => p.Stage).Order(), _progress.Select(p => p.Stage));
        var fractions = _progress.Select(p => p.Fraction).OfType<double>().ToList();
        Assert.Equal(fractions.Order(), fractions);
        Assert.All([DownloadStage.Downloading, DownloadStage.Cutting, DownloadStage.Finishing], s => Assert.Contains(_progress, p => p.Stage == s));
    }

    [Fact]
    public async Task Sound_alone_does_not_fetch_the_picture()
    {
        var result = await Run(Request(Info(), quality: QualityKind.AudioOnly));
        Assert.Equal("Clip.m4a", Path.GetFileName(result.Path));
        Assert.Contains($"<{FakeTools.HashOf(Sound)}>", File.ReadAllText(result.Path));
        Assert.Empty(AskedOf("/137"));
    }

    [Fact]
    public async Task An_mp3_is_made_from_the_sound_alone()
    {
        var result = await Run(Request(Info(), quality: QualityKind.Mp3));
        Assert.Equal("Clip.mp3", Path.GetFileName(result.Path));
        Assert.Null(result.Note);
        var file = File.ReadAllText(result.Path);
        Assert.Contains($"<{FakeTools.HashOf(Sound)}>", file);
        Assert.Contains("-c:a libmp3lame", file);
        Assert.Empty(AskedOf("/137"));
        // It says what takes the time.
        Assert.Contains(_progress, p => p.Stage == DownloadStage.Converting);
        Assert.DoesNotContain(_progress, p => p.Stage == DownloadStage.Finishing);
    }

    // ---- Sections ----

    [Fact]
    public async Task Of_a_section_only_the_part_that_holds_it_is_fetched()
    {
        _tools.Save("subtitles", "subs.en.json3", Encoding.UTF8.GetBytes(SubtitlesAsSent));
        var result = await Run(Request(Info(), new TimeRange(70, 75), subtitles: English));

        Assert.Equal("Clip [0.01.10-0.01.15].mp4", Path.GetFileName(result.Path));
        // From 60 seconds, a megabyte early, to 85, a megabyte late: that begins in piece 2. The first holds the index.
        Assert.Equal([0, 2, 3], AskedOf("/137"));
        var file = File.ReadAllText(result.Path);
        Assert.Contains("SPAN 68,75", file);
        // The picture starts at the keyframe before, at 68 seconds, and the sound and the subtitles with it.
        Assert.Contains("-ss 38 -copyts", file);
        Assert.Contains("-ss 68 -to 75", file);
        var subtitles = File.ReadAllText(Path.ChangeExtension(result.Path, ".srt"));
        Assert.Contains("00:00:02,000 --> 00:00:04,000\r\nLater", subtitles);
        Assert.DoesNotContain("Hello", subtitles);

        _youTube.Asked.Clear();
        await Run(Request(Info(), new TimeRange(5, 10)));
        // The end is at 20 seconds, or 4 MB, and a megabyte to spare.
        Assert.Equal([0], AskedOf("/137"));
    }

    [Fact]
    public async Task An_exact_cut_starts_where_it_was_asked_to()
    {
        var result = await Run(Request(Info(), new TimeRange(60, 75), CutMode.Exact));
        var file = File.ReadAllText(result.Path);
        Assert.Contains("libx264", file);
        Assert.Contains("-ss 60 -to 75", file);
    }

    [Fact]
    public async Task A_section_to_the_end_is_not_cut_at_the_listed_length()
    {
        // The streams run a little past the 99 seconds that are listed.
        var result = await Run(Request(Info() with { Duration = 99 }, new TimeRange(90, 99)));
        Assert.Contains("SPAN 88,100", File.ReadAllText(result.Path));
        Assert.Equal("Clip [0.01.30-0.01.39].mp4", Path.GetFileName(result.Path));
    }

    [Fact]
    public async Task When_the_index_is_wrong_the_rest_is_fetched_too()
    {
        // By this address the section is in the first piece. It isn't.
        var info = Info();
        var wrong = new Dictionary<string, StreamAddress>(info.Addresses!) { ["137"] = Address("https://video.test/137?rate=1000") };
        var result = await Run(Request(info with { Addresses = wrong }, new TimeRange(60, 75)));
        Assert.Equal([0, 1, 2, 3], AskedOf("/137"));
        Assert.Contains("SPAN 58,75", File.ReadAllText(result.Path));
        Assert.Equal(["Clip [0.01.00-0.01.15].mp4"], SavedNames);
    }

    [Fact]
    public async Task A_section_that_cannot_be_looked_up_is_cut_from_the_whole_stream()
    {
        OfferNewAddresses();
        var info = Info();
        var unclear = new Dictionary<string, StreamAddress>(info.Addresses!) { ["137"] = Address("https://video.test/137") };
        var result = await Run(Request(info with { Addresses = unclear }, new TimeRange(5, 10)));
        Assert.Equal([0, 1, 2, 3], AskedOf("/137"));
        Assert.Contains("SPAN 3,10", File.ReadAllText(result.Path));
    }

    // ---- When it doesn't go well ----

    [Fact]
    public async Task What_is_missing_from_a_download_is_said_and_does_not_stop_it()
    {
        _tools.Fail("subtitles", "ERROR: no such thing");
        var result = await Run(Request(Info(thumbnail: "https://img.test/" + FakeTools.Broken), subtitles: English));
        Assert.Equal("subtitles couldn't be fetched, and the cover couldn't be added", result.Note);
        Assert.Equal(["Clip.mp4"], SavedNames);
        Assert.Contains("title=Clip", File.ReadAllText(result.Path));
    }

    [Fact]
    public async Task A_file_is_saved_without_labels_when_those_cannot_be_written()
    {
        var result = await Run(Request(Info(title: "Clip " + FakeTools.Broken)));
        Assert.Equal("the title and cover couldn't be added", result.Note);
        Assert.Contains($"<{FakeTools.HashOf(Picture)}>", File.ReadAllText(result.Path));
    }

    [Theory]
    [InlineData("""{"events":[]}""", "no subtitles in this part")]
    [InlineData("<html>", "subtitles couldn't be read")]
    public async Task Subtitles_that_are_no_use_are_left_out(string sent, string note)
    {
        _tools.Save("subtitles", "subs.en.json3", Encoding.UTF8.GetBytes(sent));
        Assert.Equal(note, (await Run(Request(Info(), subtitles: English))).Note);
        Assert.Equal(["Clip.mp4"], SavedNames);
    }

    [Fact]
    public async Task Addresses_that_have_run_out_are_asked_for_again()
    {
        _tools.Answer("addresses", "137\thttps://video.test/137?rate=200000\t{}\tNA\n140\thttps://video.test/140?rate=1000\t{}\tNA\n");
        var old = Info() with { Addresses = new Dictionary<string, StreamAddress> { ["137"] = Address("https://old.test/137?expire=1000"), ["140"] = Address("https://old.test/140?expire=1000") } };
        await Run(Request(old));
        Assert.Equal(["addresses"], _tools.Calls);
        var asked = _tools.ArgumentsOf("addresses");
        Assert.Equal("137,140", asked[Array.IndexOf(asked, "-f") + 1]);
        Assert.Equal(Url, asked[^1]);
    }

    [Fact]
    public async Task When_YouTube_refuses_a_stream_yt_dlp_gets_to_try()
    {
        _youTube.Misbehave = _ => Refuse();
        OfferNewAddresses();
        _tools.Save("download", "137.mp4", Picture);
        _tools.Save("download", "140.m4a", Sound);

        var result = await Run(Request(Info(), new TimeRange(60, 75)));
        Assert.Equal("download", _tools.Calls[^1]);
        var asked = _tools.ArgumentsOf("download");
        Assert.Equal("137,140", asked[Array.IndexOf(asked, "-f") + 1]);
        Assert.Contains("SPAN 58,75", File.ReadAllText(result.Path));
        Assert.Contains(_progress, p => p is { Stage: DownloadStage.Downloading, BytesPerSecond: 1000 });
        Assert.Equal(["Clip [0.01.00-0.01.15].mp4"], SavedNames);
    }

    [Fact]
    public async Task Pieces_of_two_versions_of_a_video_are_never_mixed()
    {
        // YouTube replaces the picture while it is being fetched: from piece 2 on, it has another size.
        _youTube.Misbehave = piece =>
        {
            if (piece is not ("/137#2" or "/137#3")) return null;
            WaitForTwoPieces();
            var other = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[Piece]) };
            long from = Piece * (piece[^1] - '0');
            other.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, from + Piece - 1, Piece * 9L);
            return other;
        };
        var now = Media(0, 100, 1_000, "the new version");
        _tools.Save("download", "137.mp4", now);
        _tools.Save("download", "140.m4a", Sound);
        var result = await Run(Request(Info()));
        Assert.Contains($"<{FakeTools.HashOf(now)}>", File.ReadAllText(result.Path));
        Assert.Equal(["Clip.mp4"], SavedNames);
    }

    [Fact]
    public async Task When_yt_dlp_fails_too_its_reason_is_given()
    {
        _youTube.Misbehave = _ => Refuse();
        _tools.Fail("addresses", "ERROR: gone");
        _tools.Fail("download", "WARNING: noise\nERROR: [youtube] abc: This video is private\n");
        var error = await Assert.ThrowsAsync<ToolException>(() => Run(Request(Info())));
        Assert.Contains("This video is private", error.Message);
        Assert.Empty(SavedNames);
    }

    [Fact]
    public async Task Too_many_requests_are_not_followed_by_more()
    {
        _youTube.Misbehave = _ => Refuse(HttpStatusCode.TooManyRequests);
        Assert.True(ErrorText.HitsEveryVideo(await Assert.ThrowsAsync<ToolException>(() => Run(Request(Info())))));
        Assert.Empty(_tools.Calls);
        Assert.Empty(SavedNames);
    }

    // ---- Stopping and continuing ----

    [Fact]
    public async Task A_paused_download_continues_with_the_pieces_it_lacks()
    {
        using var stop = new CancellationTokenSource();
        var partial = new PartialDownload();
        _youTube.Misbehave = piece =>
        {
            if (piece is not ("/137#2" or "/137#3")) return null;
            partial.KeepWhenStopped = true;
            stop.Cancel();
            throw new HttpRequestException("reset");
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(Request(Info()), partial, stop.Token));
        Assert.Equal([partial.Folder!], SavedNames);

        _youTube.Misbehave = _ => null;
        _youTube.Asked.Clear();
        var result = await Run(Request(Info()), partial);
        Assert.DoesNotContain(0, AskedOf("/137"));
        Assert.All([2, 3], n => Assert.Contains(n, AskedOf("/137")));
        Assert.Contains($"<{FakeTools.HashOf(Picture)}>", File.ReadAllText(result.Path));
        Assert.Null(partial.Folder);
        Assert.Equal(["Clip.mp4"], SavedNames);
    }

    [Fact]
    public async Task A_cancelled_download_leaves_nothing_behind()
    {
        using var stop = new CancellationTokenSource();
        var partial = new PartialDownload();
        _youTube.Misbehave = piece => { if (piece == "/137#2") stop.Cancel(); return null; };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(Request(Info()), partial, stop.Token));
        Assert.Null(partial.Folder);
        Assert.Empty(SavedNames);
    }

    [Fact]
    public async Task A_download_that_fails_partway_is_kept_and_not_started_over()
    {
        // Two pieces of the picture come in, and then nothing does.
        _youTube.Misbehave = piece =>
        {
            if (piece is not ("/137#2" or "/137#3")) return null;
            WaitForTwoPieces();
            throw new HttpRequestException("reset");
        };
        OfferNewAddresses();
        var partial = new PartialDownload();
        await Assert.ThrowsAsync<ConnectionLostException>(() => Run(Request(Info()), partial));
        Assert.Equal([partial.Folder!], SavedNames);
        Assert.DoesNotContain("download", _tools.Calls);
    }

    [Fact]
    public async Task Streams_that_cannot_be_used_are_not_kept_for_another_try()
    {
        _youTube.Files["/137"] = Media(0, 100, 1_000, FakeTools.Unreadable);
        var partial = new PartialDownload();
        await Assert.ThrowsAsync<ToolException>(() => Run(Request(Info()), partial));
        Assert.Null(partial.Folder);
        Assert.Empty(SavedNames);
    }

    // ---- A stream that has just ended ----

    [Fact]
    public async Task Of_a_stream_in_fragments_only_those_of_the_section_are_fetched()
    {
        var result = await Run(Request(Info(protocol: "http_dash_segments"), new TimeRange(62, 74)));
        // 60 to 75 seconds is numbers 12 to 14. The sound has one more at each end.
        Assert.Equal([12, 13, 14], AskedOf("/137").Where(n => n is not (0 or 19)).Distinct());
        Assert.Equal([11, 12, 13, 14, 15], AskedOf("/140").Where(n => n != 0));
        var file = File.ReadAllText(result.Path);
        Assert.Contains("SPAN 60,74", file);
        Assert.Contains("-ss 60 -to 74", file);
        Assert.Equal(["Clip [0.01.02-0.01.14].mp4"], SavedNames);
    }

    [Fact]
    public async Task A_whole_stream_in_fragments_is_joined_in_order()
    {
        var result = await Run(Request(Info(protocol: "http_dash_segments")));
        var file = File.ReadAllText(result.Path);
        foreach (var stream in new[] { "/137", "/140" })
            Assert.Contains($"<{Encoding.UTF8.GetString([.. Enumerable.Range(0, 20).SelectMany(n => YouTube.FragmentOf(stream, n))])}>", file);
        Assert.Equal(["Clip.mp4"], SavedNames);
        Assert.Empty(_tools.Calls);
    }

    [Fact]
    public async Task When_a_fragment_is_refused_yt_dlp_gets_to_try()
    {
        _youTube.Misbehave = fragment => fragment == "/137#7" ? Refuse() : null;
        OfferNewAddresses();
        _tools.Save("download", "137.mp4", Picture);
        _tools.Save("download", "140.m4a", Sound);
        var result = await Run(Request(Info(protocol: "http_dash_segments")));
        Assert.Contains($"<{FakeTools.HashOf(Picture)}>", File.ReadAllText(result.Path));
        Assert.Equal(["Clip.mp4"], SavedNames);
    }
}
