namespace YtDownloader.Core;

/// <summary>
/// One open window's saved queue. Every window keeps its own file, so none overwrites another's,
/// and a window that opens takes over what closed ones left unfinished.
/// </summary>
public sealed class QueueSlot : IDisposable
{
    const int Slots = 20;
    readonly string _path;
    readonly string _name;
    readonly Mutex _claim;

    QueueSlot(string path, string name, Mutex claim) { _path = path; _name = name; _claim = claim; }

    static string Name(string claimName, int slot) => slot == 1 ? claimName : $"{claimName}.{slot}";

    /// <summary>Whether a window is open besides the one that holds this slot.</summary>
    public static bool AnotherIsOpen(QueueSlot? own, string claimName = "YtDownloader.Queue")
    {
        for (int i = 1; i <= Slots; i++)
        {
            var name = Name(claimName, i);
            if (name == own?._name || !Mutex.TryOpenExisting(name, out var claim)) continue;
            claim.Dispose();
            return true;
        }
        return false;
    }

    /// <summary>Takes a free place and collects the unfinished downloads of every window that isn't open any more.</summary>
    /// <returns>No slot when all of them are taken; the queue then isn't kept.</returns>
    public static (QueueSlot? Slot, IReadOnlyList<SavedDownload> Unfinished) Open(string? directory = null, string claimName = "YtDownloader.Queue")
    {
        directory ??= AppSettings.DataDirectory;
        QueueSlot? mine = null;
        var unfinished = new List<SavedDownload>();
        for (int i = 1; i <= Slots; i++)
        {
            var claim = new Mutex(initiallyOwned: true, Name(claimName, i), out bool free);
            if (!free) { claim.Dispose(); continue; }
            var path = Path.Combine(directory, i == 1 ? "queue.json" : $"queue-{i}.json");
            unfinished.AddRange(QueueStore.Load(path));
            if (mine is null) { mine = new QueueSlot(path, Name(claimName, i), claim); continue; }
            if (File.Exists(path))
            {
                // Saved under this window's name before the other copy goes, so a crash in between loses nothing.
                if (mine.Save(unfinished)) QueueStore.Save([], path);
            }
            claim.Dispose();
        }
        return (mine, unfinished);
    }

    public bool Save(IEnumerable<SavedDownload> items) => QueueStore.Save(items, _path);

    public void Dispose() => _claim.Dispose();
}
