using System.Diagnostics;
using System.Text;

namespace YtDownloader.Core;

/// <summary>Where the helper programs live, and which JavaScript runtime yt-dlp should use.</summary>
public sealed record ToolPaths(string YtDlp, string Ffmpeg, string Ffprobe, string JsRuntime = "node", string? SignInChoice = null)
{
    /// <summary>
    /// The arguments every yt-dlp call starts with: the JavaScript runtime, where ffmpeg is
    /// when it isn't on PATH, and any sign-in.
    /// </summary>
    public string[] YtDlpBase =>
    [
        "--js-runtimes", JsRuntime,
        .. Path.IsPathRooted(Ffmpeg) ? new[] { "--ffmpeg-location", Path.GetDirectoryName(Ffmpeg)! } : [],
        .. SignIn.ToArgs(SignInChoice),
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
    /// <summary>Runs a program to completion. Cancelling kills it and anything it started.</summary>
    public static async Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string> args,
        Action<string>? onStdOutLine = null,
        Action<string>? onStdErrLine = null,
        CancellationToken ct = default)
    {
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
        catch (System.ComponentModel.Win32Exception)
        {
            throw new ToolException($"Couldn't start {Path.GetFileName(fileName)}. Check that it's installed.");
        }
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        return new ProcessResult(process.ExitCode, stdout.ToString(), stderr.ToString());
    }

    /// <summary>The last meaningful line of a tool's error output, for showing to the user.</summary>
    public static string LastErrorLine(string stderr)
    {
        var lines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var error = lines.LastOrDefault(l => l.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase)) ?? lines.LastOrDefault();
        return error ?? "The tool failed without a message.";
    }
}

static class WorkFolder
{
    /// <summary>Deletes a working folder, retrying while programs that were just ended let go of their files.</summary>
    public static async Task DeleteAsync(string path)
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(250);
            }
        }
    }
}
