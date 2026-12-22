namespace YtDownloader.Core;

/// <summary>
/// One open window's saved queue. Every window keeps its own file, so none overwrites another's,
/// and a window that opens takes over what closed ones left unfinished.
/// </summary>
public sealed class QueueSlot : IDisposable
{
    const int Slots = 20;
    readonly string _path;
    readonly Mutex _claim;

    QueueSlot(string path, Mutex claim) { _path = path; _claim = claim; }

    /// <summary>Takes a free place and collects the unfinished downloads of every window that isn't open any more.</summary>
    /// <returns>No slot when all of them are taken; the queue then isn't kept.</returns>
    public static (QueueSlot? Slot, IReadOnlyList<SavedDownload> Unfinished) Open(string? directory = null, string claimName = "YtDownloader.Queue")
    {
        directory ??= AppSettings.DataDirectory;
        QueueSlot? mine = null;
        var unfinished = new List<SavedDownload>();
        for (int i = 1; i <= Slots; i++)
        {
            var claim = new Mutex(initiallyOwned: true, i == 1 ? claimName : $"{claimName}.{i}", out bool free);
            if (!free) { claim.Dispose(); continue; }
            var path = Path.Combine(directory, i == 1 ? "queue.json" : $"queue-{i}.json");
            unfinished.AddRange(QueueStore.Load(path));
            if (mine is null) { mine = new QueueSlot(path, claim); continue; }
            if (File.Exists(path))
            {
                // Saved under this window's name before the other copy goes, so a crash in between loses nothing.
                mine.Save(unfinished);
                QueueStore.Save([], path);
            }
            claim.Dispose();
        }
        return (mine, unfinished);
    }

    public void Save(IEnumerable<SavedDownload> items) => QueueStore.Save(items, _path);

    public void Dispose() => _claim.Dispose();
}
