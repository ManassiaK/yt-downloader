using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace YtDownloader.Core;

/// <summary>
/// Gets the helper programs ready: fetches yt-dlp on first run and keeps it updated,
/// and fetches ffmpeg and a JavaScript runtime when this PC doesn't have them.
/// </summary>
public sealed class ToolSetup(HttpClient http, string? dataDirectory = null)
{
    const string ReleaseBase = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
    const string FfmpegBase = "https://github.com/yt-dlp/FFmpeg-Builds/releases/latest/download/";
    const string FfmpegZip = "ffmpeg-master-latest-win64-gpl-shared.zip";
    const string DenoBase = "https://github.com/denoland/deno/releases/latest/download/";
    const string DenoZip = "deno-x86_64-pc-windows-msvc.zip";
    static readonly TimeSpan UpdateInterval = TimeSpan.FromHours(24);

    readonly string _toolsDir = Path.Combine(
        dataDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YtDownloader"),
        "tools");

    /// <summary>Returns ready-to-use tool paths. Throws ToolException with a fix when something is missing.</summary>
    public async Task<ToolPaths> PrepareAsync(IProgress<string>? status = null, CancellationToken ct = default)
    {
        var (ffmpeg, ffprobe) = await FindFfmpegAsync(status, ct);
        var runtime = await FindRuntimeAsync(status, ct);

        // A yt-dlp in a "tools" folder beside or above the app wins: that is the development copy.
        var dev = ToolPaths.Locate().YtDlp;
        if (File.Exists(dev)) return new ToolPaths(dev, ffmpeg, ffprobe, runtime);

        var ytDlp = Path.Combine(_toolsDir, "yt-dlp.exe");
        if (!File.Exists(ytDlp))
        {
            await DownloadYtDlpAsync(ytDlp, status, ct);
            MarkUpdated();
        }
        else if (UpdateDue())
        {
            status?.Report("Checking for a yt-dlp update…");
            // A failed update check isn't fatal: the copy we have may still work.
            try
            {
                await ProcessRunner.RunAsync(ytDlp, ["-U"], ct: ct);
                MarkUpdated();
            }
            catch (ToolException) { }
        }
        return new ToolPaths(ytDlp, ffmpeg, ffprobe, runtime);
    }

    /// <summary>Uses the installed ffmpeg when there is one, else the app's own copy, fetching it if needed.</summary>
    async Task<(string Ffmpeg, string Ffprobe)> FindFfmpegAsync(IProgress<string>? status, CancellationToken ct)
    {
        status?.Report("Checking ffmpeg…");
        if (await VersionOf("ffmpeg", "-version", ct) is not null && await VersionOf("ffprobe", "-version", ct) is not null)
            return ("ffmpeg", "ffprobe");

        var dir = Path.Combine(_toolsDir, "ffmpeg");
        var ffmpeg = Path.Combine(dir, "ffmpeg.exe");
        var ffprobe = Path.Combine(dir, "ffprobe.exe");
        if (await VersionOf(ffmpeg, "-version", ct) is null || await VersionOf(ffprobe, "-version", ct) is null)
        {
            await InstallZipAsync("ffmpeg", FfmpegBase + FfmpegZip, FfmpegBase + "checksums.sha256",
                sums => FindChecksum(sums, FfmpegZip), name => name.Contains("/bin/"), dir, status, ct);
            if (await VersionOf(ffmpeg, "-version", ct) is null || await VersionOf(ffprobe, "-version", ct) is null)
                throw new ToolException("ffmpeg was downloaded but won't start. Install it by running \"winget install Gyan.FFmpeg\" in a terminal, then restart this app.");
        }
        return (ffmpeg, ffprobe);
    }

    /// <summary>Uses installed Node.js or Deno when recent enough, else the app's own copy of Deno.</summary>
    async Task<string> FindRuntimeAsync(IProgress<string>? status, CancellationToken ct)
    {
        if (ParseMajor(await VersionOf("node", "--version", ct)) >= 22) return "node";
        if (ParseMajor(await VersionOf("deno", "--version", ct)) >= 2) return "deno";

        var dir = Path.Combine(_toolsDir, "deno");
        var deno = Path.Combine(dir, "deno.exe");
        if (await VersionOf(deno, "--version", ct) is null)
        {
            await InstallZipAsync("Deno", DenoBase + DenoZip, DenoBase + DenoZip + ".sha256sum",
                FindAnyChecksum, name => name == "deno.exe", dir, status, ct);
            if (await VersionOf(deno, "--version", ct) is null)
                throw new ToolException("Deno was downloaded but won't start. Install Node.js by running \"winget install OpenJS.NodeJS.LTS\" in a terminal, then restart this app.");
        }
        return "deno:" + deno;
    }

    /// <summary>Downloads a zip, checks it, and puts the wanted files flat into a folder.</summary>
    async Task InstallZipAsync(string name, string url, string sumsUrl, Func<string, string?> findSum, Func<string, bool> wanted,
        string directory, IProgress<string>? status, CancellationToken ct)
    {
        var zip = directory + ".zip";
        var staging = directory + ".new";
        try
        {
            await DownloadCheckedAsync(name, url, sumsUrl, findSum, zip, status, ct);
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
            }, ct);
        }
        catch (InvalidDataException)
        {
            throw new ToolException($"The {name} download couldn't be unpacked. Restart this app to try again.");
        }
        finally
        {
            try { File.Delete(zip); } catch (IOException) { }
        }
    }

    Task DownloadYtDlpAsync(string destination, IProgress<string>? status, CancellationToken ct) =>
        DownloadCheckedAsync("yt-dlp", ReleaseBase + "yt-dlp.exe", ReleaseBase + "SHA2-256SUMS",
            sums => FindChecksum(sums, "yt-dlp.exe"), destination, status, ct);

    /// <summary>Downloads a file and keeps it only if it matches its published checksum.</summary>
    async Task DownloadCheckedAsync(string name, string url, string sumsUrl, Func<string, string?> findSum,
        string destination, IProgress<string>? status, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temp = destination + ".download";
        try
        {
            var expected = findSum(await http.GetStringAsync(sumsUrl, ct))
                ?? throw new ToolException($"Couldn't verify the {name} download: its checksum list has no entry for it.");

            using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                long? total = response.Content.Headers.ContentLength;
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var file = File.Create(temp);
                var buffer = new byte[1 << 17];
                long done = 0;
                int read, shown = -1;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    int percent = total > 0 ? (int)(done * 100 / total.Value) : 0;
                    if (percent == shown) continue;
                    shown = percent;
                    status?.Report($"Downloading {name} (first run only)… {percent}%");
                }
            }

            string actual;
            await using (var file = File.OpenRead(temp))
                actual = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new ToolException($"The {name} download didn't match its checksum, so it was discarded. Restart this app to try again.");

            File.Move(temp, destination, overwrite: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or HttpIOException)
        {
            throw new ToolException($"Couldn't download {name}. Check your internet connection and restart this app.");
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { }
        }
    }

    string StampPath => Path.Combine(_toolsDir, "last-update-check");

    bool UpdateDue() => !File.Exists(StampPath) || DateTime.UtcNow - File.GetLastWriteTimeUtc(StampPath) > UpdateInterval;

    void MarkUpdated()
    {
        try { File.WriteAllText(StampPath, DateTime.UtcNow.ToString("O")); } catch (IOException) { }
    }

    static async Task<string?> VersionOf(string tool, string arg, CancellationToken ct)
    {
        try
        {
            var result = await ProcessRunner.RunAsync(tool, [arg], ct: ct);
            return result.ExitCode == 0 ? result.StdOut : null;
        }
        catch (ToolException)
        {
            return null;
        }
    }

    /// <summary>Finds a file's SHA-256 in a "hash  filename" list, as yt-dlp publishes with each release.</summary>
    public static string? FindChecksum(string sums, string fileName)
    {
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
        var m = Regex.Match(text, @"\b[0-9A-Fa-f]{64}\b");
        return m.Success ? m.Value : null;
    }

    /// <summary>Reads the major version from text like "v24.19.0"; 0 when there is none.</summary>
    public static int ParseMajor(string? versionText)
    {
        var m = Regex.Match(versionText ?? "", @"v?(\d+)\.\d+");
        return m.Success ? int.Parse(m.Groups[1].Value) : 0;
    }
}
