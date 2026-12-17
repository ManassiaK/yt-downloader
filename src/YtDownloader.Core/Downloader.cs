namespace YtDownloader.Core;

public sealed record DownloadRequest(
    MediaInfo Info, QualityOption Quality, TimeRange? Range, CutMode Cut, string OutputDirectory, SubtitleTrack? Subtitles = null)
{
    /// <summary>
    /// Works out a saved download from the video as it is now, which can have changed since it was queued.
    /// The note says what can't be done as asked, without being a reason to stop.
    /// </summary>
    public static (DownloadRequest Request, string? Note) From(SavedDownload job, MediaInfo info)
    {
        if (info.Live == LiveState.IsLive) throw new ToolException("This stream is live right now. Load its own link to record it.");
        if (info.Live == LiveState.Upcoming) throw new ToolException("This stream hasn't started yet.");
        var quality = QualityCatalog.Resolve(QualityCatalog.Build(info), job.Quality);
        var range = job.Range is null ? null : TimeRange.Create(job.Range.Start, job.Range.End, info.Duration);
        var subtitles = SubtitleTrack.Find(info, job.Subtitles);
        return (new DownloadRequest(info, quality, range, job.Cut, job.Folder, subtitles),
            subtitles is null && job.Subtitles is not null ? "this video has no subtitles" : null);
    }
}

/// <summary>A finished download. Note says what is missing from it, such as subtitles that couldn't be saved.</summary>
public sealed record DownloadResult(string Path, string? Note = null);

/// <summary>Carries what a stopped or failed download had fetched over to its next attempt.</summary>
public sealed class PartialDownload
{
    /// <summary>The folder inside the save folder that holds it, or null when there is nothing to continue from.</summary>
    public string? Folder { get; set; }

    /// <summary>Set before cancelling to say that the download will be continued later.</summary>
    public bool KeepWhenStopped { get; set; }
}

/// <summary>Reads what a link points to: a single video or a playlist.</summary>
public sealed class YtDlpClient(ToolPaths tools)
{
    /// <param name="wholePlaylist">For a video link that also names a playlist: true reads the playlist, false only the video.</param>
    public async Task<ProbeResult> ProbeAsync(string url, bool wholePlaylist = false, CancellationToken ct = default, string[]? extraArgs = null)
    {
        string[] args =
        [
            .. tools.YtDlpBase, "--no-warnings", "--encoding", "utf-8",
            "--flat-playlist", wholePlaylist ? "--yes-playlist" : "--no-playlist", .. extraArgs ?? [], "-J", url,
        ];
        var result = await YtDlpRunner.RunAsync(tools, args, ct: ct);
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StdOut))
            throw new ToolException(ProcessRunner.LastErrorLine(result.StdErr));
        return YtDlpJson.Parse(result.StdOut);
    }
}

/// <summary>Downloads a whole video or a section of one, without re-encoding unless asked.</summary>
public sealed class Downloader(ToolPaths tools)
{
    /// <summary>The fetched video and audio, not joined yet, and the time in the video at which they start.</summary>
    sealed record Streams(string? Video, string? Audio, double Start);

    /// <summary>Runs the download and returns the finished file.</summary>
    /// <param name="partial">Where to continue from. It is updated when the download stops or fails before it is done.</param>
    public async Task<DownloadResult> RunAsync(DownloadRequest request, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default, PartialDownload? partial = null)
    {
        var contents = Describe(request);
        await using var work = await WorkFolder.CreateAsync(request.OutputDirectory, partial?.Folder, contents);
        if (partial is not null) partial.Folder = null;
        bool fetched = false;
        try
        {
            return await RunAsync(request, work, () => fetched = true, progress, ct);
        }
        catch (Exception) when (partial is not null && (ct.IsCancellationRequested ? partial.KeepWhenStopped : !fetched))
        {
            // After a failure with everything fetched, the streams themselves may be what is wrong, so those aren't kept.
            partial.Folder = await work.SetAsideAsync(contents);
            throw;
        }
    }

    /// <summary>Names the exact streams of a download, so that kept files are only ever continued with the same ones.</summary>
    static string Describe(DownloadRequest request) =>
        string.Join(' ', new[] { request.Quality.Video, request.Quality.Audio }.OfType<StreamFormat>().Select(s => $"{s.Id}:{s.FileSize}").Prepend(request.Info.Id));

    async Task<DownloadResult> RunAsync(DownloadRequest request, WorkFolder work, Action fetched, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        var q = request.Quality;
        var range = request.Range;
        progress?.Report(new DownloadProgress(DownloadStage.Starting));
        Streams? streams = null;

        // A short section of a long video: fetch only that slice. If that fails, download all of it and cut.
        if (q.Video is not null && !work.HasStreams && CutPlanner.ShouldFetchSlice(range, q.EstimateBytes(request.Info.Duration ?? 0)))
        {
            try { streams = await FetchSliceAsync(request, range!, work.FullName, progress, ct); }
            catch (ToolException) { work.Clear(); }
        }
        if (streams is null)
        {
            await FetchAllAsync(request, work.Streams, progress, ct);
            fetched();
            var video = q.Video is null ? null : Find(work.Streams, q.Video.Id);
            var audio = q.Audio is null ? null : Find(work.Streams, q.Audio.Id);
            if (range is not null) progress?.Report(new DownloadProgress(DownloadStage.Cutting, DownloadShare));
            streams = range is null ? new Streams(video, audio, 0) : await CutAsync(video, audio, range, request.Cut, work.FullName, ct);
        }

        string? subtitles = null, subtitleNote = null;
        if (request.Subtitles is not null)
            (subtitles, subtitleNote) = await FetchSubtitlesAsync(request, streams.Start, range?.End ?? double.MaxValue, work.FullName, ct);

        progress?.Report(new DownloadProgress(DownloadStage.Finishing, 0.98));
        var built = work.PathOf("finished." + q.Container);
        var inputs = new List<FinishInput>();
        if (streams.Video is not null) inputs.Add(new FinishInput(streams.Video, "v:0"));
        if (streams.Audio is not null) inputs.Add(new FinishInput(streams.Audio, "a:0"));
        var labelNote = await new Finisher(tools).RunAsync(inputs, FileLabels.For(request.Info, range, streams.Start), request.Info.Thumbnail, work.FullName, built, ct);

        // Only finished files reach the save folder, and the subtitles get the video's name.
        var final = FileNames.Publish(request.OutputDirectory, FileNames.Build(request.Info.Title, range), built, subtitles);
        progress?.Report(new DownloadProgress(DownloadStage.Done, 1));
        var notes = new[] { subtitleNote, labelNote }.OfType<string>().ToList();
        return new DownloadResult(final, notes.Count == 0 ? null : string.Join(", and ", notes));
    }

    /// <summary>How much of the progress bar the download itself takes; the rest is cutting and joining.</summary>
    const double DownloadShare = 0.95;

    /// <summary>Downloads the streams from beginning to end, each as its own file, continuing any that are partly there.</summary>
    async Task FetchAllAsync(DownloadRequest request, string folder, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        var q = request.Quality;
        List<string> args =
        [
            .. tools.YtDlpBase, "--no-warnings", "--encoding", "utf-8", "--no-playlist",
            "--newline", "--progress", "--progress-template", ProgressLine.Template,
            "-N", "4", "-f", string.Join(',', new[] { q.Video?.Id, q.Audio?.Id }.OfType<string>()),
            // The folder goes in separately: inside the name, a "%(" in it would be read as a placeholder.
            "-P", folder, "-o", "%(format_id)s.%(ext)s", request.Info.Url,
        ];

        long expected = (q.Video?.FileSize ?? 0) + (q.Audio?.FileSize ?? 0);
        // Streams that were finished before a pause aren't reported again.
        long finishedFiles = Directory.GetFiles(folder).Where(f => !f.EndsWith(".part")).Sum(f => new FileInfo(f).Length);
        long lastDownloaded = 0, lastTotal = 0;
        var result = await YtDlpRunner.RunAsync(tools, args, line =>
        {
            if (ProgressLine.TryParse(line) is not { } p) return;
            if (p.Downloaded < lastDownloaded) finishedFiles += lastTotal;
            lastDownloaded = p.Downloaded;
            lastTotal = p.Total ?? p.Downloaded;
            double? fraction = expected > 0
                ? Math.Min(1, (finishedFiles + p.Downloaded) / (double)expected) * DownloadShare
                : null;
            progress?.Report(new DownloadProgress(DownloadStage.Downloading, fraction, p.Speed, p.Eta));
        }, ct);
        if (result.ExitCode != 0) throw new ToolException(ProcessRunner.LastErrorLine(result.StdErr));
    }

    /// <summary>Asks yt-dlp for fresh stream addresses, then has ffmpeg read only the section from them.</summary>
    async Task<Streams> FetchSliceAsync(DownloadRequest request, TimeRange range, string work, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        var q = request.Quality;
        var sources = await StreamSources.GetAsync(tools, request.Info.Url, new[] { q.Video!.Id, q.Audio?.Id }.OfType<string>(), ct);
        if (!sources.TryGetValue(q.Video.Id, out var video)) throw new ToolException("The video stream's address wasn't returned.");
        (string Url, IReadOnlyDictionary<string, string> Headers)? audio = null;
        if (q.Audio is not null)
        {
            if (!sources.TryGetValue(q.Audio.Id, out var a)) throw new ToolException("The audio stream's address wasn't returned.");
            audio = a;
        }

        long expected = Math.Max(1, (long)((q.Video.BitrateKbps ?? 0) * 125 * range.Length));
        long lastBytes = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double lastTime = 0;
        void OnLine(string line)
        {
            if (CutPlanner.ParseProgressSize(line) is not long bytes) return;
            double now = clock.Elapsed.TotalSeconds;
            double? speed = now - lastTime > 0.2 ? (bytes - lastBytes) / (now - lastTime) : null;
            lastBytes = bytes;
            lastTime = now;
            double fraction = Math.Min(1, bytes / (double)expected) * DownloadShare;
            TimeSpan? eta = speed > 0 && expected > bytes ? TimeSpan.FromSeconds((expected - bytes) / speed.Value) : null;
            progress?.Report(new DownloadProgress(DownloadStage.Downloading, fraction, speed, eta));
        }

        var cutVideo = Path.Combine(work, "cut-video.mkv");
        double from = range.Start;
        if (request.Cut == CutMode.Exact)
        {
            await Ffmpeg(CutPlanner.SliceExactVideoArgs(video.Url, video.Headers, cutVideo, range), ct, OnLine);
        }
        else
        {
            await Ffmpeg(CutPlanner.SliceVideoArgs(video.Url, video.Headers, cutVideo, range), ct, OnLine);
            var start = await ProcessRunner.RunAsync(tools.Ffprobe, CutPlanner.StartTimeProbeArgs(cutVideo), ct: ct);
            if (start.ExitCode != 0) throw new ToolException(ProcessRunner.LastErrorLine(start.StdErr));
            from = CutPlanner.ParseStartTime(start.StdOut, range.Start);
        }
        if (!File.Exists(cutVideo) || new FileInfo(cutVideo).Length == 0) throw new ToolException("The slice came back empty.");
        if (audio is null) return new Streams(cutVideo, null, from);

        progress?.Report(new DownloadProgress(DownloadStage.Cutting, DownloadShare));
        var cutAudio = Path.Combine(work, "cut-audio.mka");
        await Ffmpeg(CutPlanner.SliceAudioArgs(audio.Value.Url, audio.Value.Headers, cutAudio, from, range.End), ct);
        return new Streams(cutVideo, cutAudio, from);
    }

    /// <summary>Cuts the downloaded streams. A lossless cut can start a little before the time that was asked for.</summary>
    async Task<Streams> CutAsync(string? video, string? audio, TimeRange range, CutMode mode, string work, CancellationToken ct)
    {
        double from = range.Start;
        string? cutVideo = null, cutAudio = null;
        if (video is not null)
        {
            cutVideo = Path.Combine(work, "cut-video.mkv");
            if (mode == CutMode.Exact)
            {
                await Ffmpeg(CutPlanner.ExactVideoArgs(video, cutVideo, range), ct);
            }
            else
            {
                await Ffmpeg(CutPlanner.LosslessVideoArgs(video, cutVideo, range), ct);
                var probe = await ProcessRunner.RunAsync(tools.Ffprobe, CutPlanner.StartTimeProbeArgs(cutVideo), ct: ct);
                if (probe.ExitCode != 0) throw new ToolException(ProcessRunner.LastErrorLine(probe.StdErr));
                from = CutPlanner.ParseStartTime(probe.StdOut, range.Start);
            }
        }
        if (audio is not null)
        {
            cutAudio = Path.Combine(work, "cut-audio.mka");
            await Ffmpeg(CutPlanner.AudioArgs(audio, cutAudio, from, range.End), ct);
        }
        return new Streams(cutVideo, cutAudio, from);
    }

    /// <summary>Makes an .srt in the work folder, timed to match the video. Returns a note instead of failing the download.</summary>
    async Task<(string? File, string? Note)> FetchSubtitlesAsync(DownloadRequest request, double from, double to, string work, CancellationToken ct)
    {
        var track = request.Subtitles!;
        for (int attempt = 1; ; attempt++)
        {
            ProcessResult result;
            try { result = await YtDlpRunner.RunAsync(tools, Subtitles.Args(tools, request.Info.Url, track, work), ct: ct); }
            catch (ToolException) { return (null, "subtitles couldn't be fetched"); }
            if (Directory.GetFiles(work, "subs.*json3").FirstOrDefault() is { } file)
            {
                try
                {
                    var cues = Subtitles.Cut(Subtitles.Parse(await File.ReadAllTextAsync(file, ct)), from, to, track.Automatic);
                    if (cues.Count == 0) return (null, "no subtitles in this part");
                    var srt = Path.Combine(work, "finished.srt");
                    await File.WriteAllTextAsync(srt, Subtitles.ToSrt(cues), new System.Text.UTF8Encoding(true), ct);
                    return (srt, null);
                }
                catch (System.Text.Json.JsonException)
                {
                    return (null, "subtitles couldn't be read");
                }
            }
            bool tooMany = result.StdErr.Contains("429");
            if (attempt == 3 || !tooMany) return (null, tooMany ? "YouTube refused the subtitles for now" : "subtitles couldn't be fetched");
            // YouTube limits subtitle requests; a short wait is often enough.
            await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct);
        }
    }

    async Task Ffmpeg(string[] args, CancellationToken ct, Action<string>? onStdOutLine = null)
    {
        var result = await ProcessRunner.RunAsync(tools.Ffmpeg, args, onStdOutLine, ct: ct);
        if (result.ExitCode != 0) throw new ToolException(ProcessRunner.LastErrorLine(result.StdErr));
    }

    static string Find(string directory, string baseName) =>
        Directory.GetFiles(directory).FirstOrDefault(f => Path.GetFileNameWithoutExtension(f) == baseName && !f.EndsWith(".part") && !f.EndsWith(".ytdl"))
        ?? throw new ToolException("The download finished but its file is missing.");
}
