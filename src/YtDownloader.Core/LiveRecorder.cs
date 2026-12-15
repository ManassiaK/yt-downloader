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
    public async Task<DownloadResult> RunAsync(
        MediaInfo info, QualityPreference quality, LiveStart start, string outputDirectory,
        IProgress<LiveProgress>? progress = null, CancellationToken stop = default)
    {
        await using var folder = await WorkFolder.CreateAsync(outputDirectory);
        var work = folder.FullName;
        var clock = Stopwatch.StartNew();
        using var pollStop = new CancellationTokenSource();
        var poll = PollAsync(work, clock, progress, pollStop.Token);

        ProcessResult? result = null;
        try
        {
            result = await YtDlpRunner.RunAsync(tools, BuildArgs(tools, info.Url, quality, start, work), ct: stop);
        }
        catch (OperationCanceledException)
        {
            // Stopped by the user: give the ended processes a moment to release their files.
            await Task.Delay(800, CancellationToken.None);
        }
        finally
        {
            pollStop.Cancel();
            await poll;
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
        var remux = await ProcessRunner.RunAsync(tools.Ffmpeg, RemuxArgs(inputs, built), ct: CancellationToken.None);
        if (remux.ExitCode != 0 || !File.Exists(built))
        {
            // Keep the raw recording rather than lose it.
            folder.Keep = true;
            throw new ToolException($"The recording couldn't be repackaged. Its raw files are kept in {work}");
        }
        return new DownloadResult(FileNames.Publish(outputDirectory, FileNames.Build(info.Title, null), built), NoteFor(result));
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
        var usable = names.Where(n => !n.EndsWith(".ytdl") && !n.Contains("-Frag") && !n.StartsWith("rec.temp.")).ToList();
        var finished = usable.Where(n => !n.EndsWith(".part")).ToList();
        var joined = finished.Where(n => n.Split('.').Length == 2).ToList();
        if (joined.Count > 0) return joined;
        return [.. finished, .. usable.Where(n => n.EndsWith(".part") && !finished.Contains(n[..^5]))];
    }

    public static string[] BuildArgs(ToolPaths tools, string url, QualityPreference quality, LiveStart start, string workDirectory)
    {
        var args = new List<string>(tools.YtDlpBase) { "--no-warnings", "--encoding", "utf-8", "--no-playlist", "-q" };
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
