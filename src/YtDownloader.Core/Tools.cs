using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace YtDownloader.Core;

/// <summary>Where the helper programs live, and which JavaScript runtime yt-dlp should use.</summary>
public sealed record ToolPaths(string YtDlp, string Ffmpeg, string Ffprobe, string JsRuntime = "node", bool FirefoxSignIn = false)
{
    /// <summary>
    /// The arguments every yt-dlp call starts with: the JavaScript runtime, where ffmpeg is
    /// when it isn't on PATH, and the sign-in if there is one.
    /// </summary>
    public string[] YtDlpBase =>
    [
        "--js-runtimes", JsRuntime,
        .. Path.IsPathRooted(Ffmpeg) ? new[] { "--ffmpeg-location", Path.GetDirectoryName(Ffmpeg)! } : [],
        .. FirefoxSignIn ? new[] { "--cookies-from-browser", Firefox.Name } : [],
    ];

    /// <summary>Finds yt-dlp in a "tools" folder beside the app or above it, else relies on PATH.</summary>
    public static ToolPaths Locate(string? startDirectory = null)
    {
        string ytDlp = "yt-dlp";
        for (var dir = new DirectoryInfo(startDirectory ?? AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "tools", "yt-dlp.exe");
            if (File.Exists(candidate)) { ytDlp = candidate; break; }
        }
        return new ToolPaths(ytDlp, "ffmpeg", "ffprobe");
    }
}

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);

public static class ProcessRunner
{
    /// <summary>How long a program that was told to end may take before its files are expected to be free.</summary>
    static readonly TimeSpan EndingTime = TimeSpan.FromSeconds(5);

    /// <summary>Runs a program to completion. Cancelling ends it and anything it started, and waits for them to be gone.</summary>
    public static async Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string> args,
        Action<string>? onStdOutLine = null,
        Action<string>? onStdErrLine = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ct.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var process = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            if (onStdOutLine is null) stdout.AppendLine(e.Data); else onStdOutLine(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            stderr.AppendLine(e.Data);
            onStdErrLine?.Invoke(e.Data);
        };

        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            throw new ToolException($"Couldn't start {Path.GetFileName(fileName)}. Check that it's installed.");
        }
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // It may have ended by itself just now, or part of it may refuse to; either way this is a cancel.
            try { process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException or NotSupportedException) { }
            // Whoever comes next, such as a cleanup of its folder, needs its files to be free.
            using var ending = new CancellationTokenSource(EndingTime);
            try { await process.WaitForExitAsync(ending.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            throw;
        }
        return new ProcessResult(process.ExitCode, stdout.ToString(), stderr.ToString());
    }

    /// <summary>The last meaningful line of a tool's error output, for showing to the user.</summary>
    public static string LastErrorLine(string stderr)
    {
        ArgumentNullException.ThrowIfNull(stderr);
        var lines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var error = lines.LastOrDefault(l => l.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase)) ?? lines.LastOrDefault();
        return error ?? "The tool failed without a message.";
    }
}
