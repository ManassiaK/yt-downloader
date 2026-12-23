using System.Diagnostics;

namespace YtDownloader.Core;

public enum LiveStart
{
    /// <summary>Record from this moment on.</summary>
    Now,
    /// <summary>Record from the start of the stream (yt-dlp calls this experimental; at most the last 120 hours).</summary>
    Beginning,
}

/// <param name="Behind">How far a recording from the start of the stream still is from what airs now, once that is known.</param>
public sealed record LiveProgress(TimeSpan Elapsed, long Bytes, TimeSpan? Behind = null);

/// <summary>
/// Records a stream that is live right now. Stopping is the normal way to finish:
/// what was written so far is repackaged into a playable file. What airs from now on is recorded by
/// yt-dlp. What aired already is fetched here, because yt-dlp fetches one fragment after the other,
/// which with short fragments isn't even as fast as the stream itself.
/// </summary>
public sealed class LiveRecorder(ToolPaths tools, HttpClient http)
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
            LiveCatchUp? catchUp = null;
            var poll = PollAsync(work, clock, () => catchUp, progress, pollStop.Token);

            ProcessResult? result = null;
            Exception? problem = null;
            try
            {
                if (start == LiveStart.Beginning) catchUp = await OpenFromStartAsync(info.Url, quality, work, stop).ConfigureAwait(false);
                if (catchUp is not null) problem = await catchUp.RunAsync(stop).ConfigureAwait(false);
                else result = await ProcessRunner.RunAsync(tools.YtDlp, BuildArgs(tools, info.Url, quality, start, work), ct: stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stopped by the user, which is how a recording is meant to end.
            }
            finally
            {
                await pollStop.CancelAsync().ConfigureAwait(false);
                await poll.ConfigureAwait(false);
                catchUp?.Dispose();
            }

            var names = Directory.GetFiles(work, "rec.*").Where(f => new FileInfo(f).Length > 0).Select(f => Path.GetFileName(f)!);
            // Largest first, so the video stream comes before the audio in the saved file.
            var inputs = PickInputs(names).Select(n => Path.Combine(work, n)).OrderByDescending(f => new FileInfo(f).Length).ToList();
            if (inputs.Count == 0)
            {
                throw problem ?? new ToolException(result is { ExitCode: not 0 }
                    ? ProcessRunner.LastErrorLine(result.StdErr)
                    : "Nothing was recorded.");
            }

            var built = folder.PathOf("finished.mkv");
            try
            {
                // A cover or title that is missing isn't worth a message about the recording.
                var finisher = new Finisher(tools);
                await finisher.RunAsync([.. inputs.Select(f => new FinishInput(f, ""))], FileLabels.For(info) with { Chapters = [] },
                    info.Thumbnail is { } cover ? finisher.FetchCoverAsync(cover, work, CancellationToken.None) : null, work, built, CancellationToken.None).ConfigureAwait(false);
                return new DownloadResult(FileNames.Publish(outputDirectory, FileNames.Build(info.Title, null), built),
                    problem is null ? NoteFor(result, tools.FirefoxSignIn) : ErrorText.Friendly(problem, tools.FirefoxSignIn));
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
    /// Finds the streams of a live stream from its first fragment on. Null when YouTube doesn't offer
    /// them in a way that can be fetched here; yt-dlp then gets to try its own.
    /// </summary>
    async Task<LiveCatchUp?> OpenFromStartAsync(string url, QualityPreference quality, string work, CancellationToken ct)
    {
        string[] fromStart = ["--live-from-start"];
        try
        {
            var client = new YtDlpClient(tools);
            var info = (await client.ProbeAsync(url, extraArgs: fromStart, ct: ct).ConfigureAwait(false)).Video;
            if (info?.Live != LiveState.IsLive) return null;
            var option = QualityCatalog.Resolve(QualityCatalog.Build(info), quality);
            var formats = new[] { option.Video, option.Audio }.OfType<StreamFormat>().ToList();
            var ids = formats.Select(f => f.Id).ToList();
            var address = StreamSources.Renewing(c => StreamSources.GetAsync(tools, url, ids, c, fromStart), StreamSources.Usable(info.Addresses, ids));
            return await LiveCatchUp.OpenAsync(http, formats.Select(f => (address(f.Id), Path.Combine(work, $"rec.f{f.Id}.{f.Ext}"))).ToList(),
                async c => (await client.ProbeAsync(url, ct: c).ConfigureAwait(false)).Video?.Live == LiveState.IsLive, ct).ConfigureAwait(false);
        }
        catch (ToolException ex) when (!ErrorText.HitsEveryVideo(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// What to tell the user about a recording that was saved although yt-dlp failed partway.
    /// A null result means the user stopped it, which is the normal way to finish.
    /// </summary>
    public static string? NoteFor(ProcessResult? result, bool signedIn = false) =>
        result is { ExitCode: not 0 } ? ErrorText.Friendly(ProcessRunner.LastErrorLine(result.StdErr), signedIn) : null;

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

    /// <summary>The size of a file as it is now. A folder's listing has an old one for a file that is being written.</summary>
    static long SizeOf(FileInfo file)
    {
        file.Refresh();
        return file.Exists ? file.Length : 0;
    }

    /// <summary>Reports how long the recording runs and how much it holds, until stopped. Never fails: the recording matters more.</summary>
    static async Task PollAsync(string work, Stopwatch clock, Func<LiveCatchUp?> catchUp, IProgress<LiveProgress>? progress, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var own = catchUp();
            long bytes = own?.Bytes ?? 0;
            try { if (own is null) bytes = new DirectoryInfo(work).EnumerateFiles().Sum(SizeOf); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // A file that came or went just then.
            progress?.Report(new LiveProgress(clock.Elapsed, bytes, own?.Behind));
            try { await Task.Delay(PollInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }
}
