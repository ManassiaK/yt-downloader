namespace YtDownloader.Core;

/// <summary>
/// Holds one download's unfinished files, inside the save folder. Nothing reaches the save folder
/// itself until it is complete, so a cancelled download leaves nothing behind.
/// </summary>
public sealed class WorkFolder : IAsyncDisposable
{
    const string Prefix = ".partial-", LockName = "in-use";
    readonly FileStream _lock;

    WorkFolder(string path, FileStream inUse) { FullName = path; _lock = inUse; }

    public string FullName { get; }

    /// <summary>Leaves the files where they are instead of deleting them.</summary>
    public bool Keep { get; set; }

    public static async Task<WorkFolder> CreateAsync(string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        await Task.Run(() => DeleteLeftovers(outputDirectory));
        var path = Path.Combine(outputDirectory, Prefix + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        // Held open for as long as the folder is used. Windows lets go of it even if the app crashes.
        return new WorkFolder(path, new FileStream(Path.Combine(path, LockName), FileMode.CreateNew, FileAccess.Write, FileShare.None));
    }

    public string PathOf(string name) => Path.Combine(FullName, name);

    /// <summary>Deletes what was downloaded so far, to start over.</summary>
    public void Clear()
    {
        foreach (var f in Directory.GetFiles(FullName).Where(f => Path.GetFileName(f) != LockName)) File.Delete(f);
    }

    /// <summary>Removes folders that a crashed run left behind, and leaves alone any that are still in use.</summary>
    public static void DeleteLeftovers(string outputDirectory)
    {
        foreach (var folder in Directory.GetDirectories(outputDirectory, Prefix + "*"))
        {
            try
            {
                // An unfinished recording may be all that is left of a stream, so it is never deleted.
                if (Directory.EnumerateFiles(folder, "rec.*").Any()) continue;
                var inUse = Path.Combine(folder, LockName);
                if (File.Exists(inUse)) new FileStream(inUse, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
                // Versions up to 0.4.0 didn't mark their folders, so there only age tells.
                else if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(folder) < TimeSpan.FromDays(1)) continue;
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use by another window, or held for a moment by something else. The next download tries again.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _lock.Dispose();
        if (Keep) return;
        // Programs that were just ended can take a moment to let go of their files.
        for (int attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                if (Directory.Exists(FullName)) Directory.Delete(FullName, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(250);
            }
        }
    }
}
