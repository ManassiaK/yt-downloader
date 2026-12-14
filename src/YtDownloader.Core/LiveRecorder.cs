using System.Diagnostics;

namespace YtDownloader.Core;

public enum LiveStart
{
    /// <summary>Record from this moment on.</summary>
    Now,
    /// <summary>Record from the start of the stream (yt-dlp calls this experimental; at most the last 120 hours).</summary>
    Beginning,
}

public sealed record LiveProgress(TimeSpan Elapsed, long Bytes);

/// <summary>
/// Records a stream that is live right now. Stopping is the normal way to finish:
/// yt-dlp is ended, and what it wrote so far is repackaged into a playable file.
/// </summary>
public sealed class LiveRecorder(ToolPaths tools)
{
    /// <summary>Records until the stream ends or <paramref name="stop"/> is signalled, then returns the saved file.</summary>
    public async Task<string> RunAsync(
        MediaInfo info, QualityPreference quality, LiveStart start, string outputDirectory,
        IProgress<LiveProgress>? progress = null, CancellationToken stop = default)
    {
        Directory.CreateDirectory(outputDirectory);
        var work = Path.Combine(outputDirectory, ".partial-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        bool keepWork = false;
        try
        {
            var clock = Stopwatch.StartNew();
            using var pollStop = new CancellationTokenSource();
            var poll = PollAsync(work, clock, progress, pollStop.Token);

            ProcessResult? result = null;
            try
            {
                result = await ProcessRunner.RunAsync(tools.YtDlp, BuildArgs(tools.JsRuntime, info.Url, quality, start, work, tools.SignInChoice), ct: stop);
            }
            catch (OperationCanceledException)
            {
                // Stopped by the user: give the ended processes a moment to release their files.
                await Task.Delay(800, CancellationToken.None);
            }
            pollStop.Cancel();
            await poll;

            var files = Directory.GetFiles(work, "rec.*").Where(f => !f.EndsWith(".ytdl")).ToList();
            var finished = files.Where(f => !f.EndsWith(".part")).ToList();
            var parts = files.Where(f => f.EndsWith(".part") && new FileInfo(f).Length > 0).ToList();
            // Largest first, so the video stream comes before the audio in the saved file.
            var inputs = (finished.Count > 0 ? finished : parts).OrderByDescending(f => new FileInfo(f).Length).ToList();
            if (inputs.Count == 0)
            {
                throw new ToolException(result is { ExitCode: not 0 }
                    ? ProcessRunner.LastErrorLine(result.StdErr)
                    : "Nothing was recorded.");
            }

            var final = FileNames.Unique(outputDirectory, FileNames.Build(info.Title, null), "mkv");
            var remux = await ProcessRunner.RunAsync(tools.Ffmpeg, RemuxArgs(inputs, final), ct: CancellationToken.None);
            if (remux.ExitCode != 0 || !File.Exists(final))
            {
                // Keep the raw recording rather than lose it.
                keepWork = true;
                throw new ToolException($"The recording couldn't be repackaged. Its raw files are kept in {work}");
            }
            return final;
        }
        finally
        {
            if (!keepWork)
            {
                try { Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    public static string[] BuildArgs(string jsRuntime, string url, QualityPreference quality, LiveStart start, string workDirectory, string? signIn = null)
    {
        var args = new List<string> { "--js-runtimes", jsRuntime, "--no-warnings", "--encoding", "utf-8", "--no-playlist", "-q" };
        args.AddRange(SignIn.ToArgs(signIn));
        if (quality.Kind == QualityKind.MaxHeight) { args.Add("-S"); args.Add($"res:{quality.MaxHeight}"); }
        if (start == LiveStart.Beginning) args.Add("--live-from-start");
        args.AddRange(["-P", workDirectory, "-o", "rec.%(ext)s", url]);
        return [.. args];
    }

    /// <summary>Joins one or more recorded streams into a single file without re-encoding.</summary>
    public static string[] RemuxArgs(IReadOnlyList<string> inputs, string output)
    {
        var args = new List<string> { "-v", "error", "-y" };
        foreach (var input in inputs) { args.Add("-i"); args.Add(input); }
        for (int i = 0; i < inputs.Count; i++) { args.Add("-map"); args.Add(i.ToString()); }
        args.AddRange(["-c", "copy", output]);
        return [.. args];
    }

    static async Task PollAsync(string work, Stopwatch clock, IProgress<LiveProgress>? progress, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            long bytes = 0;
            try { bytes = new DirectoryInfo(work).EnumerateFiles().Sum(f => f.Length); }
            catch (IOException) { }
            progress?.Report(new LiveProgress(clock.Elapsed, bytes));
            try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { }
        }
    }
}
