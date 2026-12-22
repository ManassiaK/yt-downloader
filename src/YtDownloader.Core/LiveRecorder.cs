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
    static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    /// <summary>Records until the stream ends or <paramref name="stop"/> is signalled, then returns the saved file.</summary>
    public async Task<DownloadResult> RunAsync(
        MediaInfo info, QualityPreference quality, LiveStart start, string outputDirectory,
        IProgress<LiveProgress>? progress = null, CancellationToken stop = default)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(quality);
        var folder = await WorkFolder.CreateAsync(outputDirectory).ConfigureAwait(false);
        await using (folder.ConfigureAwait(false))
        {
            var work = folder.FullName;
            var clock = Stopwatch.StartNew();
            using var pollStop = new CancellationTokenSource();
            var poll = PollAsync(work, clock, progress, pollStop.Token);

            ProcessResult? result = null;
            try
            {
                result = await YtDlpRunner.RunAsync(tools, BuildArgs(tools, info.Url, quality, start, work), ct: stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stopped by the user, which is how a recording is meant to end.
            }
            finally
            {
                await pollStop.CancelAsync().ConfigureAwait(false);
                await poll.ConfigureAwait(false);
            }

            var names = Directory.GetFiles(work, "rec.*").Where(f => new FileInfo(f).Length > 0).Select(f => Path.GetFileName(f)!);
            // Largest first, so the video stream comes before the audio in the saved file.
            var inputs = PickInputs(names).Select(n => Path.Combine(work, n)).OrderByDescending(f => new FileInfo(f).Length).ToList();
            if (inputs.Count == 0)
            {
                throw new ToolException(result is { ExitCode: not 0 }
                    ? ProcessRunner.LastErrorLine(result.StdErr)
                    : "Nothing was recorded.");
            }

            var built = folder.PathOf("finished.mkv");
            try
            {
                // A cover or title that is missing isn't worth a message about the recording.
                await new Finisher(tools).RunAsync([.. inputs.Select(f => new FinishInput(f, ""))], FileLabels.For(info) with { Chapters = [] }, info.Thumbnail, work, built, CancellationToken.None).ConfigureAwait(false);
                return new DownloadResult(FileNames.Publish(outputDirectory, FileNames.Build(info.Title, null), built), NoteFor(result));
            }
            catch (Exception ex)
            {
                // Whatever went wrong, such as a full disk, keep the raw recording: it can't be made again.
                folder.Keep = true;
                if (ex is not (ToolException or IOException or UnauthorizedAccessException)) throw;
                throw new ToolException($"The recording couldn't be finished. Its raw files are kept in {work}");
            }
        }
    }

    /// <summary>
    /// What to tell the user about a recording that was saved although yt-dlp failed partway.
    /// A null result means the user stopped it, which is the normal way to finish.
    /// </summary>
    public static string? NoteFor(ProcessResult? result) =>
        result is { ExitCode: not 0 } ? ErrorText.Friendly(ProcessRunner.LastErrorLine(result.StdErr)) : null;

    /// <summary>
    /// Chooses what to save from yt-dlp's output files. A joined file holds everything; otherwise
    /// each stream's own file is used, finished or not, so that no stream is left out.
    /// </summary>
    public static IReadOnlyList<string> PickInputs(IEnumerable<string> names)
    {
        var usable = names.Where(n => !n.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase)
            && !n.Contains("-Frag", StringComparison.Ordinal) && !n.StartsWith("rec.temp.", StringComparison.Ordinal)).ToList();
        var finished = usable.Where(n => !n.EndsWith(".part", StringComparison.OrdinalIgnoreCase)).ToList();
        var joined = finished.Where(n => n.Split('.').Length == 2).ToList();
        if (joined.Count > 0) return joined;
        return [.. finished, .. usable.Where(n => n.EndsWith(".part", StringComparison.OrdinalIgnoreCase) && !finished.Contains(n[..^5]))];
    }

    public static string[] BuildArgs(ToolPaths tools, string url, QualityPreference quality, LiveStart start, string workDirectory)
    {
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(quality);
        var args = new List<string>(tools.YtDlpBase) { "--no-warnings", "--encoding", "utf-8", "--no-playlist", "-q" };
        if (quality.Kind == QualityKind.MaxHeight) args.AddRange(["-S", $"res:{quality.MaxHeight}"]);
        if (start == LiveStart.Beginning) args.Add("--live-from-start");
        args.AddRange(["-P", workDirectory, "-o", "rec.%(ext)s", url]);
        return [.. args];
    }

    /// <summary>Reports how long the recording runs and how much it holds, until stopped. Never fails: the recording matters more.</summary>
    static async Task PollAsync(string work, Stopwatch clock, IProgress<LiveProgress>? progress, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            long bytes = 0;
            try { bytes = new DirectoryInfo(work).EnumerateFiles().Sum(f => f.Length); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // A file that came or went just then.
            progress?.Report(new LiveProgress(clock.Elapsed, bytes));
            try { await Task.Delay(PollInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }
}
