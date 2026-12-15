namespace YtDownloader.Core;

/// <summary>Runs yt-dlp, lending it a copy of the user's cookies file when there is one.</summary>
public static class YtDlpRunner
{
    public static async Task<ProcessResult> RunAsync(ToolPaths tools, IEnumerable<string> args, Action<string>? onStdOutLine = null, CancellationToken ct = default)
    {
        if (!SignIn.IsFile(tools.SignInChoice)) return await ProcessRunner.RunAsync(tools.YtDlp, args, onStdOutLine, ct: ct);
        using var copy = CookiesCopy.Create(tools.SignInChoice!);
        var lent = args.ToList();
        lent[lent.IndexOf("--cookies") + 1] = copy.FullName;
        return await ProcessRunner.RunAsync(tools.YtDlp, lent, onStdOutLine, ct: ct);
    }
}

/// <summary>
/// A short-lived copy of a cookies file. yt-dlp rewrites the file it is given, and creates an empty
/// one when it is missing, so it never gets the user's own file.
/// </summary>
public sealed class CookiesCopy : IDisposable
{
    CookiesCopy(string path) => FullName = path;

    public string FullName { get; }

    public static CookiesCopy Create(string source, string? directory = null)
    {
        directory ??= Path.Combine(Path.GetDirectoryName(AppSettings.DefaultPath)!, "sign-in");
        if (!File.Exists(source)) throw new ToolException("Your cookies file is missing. Pick it again under Sign in.");
        Directory.CreateDirectory(directory);
        // Copies that a crash left behind. They hold a sign-in, so they shouldn't stay around.
        foreach (var old in Directory.GetFiles(directory, "cookies-*.txt").Where(f => DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > TimeSpan.FromDays(1)))
            TryDelete(old);
        var path = Path.Combine(directory, $"cookies-{Guid.NewGuid():N}.txt");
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
