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
    /// <summary>Runs the download and returns the finished file.</summary>
    public async Task<DownloadResult> RunAsync(DownloadRequest request, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
    {
        var q = request.Quality;
        var range = request.Range;
        await using var work = await WorkFolder.CreateAsync(request.OutputDirectory);
        progress?.Report(new DownloadProgress(DownloadStage.Starting));
        var built = work.PathOf("finished." + q.Container);
        double? start = null;

        // A short section of a long video: fetch only that slice. If that fails, download all of it and cut.
        if (q.Video is not null && CutPlanner.ShouldFetchSlice(range, q.EstimateBytes(request.Info.Duration ?? 0)))
        {
            try { start = await FetchSliceAsync(request, range!, work.FullName, built, progress, ct); }
            catch (ToolException) { work.Clear(); }
        }
        start ??= await FetchAllAsync(request, work.FullName, built, progress, ct);

        string? subtitles = null, note = null;
        if (request.Subtitles is not null)
            (subtitles, note) = await FetchSubtitlesAsync(request, start.Value, range?.End ?? double.MaxValue, work.FullName, ct);

        // Only finished files reach the save folder, and the subtitles get the video's name.
        var final = FileNames.Publish(request.OutputDirectory, FileNames.Build(request.Info.Title, range), built, subtitles);
        progress?.Report(new DownloadProgress(DownloadStage.Done, 1));
        return new DownloadResult(final, note);
    }

    /// <summary>Downloads the streams from beginning to end, then joins or cuts them. Returns the time at which the file starts.</summary>
    async Task<double> FetchAllAsync(DownloadRequest request, string work, string built, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        var q = request.Quality;
        var range = request.Range;
        double downloadShare = range is null ? 1.0 : 0.95;

        // Whole video with both streams: let yt-dlp join them. Otherwise fetch each stream as its own file.
        bool merge = range is null && q.Video is not null && q.Audio is not null;
        string format = merge
            ? $"{q.Video!.Id}+{q.Audio!.Id}"
            : string.Join(',', new[] { q.Video?.Id, q.Audio?.Id }.Where(id => id is not null));
        List<string> args =
        [
            .. tools.YtDlpBase, "--no-warnings", "--encoding", "utf-8", "--no-playlist",
            "--newline", "--progress", "--progress-template", ProgressLine.Template,
            "-N", "4", "-f", format,
            // The folder goes in separately: inside the name, a "%(" in it would be read as a placeholder.
            "-P", work, "-o", merge ? "merged.%(ext)s" : "%(format_id)s.%(ext)s",
        ];
        if (merge) { args.Add("--merge-output-format"); args.Add(q.Container); }
        args.Add(request.Info.Url);

        long expected = (q.Video?.FileSize ?? 0) + (q.Audio?.FileSize ?? 0);
        long finishedFiles = 0, lastDownloaded = 0, lastTotal = 0;
        var result = await YtDlpRunner.RunAsync(tools, args, line =>
        {
            if (ProgressLine.TryParse(line) is not { } p) return;
            if (p.Downloaded < lastDownloaded) finishedFiles += lastTotal;
            lastDownloaded = p.Downloaded;
            lastTotal = p.Total ?? p.Downloaded;
            double? fraction = expected > 0
                ? Math.Min(1, (finishedFiles + p.Downloaded) / (double)expected) * downloadShare
                : null;
            progress?.Report(new DownloadProgress(DownloadStage.Downloading, fraction, p.Speed, p.Eta));
        }, ct);
        if (result.ExitCode != 0) throw new ToolException(ProcessRunner.LastErrorLine(result.StdErr));

        if (merge)
        {
            File.Move(Find(work, "merged"), built);
            return 0;
        }
        progress?.Report(new DownloadProgress(DownloadStage.Cutting, downloadShare));
        var videoFile = q.Video is null ? null : Find(work, q.Video.Id);
        var audioFile = q.Audio is null ? null : Find(work, q.Audio.Id);
        return await CutAsync(videoFile, audioFile, range, request.Cut, work, built, ct);
    }

    /// <summary>Asks yt-dlp for fresh stream addresses, then has ffmpeg read only the section from them.</summary>
    async Task<double> FetchSliceAsync(DownloadRequest request, TimeRange range, string work, string final, IProgress<DownloadProgress>? progress, CancellationToken ct)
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
            double fraction = Math.Min(0.95, bytes / (double)expected * 0.95);
            TimeSpan? eta = speed > 0 && expected > bytes ? TimeSpan.FromSeconds((expected - bytes) / speed.Value) : null;
            progress?.Report(new DownloadProgress(DownloadStage.Downloading, fraction, speed, eta));
        }

        var cutVideo = audio is null ? final : Path.Combine(work, "cut-video.mkv");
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
        if (audio is null) return from;

        progress?.Report(new DownloadProgress(DownloadStage.Cutting, 0.95));
        var cutAudio = Path.Combine(work, "cut-audio.mka");
        await Ffmpeg(CutPlanner.SliceAudioArgs(audio.Value.Url, audio.Value.Headers, cutAudio, from, range.End), ct);
        await Ffmpeg(CutPlanner.MuxArgs(cutVideo, cutAudio, final), ct);
        return from;
    }

    /// <summary>Cuts the downloaded streams and returns the time at which the saved file really starts.</summary>
    async Task<double> CutAsync(string? video, string? audio, TimeRange? range, CutMode mode, string work, string final, CancellationToken ct)
    {
        // No range: this is a single stream (audio only, or a video with no sound) that only needs repackaging.
        double start = range?.Start ?? 0;
        double end = range?.End ?? 360000;

        if (video is null)
        {
            await Ffmpeg(CutPlanner.AudioArgs(audio!, final, start, end), ct);
            return start;
        }

        double from = start;
        var cutVideo = audio is null ? final : Path.Combine(work, "cut-video.mkv");
        if (mode == CutMode.Exact && range is not null)
        {
            await Ffmpeg(CutPlanner.ExactVideoArgs(video, cutVideo, range), ct);
        }
        else
        {
            await Ffmpeg(CutPlanner.LosslessVideoArgs(video, cutVideo, new TimeRange(start, end)), ct);
            var probe = await ProcessRunner.RunAsync(tools.Ffprobe, CutPlanner.StartTimeProbeArgs(cutVideo), ct: ct);
            if (probe.ExitCode != 0) throw new ToolException(ProcessRunner.LastErrorLine(probe.StdErr));
            from = CutPlanner.ParseStartTime(probe.StdOut, start);
        }
        if (audio is null) return from;

        var cutAudio = Path.Combine(work, "cut-audio.mka");
        await Ffmpeg(CutPlanner.AudioArgs(audio, cutAudio, from, end), ct);
        await Ffmpeg(CutPlanner.MuxArgs(cutVideo, cutAudio, final), ct);
        return from;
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
        Directory.GetFiles(directory, baseName + ".*").FirstOrDefault(f => !f.EndsWith(".part") && !f.EndsWith(".ytdl"))
        ?? throw new ToolException("The download finished but its file is missing.");
}
