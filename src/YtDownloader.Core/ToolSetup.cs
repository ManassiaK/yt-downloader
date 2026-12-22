using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace YtDownloader.Core;

/// <summary>
/// Gets the helper programs ready: fetches yt-dlp on first run and keeps it updated,
/// and fetches ffmpeg and a JavaScript runtime when this PC doesn't have them.
/// </summary>
public sealed partial class ToolSetup(HttpClient http, string? dataDirectory = null)
{
    const string ReleaseBase = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
    const string FfmpegBase = "https://github.com/yt-dlp/FFmpeg-Builds/releases/latest/download/";
    const string FfmpegZip = "ffmpeg-master-latest-win64-gpl-shared.zip";
    const string DenoBase = "https://github.com/denoland/deno/releases/latest/download/";
    const string DenoZip = "deno-x86_64-pc-windows-msvc.zip";
    static readonly TimeSpan UpdateInterval = TimeSpan.FromHours(24);
    /// <summary>An update that takes longer than this is left for the next run.</summary>
    static readonly TimeSpan UpdateTime = TimeSpan.FromMinutes(2);

    /// <summary>A download that brings nothing for this long has broken off.</summary>
    internal TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Where to begin looking for a development copy of yt-dlp, when not at the app itself.</summary>
    internal string? StartDirectory { get; init; }

    readonly string _toolsDir = Path.Combine(dataDirectory ?? AppSettings.DataDirectory, "tools");

    /// <summary>Returns ready-to-use tool paths. Throws ToolException with a fix when something is missing.</summary>
    public async Task<ToolPaths> PrepareAsync(IProgress<string>? status = null, CancellationToken ct = default)
    {
        status?.Report("Checking the helper programs…");
        // Looking takes a moment per program, so all of it is done at once. Fetching is done one at a time, so that its progress reads clearly.
        var ffmpegFound = FindFfmpegAsync(ct);
        var runtimeFound = FindRuntimeAsync(ct);
        await Task.WhenAll(ffmpegFound, runtimeFound).ConfigureAwait(false);
        var (ffmpeg, ffprobe) = await ffmpegFound.ConfigureAwait(false) ?? await InstallFfmpegAsync(status, ct).ConfigureAwait(false);
        var runtime = await runtimeFound.ConfigureAwait(false) ?? await InstallDenoAsync(status, ct).ConfigureAwait(false);

        // A yt-dlp in a "tools" folder beside or above the app wins: that is the development copy.
        var dev = ToolPaths.Locate(StartDirectory).YtDlp;
        if (File.Exists(dev)) return new ToolPaths(dev, ffmpeg, ffprobe, runtime);

        var ytDlp = Path.Combine(_toolsDir, "yt-dlp.exe");
        if (!File.Exists(ytDlp))
        {
            await DownloadCheckedAsync("yt-dlp", ReleaseBase + "yt-dlp.exe", ReleaseBase + "SHA2-256SUMS",
                sums => FindChecksum(sums, "yt-dlp.exe"), ytDlp, status, ct).ConfigureAwait(false);
            MarkUpdated();
        }
        else if (UpdateDue())
        {
            status?.Report("Checking for a yt-dlp update…");
            await UpdateYtDlpAsync(ytDlp, ct).ConfigureAwait(false);
        }
        return new ToolPaths(ytDlp, ffmpeg, ffprobe, runtime);
    }

    /// <summary>Has yt-dlp update itself. A failed or slow update isn't fatal: the copy there is may still work.</summary>
    async Task UpdateYtDlpAsync(string ytDlp, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(UpdateTime);
        try
        {
            var update = await ProcessRunner.RunAsync(ytDlp, ["-U"], ct: limit.Token).ConfigureAwait(false);
            // After a failure, such as having no connection, the next run tries again instead of waiting a day.
            if (update.ExitCode == 0) MarkUpdated();
        }
        catch (ToolException) { }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }

    /// <summary>The installed ffmpeg when there is one, else the app's own copy. Null when neither works.</summary>
    async Task<(string Ffmpeg, string Ffprobe)?> FindFfmpegAsync(CancellationToken ct)
    {
        if (await BothWorkAsync("ffmpeg", "ffprobe", ct).ConfigureAwait(false)) return ("ffmpeg", "ffprobe");
        var (ffmpeg, ffprobe) = OwnFfmpeg;
        return await BothWorkAsync(ffmpeg, ffprobe, ct).ConfigureAwait(false) ? (ffmpeg, ffprobe) : null;
    }

    (string Ffmpeg, string Ffprobe) OwnFfmpeg => (Path.Combine(_toolsDir, "ffmpeg", "ffmpeg.exe"), Path.Combine(_toolsDir, "ffmpeg", "ffprobe.exe"));

    async Task<(string Ffmpeg, string Ffprobe)> InstallFfmpegAsync(IProgress<string>? status, CancellationToken ct)
    {
        var (ffmpeg, ffprobe) = OwnFfmpeg;
        await InstallZipAsync("ffmpeg", FfmpegBase + FfmpegZip, FfmpegBase + "checksums.sha256",
            sums => FindChecksum(sums, FfmpegZip), name => name.Contains("/bin/", StringComparison.Ordinal), Path.GetDirectoryName(ffmpeg)!, status, ct).ConfigureAwait(false);
        if (!await BothWorkAsync(ffmpeg, ffprobe, ct).ConfigureAwait(false))
            throw new ToolException("ffmpeg was downloaded but won't start. Install it by running \"winget install Gyan.FFmpeg\" in a terminal, then restart this app.");
        return (ffmpeg, ffprobe);
    }

    static async Task<bool> BothWorkAsync(string first, string second, CancellationToken ct)
    {
        var versions = await Task.WhenAll(VersionOf(first, "-version", ct), VersionOf(second, "-version", ct)).ConfigureAwait(false);
        return versions.All(v => v is not null);
    }

    /// <summary>Installed Node.js or Deno when recent enough, else the app's own copy of Deno. Null when none works.</summary>
    async Task<string?> FindRuntimeAsync(CancellationToken ct)
    {
        var node = VersionOf("node", "--version", ct);
        var deno = VersionOf("deno", "--version", ct);
        var own = VersionOf(OwnDeno, "--version", ct);
        await Task.WhenAll(node, deno, own).ConfigureAwait(false);
        if (ParseMajor(await node.ConfigureAwait(false)) >= 22) return "node";
        if (ParseMajor(await deno.ConfigureAwait(false)) >= 2) return "deno";
        return await own.ConfigureAwait(false) is null ? null : "deno:" + OwnDeno;
    }

    string OwnDeno => Path.Combine(_toolsDir, "deno", "deno.exe");

    async Task<string> InstallDenoAsync(IProgress<string>? status, CancellationToken ct)
    {
        await InstallZipAsync("Deno", DenoBase + DenoZip, DenoBase + DenoZip + ".sha256sum",
            FindAnyChecksum, name => name == "deno.exe", Path.GetDirectoryName(OwnDeno)!, status, ct).ConfigureAwait(false);
        if (await VersionOf(OwnDeno, "--version", ct).ConfigureAwait(false) is null)
            throw new ToolException("Deno was downloaded but won't start. Install Node.js by running \"winget install OpenJS.NodeJS.LTS\" in a terminal, then restart this app.");
        return "deno:" + OwnDeno;
    }

    /// <summary>Downloads a zip, checks it, and puts the wanted files flat into a folder.</summary>
    async Task InstallZipAsync(string name, string url, string sumsUrl, Func<string, string?> findSum, Func<string, bool> wanted,
        string directory, IProgress<string>? status, CancellationToken ct)
    {
        var zip = directory + ".zip";
        var staging = directory + ".new";
        try
        {
            await DownloadCheckedAsync(name, url, sumsUrl, findSum, zip, status, ct).ConfigureAwait(false);
            status?.Report($"Unpacking {name}…");
            await Task.Run(() =>
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
                Directory.CreateDirectory(staging);
                using (var archive = ZipFile.OpenRead(zip))
                {
                    // entry.Name has no folders in it, so nothing can land outside the staging folder.
                    foreach (var entry in archive.Entries.Where(e => e.Name.Length > 0 && wanted(e.FullName)))
                        entry.ExtractToFile(Path.Combine(staging, entry.Name), overwrite: true);
                }
                if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
                Directory.Move(staging, directory);
            }, ct).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            throw new ToolException($"The {name} download couldn't be unpacked. Restart this app to try again.");
        }
        finally
        {
            TryDelete(zip);
        }
    }

    /// <summary>Downloads a file and keeps it only if it matches its published checksum.</summary>
    internal async Task DownloadCheckedAsync(string name, string url, string sumsUrl, Func<string, string?> findSum,
        string destination, IProgress<string>? status, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temp = destination + ".download";
        try
        {
            var expected = findSum(await http.GetStringAsync(sumsUrl, ct).ConfigureAwait(false))
                ?? throw new ToolException($"Couldn't verify the {name} download: its checksum list has no entry for it.");

            using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                long? total = response.Content.Headers.ContentLength;
                var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using (source.ConfigureAwait(false))
                {
                    var file = File.Create(temp);
                    await using (file.ConfigureAwait(false))
                    {
                        var buffer = new byte[1 << 17];
                        long done = 0;
                        int read, shown = -1;
                        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        quiet.CancelAfter(Patience);
                        while ((read = await source.ReadAsync(buffer, quiet.Token).ConfigureAwait(false)) > 0)
                        {
                            quiet.CancelAfter(Timeout.InfiniteTimeSpan); // Only waiting for the network counts, not for the disk.
                            await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                            done += read;
                            int percent = total > 0 ? (int)(done * 100 / total.Value) : 0;
                            if (percent != shown) status?.Report($"Downloading {name} (first run only)… {percent}%");
                            shown = percent;
                            quiet.CancelAfter(Patience);
                        }
                    }
                }
            }

            string actual;
            var check = File.OpenRead(temp);
            await using (check.ConfigureAwait(false))
                actual = Convert.ToHexString(await SHA256.HashDataAsync(check, ct).ConfigureAwait(false));
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new ToolException($"The {name} download didn't match its checksum, so it was discarded. Restart this app to try again.");

            File.Move(temp, destination, overwrite: true);
        }
        // A request that gets no answer in time is cancelled by the client itself, which is a failure and not a cancel.
        catch (Exception ex) when (ex is HttpRequestException or HttpIOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new ToolException($"Couldn't download {name}. Check your internet connection and restart this app.");
        }
        finally
        {
            TryDelete(temp);
        }
    }

    string StampPath => Path.Combine(_toolsDir, "last-update-check");

    bool UpdateDue() => !File.Exists(StampPath) || DateTime.UtcNow - File.GetLastWriteTimeUtc(StampPath) > UpdateInterval;

    void MarkUpdated()
    {
        try { File.WriteAllText(StampPath, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static async Task<string?> VersionOf(string tool, string arg, CancellationToken ct)
    {
        try
        {
            var result = await ProcessRunner.RunAsync(tool, [arg], ct: ct).ConfigureAwait(false);
            return result.ExitCode == 0 ? result.StdOut : null;
        }
        catch (ToolException)
        {
            return null;
        }
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Finds a file's SHA-256 in a "hash  filename" list, as yt-dlp publishes with each release.</summary>
    public static string? FindChecksum(string sums, string fileName)
    {
        ArgumentNullException.ThrowIfNull(sums);
        foreach (var line in sums.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1].TrimStart('*') == fileName && parts[0].Length == 64) return parts[0];
        }
        return null;
    }

    /// <summary>Finds the SHA-256 in a file that describes a single download, whatever its layout (Deno's is PowerShell output).</summary>
    public static string? FindAnyChecksum(string text)
    {
        var m = Sha256().Match(text);
        return m.Success ? m.Value : null;
    }

    /// <summary>Reads the major version from text like "v24.19.0"; 0 when there is none.</summary>
    public static int ParseMajor(string? versionText)
    {
        var m = VersionNumber().Match(versionText ?? "");
        return m.Success && int.TryParse(m.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var major) ? major : 0;
    }

    [GeneratedRegex(@"\b[0-9A-Fa-f]{64}\b")]
    private static partial Regex Sha256();

    [GeneratedRegex(@"v?(\d+)\.\d+")]
    private static partial Regex VersionNumber();
}
