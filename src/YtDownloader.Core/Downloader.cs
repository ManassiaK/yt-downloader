namespace YtDownloader.Core;

public sealed record DownloadRequest(MediaInfo Info, QualityOption Quality, TimeRange? Range, CutMode Cut, string OutputDirectory);

/// <summary>Reads what a link points to: a single video or a playlist.</summary>
public sealed class YtDlpClient(ToolPaths tools)
{
    /// <param name="wholePlaylist">For a video link that also names a playlist: true reads the playlist, false only the video.</param>
    public async Task<ProbeResult> ProbeAsync(string url, bool wholePlaylist = false, CancellationToken ct = default)
    {
        string[] args =
        [
            "--js-runtimes", tools.JsRuntime, "--no-warnings", "--encoding", "utf-8",
            "--flat-playlist", wholePlaylist ? "--yes-playlist" : "--no-playlist", "-J", url,
        ];
        var result = await ProcessRunner.RunAsync(tools.YtDlp, args, ct: ct);
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StdOut))
            throw new ToolException(ProcessRunner.LastErrorLine(result.StdErr));
        return YtDlpJson.Parse(result.StdOut);
    }
}

/// <summary>Downloads a whole video or a section of one, without re-encoding unless asked.</summary>
public sealed class Downloader(ToolPaths tools)
{
    /// <summary>Runs the download and returns the path of the finished file.</summary>
    public async Task<string> RunAsync(DownloadRequest request, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
    {
        var q = request.Quality;
        var range = request.Range;
        Directory.CreateDirectory(request.OutputDirectory);
        var work = Path.Combine(request.OutputDirectory, ".partial-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        try
        {
            progress?.Report(new DownloadProgress(DownloadStage.Starting));
            var name = FileNames.Build(request.Info.Title, range);
            var final = FileNames.Unique(request.OutputDirectory, name, q.Container);
            double downloadShare = range is null ? 1.0 : 0.95;

            // A short section of a long video: fetch only that slice. If that fails, fall through to the full download.
            if (q.Video is not null && CutPlanner.ShouldFetchSlice(range, q.EstimateBytes(request.Info.Duration ?? 0)))
            {
                try
                {
                    await FetchSliceAsync(request, range!, work, final, progress, ct);
                    progress?.Report(new DownloadProgress(DownloadStage.Done, 1));
                    return final;
                }
                catch (ToolException)
                {
                    foreach (var f in Directory.GetFiles(work)) File.Delete(f);
                    if (File.Exists(final)) File.Delete(final);
                }
            }

            // Whole video with both streams: let yt-dlp join them. Otherwise fetch each stream as its own file.
            bool merge = range is null && q.Video is not null && q.Audio is not null;
            string format = merge
                ? $"{q.Video!.Id}+{q.Audio!.Id}"
                : string.Join(',', new[] { q.Video?.Id, q.Audio?.Id }.Where(id => id is not null));
            var args = new List<string>
            {
                "--js-runtimes", tools.JsRuntime, "--no-warnings", "--encoding", "utf-8", "--no-playlist",
                "--newline", "--progress", "--progress-template", ProgressLine.Template,
                "-N", "4", "-f", format,
                "-o", Path.Combine(work, merge ? "merged.%(ext)s" : "%(format_id)s.%(ext)s"),
            };
            if (merge) { args.Add("--merge-output-format"); args.Add(q.Container); }
            args.Add(request.Info.Url);

            long expected = (q.Video?.FileSize ?? 0) + (q.Audio?.FileSize ?? 0);
            long finishedFiles = 0, lastDownloaded = 0, lastTotal = 0;
            var result = await ProcessRunner.RunAsync(tools.YtDlp, args, line =>
            {
                if (ProgressLine.TryParse(line) is not { } p) return;
                if (p.Downloaded < lastDownloaded) finishedFiles += lastTotal;
                lastDownloaded = p.Downloaded;
                lastTotal = p.Total ?? p.Downloaded;
                double? fraction = expected > 0
                    ? Math.Min(1, (finishedFiles + p.Downloaded) / (double)expected) * downloadShare
                    : null;
                progress?.Report(new DownloadProgress(DownloadStage.Downloading, fraction, p.Speed, p.Eta));
            }, ct: ct);
            if (result.ExitCode != 0) throw new ToolException(ProcessRunner.LastErrorLine(result.StdErr));

            if (merge)
            {
                File.Move(Find(work, "merged"), final);
            }
            else
            {
                progress?.Report(new DownloadProgress(DownloadStage.Cutting, downloadShare));
                var videoFile = q.Video is null ? null : Find(work, q.Video.Id);
                var audioFile = q.Audio is null ? null : Find(work, q.Audio.Id);
                await CutAsync(videoFile, audioFile, range, request.Cut, work, final, ct);
            }

            progress?.Report(new DownloadProgress(DownloadStage.Done, 1));
            return final;
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Asks yt-dlp for fresh stream addresses, then has ffmpeg read only the section from them.</summary>
    async Task FetchSliceAsync(DownloadRequest request, TimeRange range, string work, string final, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        var q = request.Quality;
        string[] probeArgs =
        [
            "--js-runtimes", tools.JsRuntime, "--no-warnings", "--encoding", "utf-8", "--no-playlist",
            "-f", string.Join(',', new[] { q.Video!.Id, q.Audio?.Id }.Where(id => id is not null)),
            "--print", "%(format_id)s\t%(url)s\t%(http_headers)j", request.Info.Url,
        ];
        var probe = await ProcessRunner.RunAsync(tools.YtDlp, probeArgs, ct: ct);
        if (probe.ExitCode != 0) throw new ToolException(ProcessRunner.LastErrorLine(probe.StdErr));
        var sources = ParseSources(probe.StdOut);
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
        if (audio is null) return;

        progress?.Report(new DownloadProgress(DownloadStage.Cutting, 0.95));
        var cutAudio = Path.Combine(work, "cut-audio.mka");
        await Ffmpeg(CutPlanner.SliceAudioArgs(audio.Value.Url, audio.Value.Headers, cutAudio, from, range.End), ct);
        await Ffmpeg(CutPlanner.MuxArgs(cutVideo, cutAudio, final), ct);
    }

    /// <summary>Reads "format id, address, headers as JSON" lines, separated by tabs.</summary>
    public static Dictionary<string, (string Url, IReadOnlyDictionary<string, string> Headers)> ParseSources(string output)
    {
        var result = new Dictionary<string, (string, IReadOnlyDictionary<string, string>)>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('\t');
            if (parts.Length < 2 || !parts[1].StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
            var headers = new Dictionary<string, string>();
            if (parts.Length > 2)
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(parts[2]);
                    foreach (var h in doc.RootElement.EnumerateObject())
                        if (h.Value.ValueKind == System.Text.Json.JsonValueKind.String) headers[h.Name] = h.Value.GetString()!;
                }
                catch (System.Text.Json.JsonException) { }
            }
            result[parts[0]] = (parts[1], headers);
        }
        return result;
    }

    async Task CutAsync(string? video, string? audio, TimeRange? range, CutMode mode, string work, string final, CancellationToken ct)
    {
        // No range: this is a single stream (audio only, or a video with no sound) that only needs repackaging.
        double start = range?.Start ?? 0;
        double end = range?.End ?? 360000;

        if (video is null)
        {
            await Ffmpeg(CutPlanner.AudioArgs(audio!, final, start, end), ct);
            return;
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
        if (audio is null) return;

        var cutAudio = Path.Combine(work, "cut-audio.mka");
        await Ffmpeg(CutPlanner.AudioArgs(audio, cutAudio, from, end), ct);
        await Ffmpeg(CutPlanner.MuxArgs(cutVideo, cutAudio, final), ct);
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
