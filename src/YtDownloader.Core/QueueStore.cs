using System.Text.Json;

namespace YtDownloader.Core;

/// <summary>Everything needed to start a queued download again, even after the app was closed.</summary>
/// <param name="Partial">The folder inside the save folder that holds what was fetched before the download was stopped.</param>
/// <param name="Paused">True when the queue was paused, so it waits to be resumed instead of starting by itself.</param>
/// <param name="Failed">Why the download failed, when it did. It is kept to be retried, but doesn't start by itself.</param>
public sealed record SavedDownload(
    string Title, string Detail, string Folder, string Url, QualityPreference Quality,
    TimeRange? Range = null, CutMode Cut = CutMode.Lossless, string? Subtitles = null, AiredRange? Aired = null,
    string? Partial = null, bool Paused = false, string? Failed = null);

/// <summary>Keeps unfinished and failed downloads in a file between runs of the app.</summary>
public static class QueueStore
{
    public static string DefaultPath => Path.Combine(AppSettings.DataDirectory, "queue.json");

    public static IReadOnlyList<SavedDownload> Load(string? path = null)
    {
        try
        {
            path ??= DefaultPath;
            if (!File.Exists(path)) return [];
            var items = JsonSerializer.Deserialize<List<SavedDownload?>>(File.ReadAllText(path)) ?? [];
            return [.. items.OfType<SavedDownload>().Where(i =>
                !string.IsNullOrEmpty(i.Url) && !string.IsNullOrEmpty(i.Folder) && i.Quality is not null)];
        }
        catch (Exception ex) when (ex is IOException or JsonException or NotSupportedException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <returns>False when it couldn't be written. That is no reason to stop a download.</returns>
    public static bool Save(IEnumerable<SavedDownload> items, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        try
        {
            path ??= DefaultPath;
            var list = items.ToList();
            if (list.Count == 0)
            {
                if (File.Exists(path)) File.Delete(path);
                return true;
            }
            SafeFile.Write(path, JsonSerializer.Serialize(list));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
