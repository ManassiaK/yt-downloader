using System.Net;
using YtDownloader.Core;

namespace YtDownloader.Core.Tests;

/// <summary>Starting helper programs and reading what they say, and asking GitHub for a newer version.</summary>
public sealed class ProgramTests : IDisposable
{
    readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ytd-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // ---- Programs ----

    [Fact]
    public async Task What_a_program_says_and_how_it_ended_is_read()
    {
        // Titles come in every script, and arguments with spaces and quotes arrive as they are.
        var result = await ProcessRunner.RunAsync(FakeTools.Exe, ["say", "日本 \"é\" 😀", "careful", "3"]);
        Assert.Equal(new ProcessResult(3, "日本 \"é\" 😀" + Environment.NewLine, "careful" + Environment.NewLine), result);

        var lines = new List<string>();
        result = await ProcessRunner.RunAsync(FakeTools.Exe, ["say", "one\ntwo", "", "0"], lines.Add);
        Assert.Equal(["one", "two"], lines);
        Assert.Empty(result.StdOut);
    }

    [Fact]
    public async Task A_program_that_is_not_there_is_named()
    {
        var error = await Assert.ThrowsAsync<ToolException>(() => ProcessRunner.RunAsync(Path.Combine(_dir, "gone.exe"), []));
        Assert.Equal("Couldn't start gone.exe. Check that it's installed.", error.Message);
    }

    [Theory]
    [InlineData("WARNING: a\nERROR: b\r\nmore about it\n", "ERROR: b")]
    [InlineData("first\n\n  last  \n", "last")]
    [InlineData("", "The tool failed without a message.")]
    public void The_line_that_says_what_went_wrong_is_found(string said, string line) => Assert.Equal(line, ProcessRunner.LastErrorLine(said));

    [Fact]
    public void A_development_copy_of_yt_dlp_is_found_above_the_app()
    {
        var app = Directory.CreateDirectory(Path.Combine(_dir, "src", "app", "bin")).FullName;
        Assert.Equal("yt-dlp", ToolPaths.Locate(app).YtDlp);
        var copy = Path.Combine(Directory.CreateDirectory(Path.Combine(_dir, "tools")).FullName, "yt-dlp.exe");
        File.WriteAllText(copy, "");
        Assert.Equal(copy, ToolPaths.Locate(app).YtDlp);
    }

    // ---- yt-dlp ----

    [Fact]
    public async Task A_link_is_looked_up_alone_or_with_its_playlist()
    {
        var yt = new Scenario(Path.Combine(_dir, "a"));
        yt.Answer("video", """{"id":"x","title":"日本"}""");
        Assert.Equal("日本", (await new YtDlpClient(yt.Tools).ProbeAsync("https://x")).Video!.Title);
        var asked = yt.ArgumentsOf("video");
        Assert.Contains("--no-playlist", asked);
        Assert.Contains("--flat-playlist", asked);
        Assert.Equal("https://x", asked[^1]);

        var list = new Scenario(Path.Combine(_dir, "b"));
        list.Answer("video", """{"_type":"playlist","id":"p","title":"P","entries":[]}""");
        Assert.NotNull((await new YtDlpClient(list.Tools).ProbeAsync("https://x", wholePlaylist: true)).Playlist);
        Assert.Contains("--yes-playlist", list.ArgumentsOf("video"));
    }

    [Fact]
    public async Task A_link_that_cannot_be_read_gives_yt_dlps_reason()
    {
        var yt = new Scenario(_dir);
        yt.Fail("video", "WARNING: x\nERROR: [youtube] abc: Private video\n");
        Assert.Equal("ERROR: [youtube] abc: Private video", (await Assert.ThrowsAsync<ToolException>(() => new YtDlpClient(yt.Tools).ProbeAsync("https://x"))).Message);
    }

    [Fact]
    public async Task Yt_dlp_never_gets_the_users_own_cookies_file()
    {
        var mine = Path.Combine(_dir, "mine.txt");
        File.WriteAllText(mine, "secret");
        var copies = Path.Combine(_dir, "copies");
        var yt = new Scenario(Path.Combine(_dir, "yt-dlp"));
        yt.Answer("video", "{}");
        var tools = yt.Tools with { SignInChoice = mine };
        await YtDlpRunner.RunAsync(tools, [.. tools.YtDlpBase, "-J", "https://x"], copies, null, CancellationToken.None);

        var asked = yt.ArgumentsOf("video");
        Assert.DoesNotContain(mine, asked);
        Assert.Equal(copies, Path.GetDirectoryName(asked[Array.IndexOf(asked, "--cookies") + 1]));
        // The copy holds a sign-in, so it doesn't stay.
        Assert.Empty(Directory.GetFiles(copies));
        Assert.Equal("secret", File.ReadAllText(mine));
    }

    [Fact]
    public void Copies_of_the_sign_in_that_a_crash_left_are_deleted()
    {
        var mine = Path.Combine(_dir, "mine.txt");
        File.WriteAllText(mine, "secret");
        string old = Path.Combine(_dir, "cookies-old.txt"), recent = Path.Combine(_dir, "cookies-recent.txt");
        File.WriteAllText(old, "");
        File.WriteAllText(recent, "");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        CookiesCopy.Create(mine, _dir).Dispose();
        Assert.False(File.Exists(old));
        // Another download may be using this one.
        Assert.True(File.Exists(recent));
    }

    [Theory]
    [InlineData(false, "--write-subs", "--write-auto-subs")]
    [InlineData(true, "--write-auto-subs", "--write-subs")]
    public void One_set_of_subtitles_is_asked_for(bool automatic, string wanted, string unwanted)
    {
        var args = Subtitles.Args(new ToolPaths("yt-dlp", "ffmpeg", "ffprobe"), "https://x", new SubtitleTrack("zh.Hans", "Chinese", automatic), "w");
        Assert.Contains(wanted, args);
        Assert.DoesNotContain(unwanted, args);
        Assert.Contains("--skip-download", args);
        // yt-dlp reads this as a pattern.
        Assert.Equal(@"zh\.Hans", args[Array.IndexOf(args, "--sub-langs") + 1]);
    }

    // ---- Newer versions ----

    sealed class Answers(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        public HttpRequestMessage? Asked { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked = request;
            return Task.FromResult(answer());
        }
    }

    static async Task<NewVersion?> Look(HttpMessageHandler server)
    {
        using var http = new HttpClient(server) { Timeout = TimeSpan.FromMilliseconds(500) };
        return await UpdateCheck.FindAsync(http, new Version(0, 3, 0));
    }

    [Fact]
    public async Task A_newer_release_is_found_on_GitHub()
    {
        var server = new Answers(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"tag_name":"v0.4.0","html_url":"https://github.com/a/b/releases/tag/v0.4.0"}""") });
        Assert.Equal(new NewVersion(new Version(0, 4, 0), "https://github.com/a/b/releases/tag/v0.4.0"), await Look(server));
        Assert.EndsWith("/releases/latest", server.Asked!.RequestUri!.AbsolutePath);
        // GitHub refuses requests that don't say who asks.
        Assert.NotEmpty(server.Asked.Headers.UserAgent);
    }

    [Fact]
    public async Task Not_being_able_to_look_for_a_newer_version_is_no_error()
    {
        Assert.Null(await Look(new Answers(() => new HttpResponseMessage(HttpStatusCode.NotFound))));
        Assert.Null(await Look(new Answers(() => throw new HttpRequestException("no connection"))));
        Assert.Null(await Look(new Answers(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>") })));
        Assert.Null(await Look(new SilentServer()));
    }

    [Theory]
    [InlineData("YtDownloader-Setup.exe", "https://github.com/ManassiaK/yt-downloader/releases/download/v0.4.0/YtDownloader-Setup.exe", "\"sha256:ab12\"", true)]
    // Without a checksum, from elsewhere or under another name it can't be trusted, and only the page is offered.
    [InlineData("YtDownloader-Setup.exe", "https://github.com/ManassiaK/yt-downloader/releases/download/v0.4.0/YtDownloader-Setup.exe", "null", false)]
    [InlineData("YtDownloader-Setup.exe", "https://github.com/someone/else/releases/download/v0.4.0/YtDownloader-Setup.exe", "\"sha256:ab12\"", false)]
    [InlineData("YtDownloader-v0.4.0-win-x64.zip", "https://github.com/ManassiaK/yt-downloader/releases/download/v0.4.0/x.zip", "\"sha256:ab12\"", false)]
    public void An_installer_is_only_offered_when_it_can_be_checked(string name, string url, string digest, bool offered)
    {
        var json = $$"""{"tag_name":"v0.4.0","html_url":"https://github.com/a/b","assets":[{"name":"{{name}}","browser_download_url":"{{url}}","digest":{{digest}}}]}""";
        Assert.Equal(new NewVersion(new Version(0, 4, 0), "https://github.com/a/b", offered ? new PublishedFile(url, "ab12") : null),
            UpdateCheck.Parse(json, new Version(0, 3, 0)));
    }

    [Fact]
    public async Task A_new_version_is_downloaded_once_and_only_kept_when_it_matches_its_checksum()
    {
        byte[] file = [1, 2, 3];
        int asked = 0;
        using var http = new HttpClient(new Answers(() =>
        {
            asked++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file) };
        }));
        var update = new NewVersion(new Version(0, 4, 0), "", new PublishedFile("https://x/y.exe", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file))));

        var path = await AppUpdate.FetchAsync(http, update, folder: _dir);
        Assert.Equal(file, File.ReadAllBytes(path));
        // It is still there when updating had to wait, for a recording for example.
        Assert.Equal(path, await AppUpdate.FetchAsync(http, update, folder: _dir));
        Assert.Equal(1, asked);

        // One that was changed since isn't started.
        File.WriteAllBytes(path, [9]);
        await AppUpdate.FetchAsync(http, update, folder: _dir);
        Assert.Equal(file, File.ReadAllBytes(path));

        File.Delete(path);
        file = [4];
        var error = await Assert.ThrowsAsync<ToolException>(() => AppUpdate.FetchAsync(http, update, folder: _dir));
        Assert.Contains("press Update now", error.Message);
        Assert.Empty(Directory.GetFiles(_dir));

        AppUpdate.CleanUp(Path.Combine(_dir, "none"));
    }

    [Fact]
    public void The_new_version_goes_where_this_one_is()
    {
        var app = Path.Combine(_dir, "YtDownloader.App.exe");
        var start = AppUpdate.Start(Path.Combine(_dir, "setup.exe"), app);
        Assert.Contains("/DIR=" + _dir, start.ArgumentList);
        Assert.Contains("/REOPEN=" + app, start.ArgumentList);
        // A copy from the zip isn't turned into an installed one.
        Assert.Contains("/PORTABLE=yes", start.ArgumentList);

        File.WriteAllText(Path.Combine(_dir, "unins000.exe"), "");
        Assert.DoesNotContain("/PORTABLE=yes", AppUpdate.Start(Path.Combine(_dir, "setup.exe"), app).ArgumentList);
    }

    [Fact]
    public void A_copy_that_the_installer_could_not_replace_is_known()
    {
        Assert.True(AppUpdate.CanReplace(Path.Combine(_dir, "YtDownloader.App.exe")));
        Assert.Empty(Directory.GetFiles(_dir));
        Assert.False(AppUpdate.CanReplace(Path.Combine(_dir, "renamed.exe")));
        Assert.False(AppUpdate.CanReplace(Path.Combine(_dir, "gone", "YtDownloader.App.exe")));
        Assert.False(AppUpdate.CanReplace(null));
    }

    [Fact]
    public void Another_open_window_is_noticed()
    {
        var name = "ytd-test-" + Guid.NewGuid().ToString("N");
        Assert.False(QueueSlot.AnotherIsOpen(null, name));
        var (mine, _) = QueueSlot.Open(_dir, name);
        Assert.False(QueueSlot.AnotherIsOpen(mine, name));
        var (other, _) = QueueSlot.Open(_dir, name);
        Assert.True(QueueSlot.AnotherIsOpen(mine, name));
        other!.Dispose();
        Assert.False(QueueSlot.AnotherIsOpen(mine, name));
        mine!.Dispose();
    }
}
