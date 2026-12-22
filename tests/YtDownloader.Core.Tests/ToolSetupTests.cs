using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text;
using YtDownloader.Core;

namespace YtDownloader.Core.Tests;

/// <summary>These hide the programs this PC has, by changing PATH for the whole process, so nothing else may run meanwhile.</summary>
[CollectionDefinition("Hides installed programs", DisableParallelization = true)]
public sealed class HidesInstalledPrograms;

/// <summary>Getting yt-dlp, ffmpeg and a JavaScript runtime on a PC that has none of them.</summary>
[Collection("Hides installed programs")]
public sealed class ToolSetupTests : IDisposable
{
    readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ytd-" + Guid.NewGuid().ToString("N"))).FullName;
    readonly string? _path = Environment.GetEnvironmentVariable("PATH");
    readonly GitHub _gitHub = new();
    readonly HttpClient _http;
    readonly List<string> _status = [];

    public ToolSetupTests()
    {
        _http = new HttpClient(_gitHub);
        Environment.SetEnvironmentVariable("PATH", Environment.SystemDirectory);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("PATH", _path);
        _http.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    string Tools => Path.Combine(_dir, "data", "tools");
    string At(params string[] names) => Path.Combine([Tools, .. names]);

    Task<ToolPaths> Prepare() => new ToolSetup(_http, Path.Combine(_dir, "data")) { StartDirectory = Path.Combine(_dir, "app") }
        .PrepareAsync(new SyncProgress<string>(_status.Add));

    /// <summary>What a program made of the tests' own exe needs beside it.</summary>
    static readonly string[] Parts = ["YtDownloader.Core.Tests.dll", "YtDownloader.Core.dll", "YtDownloader.Core.Tests.runtimeconfig.json", "YtDownloader.Core.Tests.deps.json"];

    static byte[] Zip(string folder, params string[] programs)
    {
        using var file = new MemoryStream();
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        {
            foreach (var p in programs) zip.CreateEntryFromFile(FakeTools.Exe, folder + p, CompressionLevel.Fastest);
            foreach (var p in Parts) zip.CreateEntryFromFile(Path.Combine(AppContext.BaseDirectory, p), folder + p, CompressionLevel.Fastest);
            zip.CreateEntry("readme.txt");
        }
        return file.ToArray();
    }

    /// <summary>Serves the programs' releases, with checksums that match unless told otherwise.</summary>
    sealed class GitHub : HttpMessageHandler
    {
        const string Ffmpeg = "ffmpeg-master-latest-win64-gpl-shared.zip", Deno = "deno-x86_64-pc-windows-msvc.zip";

        public readonly ConcurrentQueue<string> Asked = new();
        public byte[] FfmpegZip = Zip("ffmpeg-master/bin/", "ffmpeg.exe", "ffprobe.exe");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var name = Path.GetFileName(request.RequestUri!.AbsolutePath);
            Asked.Enqueue(name);
            HttpContent? content = name switch
            {
                Ffmpeg => new ByteArrayContent(FfmpegZip),
                "checksums.sha256" => new StringContent($"{FakeTools.HashOf(FfmpegZip)}  {Ffmpeg}\n"),
                Deno => new ByteArrayContent(DenoZip),
                Deno + ".sha256sum" => new StringContent($"Hash : {FakeTools.HashOf(DenoZip)}\n"),
                "yt-dlp.exe" => new ByteArrayContent(YtDlp),
                "SHA2-256SUMS" => new StringContent($"{FakeTools.HashOf(YtDlp)}  yt-dlp.exe\n"),
                _ => null,
            };
            return Task.FromResult(new HttpResponseMessage(content is null ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = content });
        }

        static readonly byte[] DenoZip = MakeDeno();
        static readonly byte[] YtDlp = File.ReadAllBytes(FakeTools.Exe);

        static byte[] MakeDeno()
        {
            using var file = new MemoryStream();
            // Only deno.exe is taken from its zip, so this one is a program that Windows has: it answers without anything beside it.
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
                zip.CreateEntryFromFile(Path.Combine(Environment.SystemDirectory, "tar.exe"), "deno.exe", CompressionLevel.Fastest);
            return file.ToArray();
        }
    }

    [Fact]
    public async Task Everything_that_is_missing_is_fetched_once()
    {
        var tools = await Prepare();
        Assert.Equal(new ToolPaths(At("yt-dlp.exe"), At("ffmpeg", "ffmpeg.exe"), At("ffmpeg", "ffprobe.exe"), "deno:" + At("deno", "deno.exe")), tools);
        Assert.All([tools.YtDlp, tools.Ffmpeg, tools.Ffprobe, At("deno", "deno.exe")], f => Assert.True(File.Exists(f), f));
        // No zips or half-unpacked folders are left, and what isn't needed wasn't unpacked.
        Assert.Equal(["deno", "ffmpeg", "last-update-check", "yt-dlp.exe"], Directory.GetFileSystemEntries(Tools).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal));
        Assert.False(File.Exists(At("ffmpeg", "readme.txt")));
        Assert.Contains("Unpacking ffmpeg…", _status);
        Assert.Contains(_status, s => s.EndsWith("100%", StringComparison.Ordinal));

        _gitHub.Asked.Clear();
        Assert.Equal(tools, await Prepare());
        Assert.Empty(_gitHub.Asked);
    }

    /// <summary>Puts a yt-dlp in place that was last updated some time ago.</summary>
    void HaveYtDlp(TimeSpan ago)
    {
        Directory.CreateDirectory(Tools);
        File.Copy(FakeTools.Exe, At("yt-dlp.exe"));
        foreach (var p in Parts) File.Copy(Path.Combine(AppContext.BaseDirectory, p), At(p));
        File.WriteAllText(At("last-update-check"), "");
        File.SetLastWriteTimeUtc(At("last-update-check"), DateTime.UtcNow - ago);
    }

    bool AskedForAnUpdate => File.Exists(At("updates"));
    TimeSpan SinceUpdate => DateTime.UtcNow - File.GetLastWriteTimeUtc(At("last-update-check"));

    [Fact]
    public async Task Yt_dlp_updates_itself_once_a_day()
    {
        HaveYtDlp(TimeSpan.FromHours(23));
        await Prepare();
        Assert.False(AskedForAnUpdate);

        File.SetLastWriteTimeUtc(At("last-update-check"), DateTime.UtcNow.AddHours(-25));
        Assert.Equal(At("yt-dlp.exe"), (await Prepare()).YtDlp);
        Assert.True(AskedForAnUpdate);
        Assert.InRange(SinceUpdate, TimeSpan.FromMinutes(-1), TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task An_update_that_fails_is_tried_again_the_next_time()
    {
        HaveYtDlp(TimeSpan.FromHours(25));
        File.WriteAllText(At("update-fails"), "");
        Assert.Equal(At("yt-dlp.exe"), (await Prepare()).YtDlp);
        Assert.True(AskedForAnUpdate);
        Assert.True(SinceUpdate > TimeSpan.FromHours(24));
    }

    [Fact]
    public async Task A_zip_that_is_damaged_says_so_and_leaves_nothing()
    {
        _gitHub.FfmpegZip = Encoding.ASCII.GetBytes("not a zip");
        Assert.Contains("ffmpeg download couldn't be unpacked", (await Assert.ThrowsAsync<ToolException>(Prepare)).Message);
        Assert.Empty(Directory.GetFiles(Tools));
    }

    [Fact]
    public async Task A_program_that_does_not_start_says_how_to_install_it()
    {
        // Without what belongs beside it, it doesn't start.
        using var file = new MemoryStream();
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create)) zip.CreateEntryFromFile(FakeTools.Exe, "x/bin/ffmpeg.exe");
        _gitHub.FfmpegZip = file.ToArray();
        Assert.Contains("winget install Gyan.FFmpeg", (await Assert.ThrowsAsync<ToolException>(Prepare)).Message);
    }

    [Fact]
    public async Task Without_a_connection_the_first_run_says_what_could_not_be_fetched()
    {
        using var http = new HttpClient(new NoConnection());
        var setup = new ToolSetup(http, Path.Combine(_dir, "data")) { StartDirectory = Path.Combine(_dir, "app") };
        Assert.Contains("Couldn't download ffmpeg", (await Assert.ThrowsAsync<ToolException>(() => setup.PrepareAsync())).Message);
    }

    sealed class NoConnection : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw new HttpRequestException("no such host");
    }
}
