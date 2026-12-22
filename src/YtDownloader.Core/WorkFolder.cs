namespace YtDownloader.Core;

/// <summary>
/// Holds one download's unfinished files, inside the save folder. Nothing reaches the save folder
/// itself until it is complete, so a cancelled download leaves nothing behind.
/// </summary>
public sealed class WorkFolder : IAsyncDisposable
{
    const string Prefix = ".partial-", LockName = "in-use", KeptName = "kept";
    static readonly TimeSpan KeptFor = TimeSpan.FromDays(30);
    /// <summary>How long folders of versions up to 0.4.0, which weren't marked, are left alone.</summary>
    static readonly TimeSpan UnmarkedFor = TimeSpan.FromDays(1);
    /// <summary>Programs that were just ended can take a moment to let go of their files.</summary>
    const int Attempts = 20;
    static readonly TimeSpan Retry = TimeSpan.FromMilliseconds(250);

    readonly FileStream _lock;

    WorkFolder(string path, FileStream inUse) { FullName = path; _lock = inUse; }

    public string FullName { get; }

    /// <summary>Leaves the files where they are instead of deleting them.</summary>
    public bool Keep { get; set; }

    /// <summary>The streams as they come from YouTube, not cut or joined. Only these are worth keeping when a download is stopped.</summary>
    public string Streams => Directory.CreateDirectory(PathOf("streams")).FullName;

    public bool HasStreams => Directory.Exists(PathOf("streams")) && Directory.EnumerateFiles(PathOf("streams")).Any();

    /// <param name="kept">The name SetAsideAsync gave, to continue where that download stopped.</param>
    /// <param name="contents">Says exactly which streams belong in the folder. Kept files of anything else aren't used.</param>
    public static async Task<WorkFolder> CreateAsync(string outputDirectory, string? kept = null, string contents = "")
    {
        Directory.CreateDirectory(outputDirectory);
        if (kept is not null && Reopen(outputDirectory, kept, contents) is { } again) return again;
        await Task.Run(() => DeleteLeftovers(outputDirectory)).ConfigureAwait(false);
        var path = Path.Combine(outputDirectory, Prefix + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        // Held open for as long as the folder is used. Windows lets go of it even if the app crashes.
        return new WorkFolder(path, new FileStream(Path.Combine(path, LockName), FileMode.CreateNew, FileAccess.Write, FileShare.None));
    }

    public string PathOf(string name) => Path.Combine(FullName, name);

    static WorkFolder? Reopen(string outputDirectory, string kept, string contents)
    {
        if (!IsOwnName(kept)) return null;
        var path = Path.Combine(outputDirectory, kept);
        try
        {
            if (File.ReadAllText(Path.Combine(path, KeptName)) == contents)
            {
                var folder = new WorkFolder(path, new FileStream(Path.Combine(path, LockName), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None));
                // From here on it is an ordinary work folder, which a crash turns into a leftover.
                File.Delete(folder.PathOf(KeptName));
                return folder;
            }
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // Gone or in use: start over.
        return null;
    }

    /// <summary>The name comes from a file, so it must not be able to point anywhere else.</summary>
    static bool IsOwnName(string name) => name.StartsWith(Prefix, StringComparison.Ordinal) && name == Path.GetFileName(name);

    /// <summary>
    /// Keeps the streams fetched so far, so that the download can continue later, and drops the rest.
    /// Returns the folder's name, or null when there is nothing worth keeping.
    /// </summary>
    public async Task<string?> SetAsideAsync(string contents)
    {
        if (!HasStreams) return null;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                Clear();
                // A download in fragments can't be continued safely: its last fragment may be there twice.
                foreach (var f in Directory.GetFiles(Streams, "*.ytdl"))
                {
                    File.Delete(Path.ChangeExtension(f, ".part"));
                    File.Delete(f);
                }
                foreach (var f in Directory.GetFiles(Streams))
                {
                    var name = Path.GetFileName(f);
                    if (name.Contains("-Frag", StringComparison.Ordinal) || name.Contains(".temp.", StringComparison.Ordinal) || new FileInfo(f).Length == 0) File.Delete(f);
                    else new FileStream(f, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose(); // Still in use: not safe to keep yet.
                }
                if (!HasStreams) return null;
                File.WriteAllText(PathOf(KeptName), contents);
                Keep = true;
                return Path.GetFileName(FullName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == Attempts) return null;
                await Task.Delay(Retry).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Deletes what SetAsideAsync kept, when the download isn't wanted any more.</summary>
    public static void Discard(string outputDirectory, string kept)
    {
        if (!IsOwnName(kept)) return;
        try { Directory.Delete(Path.Combine(outputDirectory, kept), recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // Already gone, or a drive that isn't there.
    }

    /// <summary>Deletes what was downloaded so far, to start over. The streams are left alone.</summary>
    public void Clear()
    {
        foreach (var f in Directory.GetFiles(FullName))
        {
            if (Path.GetFileName(f) != LockName) File.Delete(f);
        }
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
                // A stopped download that can still be continued, unless it has been forgotten.
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(Path.Combine(folder, KeptName)) < KeptFor) continue;
                var inUse = Path.Combine(folder, LockName);
                if (File.Exists(inUse)) new FileStream(inUse, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
                else if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(folder) < UnmarkedFor) continue;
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
        await _lock.DisposeAsync().ConfigureAwait(false);
        if (Keep) return;
        for (int attempt = 1; attempt <= Attempts; attempt++)
        {
            try
            {
                if (Directory.Exists(FullName)) Directory.Delete(FullName, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(Retry).ConfigureAwait(false);
            }
        }
    }
}
