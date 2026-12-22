using System.Buffers.Binary;
using YtDownloader.Core;

namespace YtDownloader.Core.Tests;

/// <summary>Pausing and continuing, the labels inside saved files, and what a notification says.</summary>
public sealed class QueueAndLabelTests : IDisposable
{
    readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ytd-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    static MediaInfo Info(params Chapter[] chapters) =>
        new("id", "A = b; #1 \\ c", "Channel", 100, LiveState.NotLive, "https://x/watch?v=id", null, chapters, [], Published: new DateOnly(2026, 11, 10));

    // ---- Keeping what was fetched ----

    async Task<string?> StopWith(string contents, params (string Name, string Text)[] files)
    {
        await using var work = await WorkFolder.CreateAsync(_dir);
        File.WriteAllText(work.PathOf("cut-video.mkv"), "half a cut");
        foreach (var (name, text) in files) File.WriteAllText(Path.Combine(work.Streams, name), text);
        return await work.SetAsideAsync(contents);
    }

    static IEnumerable<string> Names(WorkFolder work) => Directory.GetFiles(work.Streams).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal);

    [Fact]
    public async Task A_stopped_download_is_continued_where_it_was()
    {
        var kept = await StopWith("id 1:10 2:20", ("1.mp4", "whole"), ("2.webm.part", "half"));
        Assert.NotNull(kept);
        // Another download starting meanwhile, here or in another window, leaves it alone.
        await using (var other = await WorkFolder.CreateAsync(_dir)) Assert.False(other.HasStreams);

        await using (var again = await WorkFolder.CreateAsync(_dir, kept, "id 1:10 2:20"))
        {
            Assert.True(again.HasStreams);
            Assert.Equal(["1.mp4", "2.webm.part"], Names(again));
            Assert.False(File.Exists(again.PathOf("cut-video.mkv")));
            // While it is running again it can't be taken a second time.
            await using var second = await WorkFolder.CreateAsync(_dir, kept, "id 1:10 2:20");
            Assert.NotEqual(again.FullName, second.FullName);
        }
        Assert.Empty(Directory.GetDirectories(_dir));
    }

    [Fact]
    public async Task Kept_files_of_other_streams_are_not_used()
    {
        var kept = await StopWith("id 1:10", ("1.mp4.part", "half"));
        await using var work = await WorkFolder.CreateAsync(_dir, kept, "id 1:11");
        Assert.False(work.HasStreams);
        Assert.Single(Directory.GetDirectories(_dir));
    }

    [Fact]
    public async Task Only_files_that_can_be_continued_are_kept()
    {
        Assert.Null(await StopWith("x"));
        Assert.Null(await StopWith("x", ("1.mp4.part", "half"), ("1.mp4.ytdl", "{}"), ("1.mp4.part-Frag3", "x"), ("3.mp4.part", "")));
        Assert.Empty(Directory.GetDirectories(_dir));

        var kept = await StopWith("x", ("1.mp4", "whole"), ("1.temp.mp4", "half"), ("2.webm.part", "half"), ("2.webm.ytdl", "{}"));
        await using var work = await WorkFolder.CreateAsync(_dir, kept, "x");
        Assert.Equal(["1.mp4"], Names(work));
    }

    [Fact]
    public async Task A_forgotten_download_is_cleaned_up_in_the_end()
    {
        var kept = Path.Combine(_dir, (await StopWith("x", ("1.mp4.part", "half")))!);
        File.SetLastWriteTimeUtc(Path.Combine(kept, "kept"), DateTime.UtcNow.AddDays(-29));
        WorkFolder.DeleteLeftovers(_dir);
        Assert.True(Directory.Exists(kept));
        File.SetLastWriteTimeUtc(Path.Combine(kept, "kept"), DateTime.UtcNow.AddDays(-31));
        WorkFolder.DeleteLeftovers(_dir);
        Assert.False(Directory.Exists(kept));
    }

    [Fact]
    public async Task Only_the_apps_own_folders_can_be_discarded()
    {
        var save = Directory.CreateDirectory(Path.Combine(_dir, "save")).FullName;
        var mine = Directory.CreateDirectory(Path.Combine(_dir, "mine")).FullName;
        foreach (var name in new[] { "", "..", @"..\mine", mine, @".partial-x\..\..\mine", "mine" })
        {
            WorkFolder.Discard(save, name);
            await using var work = await WorkFolder.CreateAsync(save, name);
            Assert.Equal(save, Path.GetDirectoryName(work.FullName));
        }
        Assert.True(Directory.Exists(mine));
        Assert.True(Directory.Exists(save));

        var kept = await StopWith("x", ("1.mp4.part", "half"));
        WorkFolder.Discard(_dir, kept!);
        Assert.False(Directory.Exists(Path.Combine(_dir, kept!)));
        WorkFolder.Discard(_dir, kept!);
        WorkFolder.Discard(Path.Combine(_dir, "not there"), kept!);
    }

    [Fact]
    public void A_queue_saved_by_an_older_version_still_loads()
    {
        var path = Path.Combine(_dir, "queue.json");
        File.WriteAllText(path, """[{"Title":"a","Detail":"d","Folder":"C:\\x","Url":"https://a","Quality":{"Kind":0,"MaxHeight":0},"Range":null,"Cut":0,"Subtitles":null,"Aired":null}]""");
        var old = Assert.Single(QueueStore.Load(path));
        Assert.Null(old.Partial);
        Assert.False(old.Paused);
        Assert.Null(old.Failed);
    }

    [Fact]
    public void What_is_brought_back_is_summed_up()
    {
        Assert.Equal("Continuing 1 download from last time.", QueueSummary.DescribeRestored(1, 0, false));
        Assert.Equal("Continuing 2 downloads from last time. 1 download failed and can be retried.", QueueSummary.DescribeRestored(2, 1, false));
        Assert.Equal("The queue is still paused, with 2 downloads in it. Press Resume to continue.", QueueSummary.DescribeRestored(2, 0, true));
        Assert.Equal("3 downloads failed last time. Press Retry failed to try again.", QueueSummary.DescribeRestored(0, 3, false));
    }

    // ---- Failures that would hit the whole queue ----

    [Theory]
    [InlineData("ERROR: [youtube] abc: Sign in to confirm you’re not a bot. Use --cookies-from-browser or --cookies for the authentication.", "YouTube is checking for bots.")]
    [InlineData("ERROR: [youtube] abc: Video unavailable. This content isn't available, try again later. The current session has been rate-limited by YouTube for up to an hour. It is recommended to use `-t sleep` to add a delay", "YouTube has had too many requests")]
    [InlineData("ERROR: [youtube] abc: Unable to download API page: HTTP Error 429: Too Many Requests (caused by <HTTPError 429: Too Many Requests>)", "YouTube has had too many requests")]
    [InlineData("ERROR: [youtube] abc: Unable to download API page: HTTPSConnection(host='www.youtube.com', port=443): Failed to resolve 'www.youtube.com' ([Errno 11001] getaddrinfo failed)", "There's no connection")]
    [InlineData("ERROR: unable to write data: [Errno 28] No space left on device", "The disk is full.")]
    [InlineData("ERROR: could not find firefox cookies database in 'C:/x'", "The sign-in couldn't be read.")]
    [InlineData("Your cookies file is missing. Pick it again under Sign in.", "Your cookies file is missing.")]
    [InlineData("Couldn't start yt-dlp.exe. Check that it's installed.", "Couldn't start yt-dlp.exe.")]
    public void A_cause_that_hits_every_video_stops_the_queue(string message, string shown)
    {
        Assert.True(ErrorText.HitsEveryVideo(new ToolException(message)));
        Assert.StartsWith(shown, ErrorText.Friendly(message));
    }

    [Fact]
    public void An_ffmpeg_that_lacks_something_is_what_the_error_is_about() =>
        Assert.StartsWith("The ffmpeg installed on this PC", ErrorText.Friendly(ProcessRunner.LastErrorLine(
            "[aost#0:0 @ 01] Unknown encoder 'libmp3lame'\nError opening output file x.mp3.\nError opening output files: Encoder not found\n")));

    [Theory]
    [InlineData("ERROR: [youtube] abc: Private video. Sign in if you've been granted access to this video. Use --cookies-from-browser or --cookies for the authentication.")]
    [InlineData("ERROR: [youtube] abc: Sign in to confirm your age. This video may be inappropriate for some users. Use --cookies-from-browser or --cookies for the authentication.")]
    [InlineData("ERROR: [youtube] abc: Join this channel to get access to members-only content like this video, and other exclusive perks.")]
    [InlineData("ERROR: [youtube] abc: Video unavailable. This video has been removed by the uploader")]
    [InlineData("ERROR: unable to download video data: HTTP Error 403: Forbidden")]
    [InlineData("This link isn't a single video.")]
    public void A_cause_in_one_video_does_not_stop_the_queue(string message) =>
        Assert.False(ErrorText.HitsEveryVideo(new ToolException(message)));

    [Fact]
    public void A_full_disk_or_missing_folder_is_recognized_in_any_language()
    {
        var full = new IOException("Es steht nicht genug Speicherplatz auf dem Datenträger zur Verfügung.", unchecked((int)0x80070070));
        Assert.True(ErrorText.HitsEveryVideo(full));
        Assert.StartsWith("The disk is full.", ErrorText.Friendly(full));
        Assert.True(ErrorText.HitsEveryVideo(new DirectoryNotFoundException()));
        Assert.False(ErrorText.HitsEveryVideo(new IOException("The file is in use.")));
    }

    // ---- Labels ----

    [Fact]
    public void Labels_are_written_so_that_ffmpeg_reads_them_back()
    {
        var text = FileLabels.For(Info(new Chapter("One = 1", 0, 40.5), new Chapter("Two\nlines", 40.5, 100))).ToFfmetadata();
        Assert.Equal(
            ";FFMETADATA1\ntitle=A \\= b\\; \\#1 \\\\ c\nartist=Channel\ndate=2026-11-10\ncomment=https://x/watch?v\\=id\n"
            + "[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=40500\ntitle=One \\= 1\n"
            + "[CHAPTER]\nTIMEBASE=1/1000\nSTART=40500\nEND=100000\ntitle=Two\\\nlines\n", text);
        // What isn't known is left out.
        Assert.Equal(";FFMETADATA1\ntitle=t\n", new FileLabels("t", null, null, "", []).ToFfmetadata());
    }

    [Fact]
    public void A_section_gets_its_own_chapters_and_times()
    {
        var info = Info(new Chapter("a", 0, 20), new Chapter("b", 20, 50), new Chapter("c", 50, 80), new Chapter("d", 80, 100));
        // The cut starts 2 seconds early, inside chapter a, which wasn't asked for.
        var labels = FileLabels.For(info, new TimeRange(20, 60), from: 18);
        Assert.Equal([new Chapter("b", 0, 32), new Chapter("c", 32, 42)], labels.Chapters);
        Assert.EndsWith(" [0:00:20-0:01:00]", labels.Title);

        // To the end of a video, with the end left open.
        labels = FileLabels.For(info, new TimeRange(90, TimeRange.OpenEnd), from: 90);
        Assert.Equal([new Chapter("d", 0, 10)], labels.Chapters);
        Assert.EndsWith(" [0:01:30-0:01:40]", labels.Title);
        Assert.Equal(info.Chapters, FileLabels.For(info).Chapters);
    }

    [Fact]
    public void Every_file_type_gets_its_cover_its_own_way()
    {
        FinishInput video = new("v.mkv", "v:0"), audio = new("a.mka", "a:0");
        string Line(string output, params FinishInput[] inputs) => string.Join(' ', Finisher.Args(inputs, "l.txt", "c.jpg", output));

        Assert.Equal("-v error -y -i v.mkv -i a.mka -f ffmetadata -i l.txt -map 0:v:0 -map 1:a:0 -map_metadata 2 -map_chapters 2 -c copy "
            + "-attach c.jpg -metadata:s:t mimetype=image/jpeg -metadata:s:t filename=cover.jpg o.mkv", Line("o.mkv", video, audio));
        Assert.Equal("-v error -y -i v.mkv -i a.mka -f ffmetadata -i l.txt -i c.jpg -map 0:v:0 -map 1:a:0 -map 3:v:0 -map_metadata 2 -map_chapters 2 -c copy "
            + "-disposition:v:1 attached_pic -movflags +faststart o.mp4", Line("o.mp4", video, audio));
        Assert.Contains("-map 2:v:0 -map_metadata 1 -map_chapters 1 -c copy -disposition:v:0 attached_pic", Line("o.m4a", audio));
        Assert.Equal("-v error -y -i a.mka -f ffmetadata -i l.txt -i c.jpg -map 0:a:0 -map 2:v:0 -map_metadata 1 -map_chapters 1 -c copy -c:a libmp3lame -q:a 0 "
            + "-id3v2_version 3 -disposition:v:0 attached_pic -metadata:s:v comment=Cover (front) o.mp3", Line("o.mp3", audio));
        // In an Ogg file the cover is part of the labels.
        Assert.DoesNotContain("c.jpg", Line("o.opus", audio));
        Assert.Contains("METADATA_BLOCK_PICTURE=", FileLabels.For(Info()).ToFfmetadata([1, 2, 3]));
        // A recording keeps every stream it has, and without labels it is only repackaged.
        Assert.Equal("-v error -y -i r1 -i r2 -map 0 -map 1 -c copy o.mkv", string.Join(' ', Finisher.Args([new("r1", ""), new("r2", "")], null, null, "o.mkv")));
    }

    [Fact]
    public void The_cover_of_an_ogg_file_is_a_proper_picture_block()
    {
        byte[] jpeg = [0xFF, 0xD8, 1, 2, 3];
        var line = FileLabels.For(Info()).ToFfmetadata(jpeg).Split('\n').Single(l => l.StartsWith("METADATA_BLOCK_PICTURE=", StringComparison.Ordinal));
        var block = Convert.FromBase64String(line["METADATA_BLOCK_PICTURE=".Length..].Replace("\\=", "="));
        Assert.Equal(3, BinaryPrimitives.ReadInt32BigEndian(block));
        Assert.Equal(10, BinaryPrimitives.ReadInt32BigEndian(block.AsSpan(4)));
        Assert.Equal("image/jpeg"u8, block.AsSpan(8, 10));
        Assert.Equal(jpeg.Length, BinaryPrimitives.ReadInt32BigEndian(block.AsSpan(38)));
        Assert.Equal(jpeg, block[42..]);
    }

    [Fact]
    public void The_publish_date_is_read_when_there_is_one()
    {
        MediaInfo Read(string extra) => YtDlpJson.Parse($$"""{"id":"a","title":"t"{{extra}}}""").Video!;
        Assert.Equal(new DateOnly(2016, 4, 6), Read(",\"upload_date\":\"20160406\"").Published);
        Assert.Null(Read("").Published);
        Assert.Null(Read(",\"upload_date\":\"soon\"").Published);
    }

    // ---- Original quality ----

    [Fact]
    public void A_picture_enlarged_by_AI_is_not_offered()
    {
        StreamFormat Stream(string id, int height, string codec, double kbps) =>
            new(id, "mp4", height * 16 / 9, height, 30, codec, null, kbps, null, "https", "SDR", null, -1);
        var info = Info() with { Formats = [Stream("398", 720, "av01", 216), Stream("248-sr", 1080, "vp9", 777), Stream("399-sr", 1080, "av01", 585)] };
        Assert.Equal("398", Assert.Single(QualityCatalog.Build(info)).Video!.Id);
    }

    // ---- Notifications ----

    [Fact]
    public void A_notification_sums_up_the_queue()
    {
        (string, string)? Of(int saved, int failed)
        {
            var s = new QueueSummary();
            for (int i = 1; i <= saved; i++) s.Saved($"Video {i}");
            for (int i = 1; i <= failed; i++) s.Failed($"Bad {i}", "It's private.");
            return s.Describe();
        }
        Assert.Null(Of(0, 0));
        Assert.Equal(("Download finished", "Video 1"), Of(1, 0));
        Assert.Equal(("Download failed", "Bad 1: It's private."), Of(0, 1));
        Assert.Equal(("Downloads finished", "3 saved"), Of(3, 0));
        Assert.Equal(("Downloads finished", "2 saved, 1 failed"), Of(2, 1));
        Assert.Equal(("Downloads failed", "None of the 2 could be saved"), Of(0, 2));
    }
}
