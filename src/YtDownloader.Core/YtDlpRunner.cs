namespace YtDownloader.Core;

/// <summary>Runs yt-dlp, lending it a copy of the user's cookies file when there is one.</summary>
public static class YtDlpRunner
{
    public static Task<ProcessResult> RunAsync(ToolPaths tools, IEnumerable<string> args, Action<string>? onStdOutLine = null, CancellationToken ct = default) =>
        RunAsync(tools, args, null, onStdOutLine, ct);

    /// <param name="copies">The folder for the copy of the cookies file. Null for the app's own.</param>
    internal static async Task<ProcessResult> RunAsync(ToolPaths tools, IEnumerable<string> args, string? copies, Action<string>? onStdOutLine, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tools);
        var given = args.ToList();
        int at = given.IndexOf("--cookies");
        if (!SignIn.IsFile(tools.SignInChoice) || at < 0 || at + 1 >= given.Count)
            return await ProcessRunner.RunAsync(tools.YtDlp, given, onStdOutLine, ct: ct).ConfigureAwait(false);
        using var copy = CookiesCopy.Create(tools.SignInChoice!, copies);
        given[at + 1] = copy.FullName;
        return await ProcessRunner.RunAsync(tools.YtDlp, given, onStdOutLine, ct: ct).ConfigureAwait(false);
    }
}

/// <summary>
/// A short-lived copy of a cookies file. yt-dlp rewrites the file it is given, and creates an empty
/// one when it is missing, so it never gets the user's own file.
/// </summary>
public sealed class CookiesCopy : IDisposable
{
    static readonly TimeSpan Forgotten = TimeSpan.FromDays(1);

    CookiesCopy(string path) => FullName = path;

    public string FullName { get; }

    public static CookiesCopy Create(string source, string? directory = null)
    {
        directory ??= Path.Combine(AppSettings.DataDirectory, "sign-in");
        if (!File.Exists(source)) throw new ToolException("Your cookies file is missing. Pick it again under Sign in.");
        Directory.CreateDirectory(directory);
        // Copies that a crash left behind. They hold a sign-in, so they shouldn't stay around.
        foreach (var old in Directory.GetFiles(directory, "cookies-*.txt"))
        {
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(old) > Forgotten) TryDelete(old);
        }
        var path = Path.Combine(directory, $"cookies-{Guid.NewGuid():N}.txt");
        // Copied by content, so that a read-only mark on the user's file doesn't come along.
        File.WriteAllBytes(path, File.ReadAllBytes(source));
        return new CookiesCopy(path);
    }

    public void Dispose() => TryDelete(FullName);

    static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
