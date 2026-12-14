using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace YtDownloader.Core;

/// <summary>
/// Gets the helper programs ready: fetches yt-dlp on first run, keeps it updated,
/// and checks that ffmpeg and a JavaScript runtime are installed.
/// </summary>
public sealed class ToolSetup(HttpClient http, string? dataDirectory = null)
{
    const string ReleaseBase = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
    static readonly TimeSpan UpdateInterval = TimeSpan.FromHours(24);

    readonly string _toolsDir = Path.Combine(
        dataDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YtDownloader"),
        "tools");

    /// <summary>Returns ready-to-use tool paths. Throws ToolException with a fix when something is missing.</summary>
    public async Task<ToolPaths> PrepareAsync(IProgress<string>? status = null, CancellationToken ct = default)
    {
        status?.Report("Checking ffmpeg…");
        foreach (var tool in new[] { "ffmpeg", "ffprobe" })
        {
            if (await VersionOf(tool, "-version", ct) is null)
                throw new ToolException("ffmpeg isn't installed. Install it by running \"winget install Gyan.FFmpeg\" in a terminal, then restart this app.");
        }

        string runtime;
        if (ParseMajor(await VersionOf("node", "--version", ct)) >= 22) runtime = "node";
        else if (await VersionOf("deno", "--version", ct) is not null) runtime = "deno";
        else throw new ToolException("YouTube needs Node.js 22 or later. Install it by running \"winget install OpenJS.NodeJS.LTS\" in a terminal, then restart this app.");

        // A yt-dlp in a "tools" folder beside or above the app wins: that is the development copy.
        var dev = ToolPaths.Locate().YtDlp;
        if (File.Exists(dev)) return new ToolPaths(dev, "ffmpeg", "ffprobe", runtime);

        var ytDlp = Path.Combine(_toolsDir, "yt-dlp.exe");
        if (!File.Exists(ytDlp))
        {
            status?.Report("Downloading yt-dlp (first run only)…");
            await DownloadYtDlpAsync(ytDlp, ct);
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
        return new ToolPaths(ytDlp, "ffmpeg", "ffprobe", runtime);
    }

    async Task DownloadYtDlpAsync(string destination, CancellationToken ct)
    {
        Directory.CreateDirectory(_toolsDir);
        var temp = destination + ".download";
        try
        {
            var sums = await http.GetStringAsync(ReleaseBase + "SHA2-256SUMS", ct);
            var expected = FindChecksum(sums, "yt-dlp.exe")
                ?? throw new ToolException("Couldn't verify the yt-dlp download: its checksum list has no entry for it.");

            using (var response = await http.GetAsync(ReleaseBase + "yt-dlp.exe", HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                await using var file = File.Create(temp);
                await response.Content.CopyToAsync(file, ct);
            }

            string actual;
            await using (var file = File.OpenRead(temp))
                actual = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new ToolException("The yt-dlp download didn't match its checksum, so it was discarded. Try again.");

            File.Move(temp, destination, overwrite: true);
        }
        catch (HttpRequestException)
        {
            throw new ToolException("Couldn't download yt-dlp. Check your internet connection and restart this app.");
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

    /// <summary>Reads the major version from text like "v24.19.0"; 0 when there is none.</summary>
    public static int ParseMajor(string? versionText)
    {
        var m = Regex.Match(versionText ?? "", @"v?(\d+)\.\d+");
        return m.Success ? int.Parse(m.Groups[1].Value) : 0;
    }
}
