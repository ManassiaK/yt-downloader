using System.Diagnostics;

namespace YtDownloader.Core;

/// <summary>
/// Updates the app: fetches the new version's installation wizard and starts it. The wizard waits until the app has closed,
/// replaces it and opens it again. What it is told here is read in installer/setup.iss.
/// </summary>
public static class AppUpdate
{
    /// <summary>What the wizard opens the app with, so that it can say how updating went.</summary>
    public const string Worked = "--updated", Failed = "--update-failed";

    static string DefaultFolder => Path.Combine(Path.GetTempPath(), "YtDownloader-update");

    /// <summary>
    /// Whether the wizard could replace this copy of the app. It can't when that has another name,
    /// or is in a folder that takes an administrator to change.
    /// </summary>
    public static bool CanReplace(string? app)
    {
        if (!"YtDownloader.App.exe".Equals(Path.GetFileName(app), StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            File.Create(Path.Combine(Path.GetDirectoryName(app)!, Path.GetRandomFileName()), 1, FileOptions.DeleteOnClose).Dispose();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Downloads the wizard, unless it is still there from an earlier try.</summary>
    /// <returns>Where it is.</returns>
    public static async Task<string> FetchAsync(HttpClient http, NewVersion update, IProgress<int>? percent = null, string? folder = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        var (url, sha256) = update.Installer ?? throw new ArgumentException("This version has no installer.", nameof(update));
        var path = Path.Combine(folder ?? DefaultFolder, $"YtDownloader-Setup-{update.Version}.exe");
        if (!File.Exists(path) || !await CheckedDownload.MatchesAsync(path, sha256, ct).ConfigureAwait(false))
        {
            await CheckedDownload.FetchAsync(http, "the new version", url, _ => Task.FromResult(sha256), path,
                TimeSpan.FromSeconds(30), percent is null ? null : percent.Report, "press Update now", ct).ConfigureAwait(false);
        }
        return path;
    }

    /// <summary>How to start the wizard so that it asks nothing and puts the new version where this copy of the app is.</summary>
    public static ProcessStartInfo Start(string wizard, string app)
    {
        var folder = Path.GetDirectoryName(app)!;
        var start = new ProcessStartInfo(wizard, ["/SILENT", "/SUPPRESSMSGBOXES", "/NORESTART", $"/DIR={folder}", $"/REOPEN={app}"])
        {
            WorkingDirectory = Path.GetDirectoryName(wizard),
        };
        // A copy from the zip stays one: it gets no shortcuts and doesn't show up among the installed apps.
        if (!File.Exists(Path.Combine(folder, "unins000.exe"))) start.ArgumentList.Add("/PORTABLE=yes");
        return start;
    }

    /// <summary>Removes what an update left behind.</summary>
    public static void CleanUp(string? folder = null)
    {
        folder ??= DefaultFolder;
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        // The wizard that has just opened the app may not have ended yet. The next start gets it.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
