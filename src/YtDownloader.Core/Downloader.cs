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

/// <summary>Downloads a whole video, or only the section that is wanted, without re-encoding unless asked.</summary>
public sealed class Downloader(ToolPaths tools, HttpClient http)
{
    /// <summary>The fetched video and audio, not joined yet, and the time in the video at which they start.</summary>
    sealed record Streams(string? Video, string? Audio, double Start);

    /// <summary>What to cut a section from.</summary>
    /// <param name="Ends">The time by which the cut may end at the latest, when only a part was fetched. The cuts are then checked, and one that isn't complete is an error.</param>
    /// <param name="Begins">The time at which the files begin, when they begin where the section does and not where the video does.</param>
    sealed record Fetched(string? Video, string? Audio, double? Ends = null, double? Begins = null);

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

    /// <summary>
    /// Names the exact streams of a download, so that kept files are only ever continued with the same
    /// ones. "pieces" sets them apart from what earlier versions kept, which fetched whole streams in order.
    /// </summary>
    static string Describe(DownloadRequest request) =>
        string.Join(' ', Formats(request).Select(s => $"{s.Id}:{s.FileSize}").Prepend(request.Info.Id).Prepend("pieces"));

    static IEnumerable<StreamFormat> Formats(DownloadRequest request) =>
        new[] { request.Quality.Video, request.Quality.Audio }.OfType<StreamFormat>();

    async Task<DownloadResult> RunAsync(DownloadRequest request, WorkFolder work, Action fetched, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        var q = request.Quality;
        var range = request.Range;
        progress?.Report(new DownloadProgress(DownloadStage.Starting));
        Streams streams;
        try
        {
            // A live stream that has ended comes in fragments for some hours and as one file after that.
            // What was kept of the one is no use to the other.
            if (Formats(request).Any(f => f.IsFragmented))
            {
                PieceFile.DeleteAll(work.Streams);
                streams = await FetchFragmentsAsync(request, work, fetched, progress, ct);
            }
            else
            {
                FragmentStream.DeleteAll(work.Streams);
                streams = await FetchAsync(request, work, fetched, progress, ct);
            }
        }
        catch (ToolException ex) when (!ErrorText.HitsEveryVideo(ex) && !PieceFile.AnyStarted(work.Streams) && !FragmentStream.AnyStarted(work.Streams))
        {
            // Nothing came through this way, so yt-dlp gets to try its own.
            work.Clear();
            PieceFile.DeleteAll(work.Streams);
            FragmentStream.DeleteAll(work.Streams);
            await FetchWithYtDlpAsync(request, work.Streams, progress, ct);
            fetched();
            var video = q.Video is null ? null : Find(work.Streams, q.Video.Id);
            var audio = q.Audio is null ? null : Find(work.Streams, q.Audio.Id);
            if (range is not null) progress?.Report(new DownloadProgress(DownloadStage.Cutting, DownloadShare));
            streams = range is null ? new Streams(video, audio, 0) : await CutAsync(new Fetched(video, audio), range, request.Cut, work.FullName, ct);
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

    /// <summary>
    /// Fetches the streams over many connections, continuing what is there already. Of a section, only
    /// the bytes that hold it are fetched.
    /// </summary>
    async Task<Streams> FetchAsync(DownloadRequest request, WorkFolder work, Action fetched, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        var formats = Formats(request).ToList();
        var address = StreamSources.Renewing(c => StreamSources.GetAsync(tools, request.Info.Url, formats.Select(f => f.Id), c));
        string? PathOf(StreamFormat? f) => f is null ? null : Path.Combine(work.Streams, $"{f.Id}.{f.Ext}{PieceFile.Extension}");
        string? video = PathOf(request.Quality.Video), audio = PathOf(request.Quality.Audio);

        if (request.Range is { } range)
        {
            var parts = await Task.WhenAll(formats.Select(f => FindPartAsync(address(f.Id), f, range, ct)));
            await FetchPartsAsync(formats.Select((f, i) => (PathOf(f)!, address(f.Id), parts[i])).ToList(), progress, ct);
            progress?.Report(new DownloadProgress(DownloadStage.Cutting, DownloadShare));
            try
            {
                var cut = await CutAsync(new Fetched(video, audio, Ends: request.Info.Duration ?? range.End), range, request.Cut, work.FullName, ct);
                fetched();
                return cut;
            }
            // The index didn't tell the truth. With the rest of the streams the section is there for certain.
            catch (ToolException ex) when (!ErrorText.HitsEveryVideo(ex)) { work.Clear(); }
        }

        await FetchPartsAsync(formats.Select(f => (PathOf(f)!, address(f.Id), ByteRange.All)).ToList(), progress, ct);
        fetched();
        if (request.Range is null) return new Streams(video, audio, 0);
        progress?.Report(new DownloadProgress(DownloadStage.Cutting, DownloadShare));
        return await CutAsync(new Fetched(video, audio), request.Range, request.Cut, work.FullName, ct);
    }

    /// <summary>
    /// Fetches streams that come as numbered fragments, many at once. Of a section, only the fragments
    /// that hold it are fetched.
    /// </summary>
    async Task<Streams> FetchFragmentsAsync(DownloadRequest request, WorkFolder work, Action fetched, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        var formats = Formats(request).ToList();
        var address = StreamSources.Renewing(c => StreamSources.GetAsync(tools, request.Info.Url, formats.Select(f => f.Id), c));
        var streams = new List<FragmentStream>();
        foreach (var f in formats)
            streams.Add(await FragmentStream.OpenAsync(http, address(f.Id), Path.Combine(work.Streams, $"{f.Id}.{f.Ext}"), async (file, c) => CutPlanner.ParseSpan(await SpanAsync(file, c)), ct));
        try
        {
            // The streams are numbered alike, so the first of them, the picture if there is one, says which fragments are wanted.
            int first = 0, last = streams.Min(s => s.Last);
            double? begins = null, ends = null;
            if (request.Range is { } range)
            {
                // One after the other: in a short section both are the same fragment.
                first = await streams[0].FindAsync(range.Start, ct);
                last = Math.Min(await streams[0].FindAsync(range.End, ct), last);
                begins = (await streams[0].SpanAsync(first, ct)).Start;
                ends = (await streams[0].SpanAsync(last, ct)).End;
            }
            // Sound is cut to where the picture turns out to begin, and its fragments don't begin at quite the same times.
            var runs = streams.Select((s, i) => i == 0 ? (First: first, Last: last) : (First: Math.Max(0, first - 1), Last: Math.Min(s.Last, last + 1))).ToList();
            var wanted = streams.SelectMany((s, i) => Enumerable.Range(runs[i].First, runs[i].Last - runs[i].First + 1).Select(n => (Stream: s, Number: n))).ToList();
            var missing = wanted.Where(w => !w.Stream.Has(w.Number)).OrderBy(w => w.Number).ToList();
            var meter = new ProgressMeter(wanted.Count - missing.Count, wanted.Count, DownloadShare, progress, inSteps: true);
            await Parallel.ForEachAsync(missing, new ParallelOptions { MaxDegreeOfParallelism = FragmentStream.Connections, CancellationToken = ct }, async (w, stop) =>
            {
                await w.Stream.FetchAsync(w.Number, meter.Add, stop);
                meter.Step();
            });

            if (request.Range is not null) progress?.Report(new DownloadProgress(DownloadStage.Cutting, DownloadShare));
            var joined = formats.Select((f, i) => work.PathOf($"joined-{i}.{f.Ext}")).ToList();
            for (int i = 0; i < streams.Count; i++) await streams[i].JoinAsync(runs[i].First, runs[i].Last, joined[i], ct);
            string? video = request.Quality.Video is null ? null : joined[0], audio = request.Quality.Audio is null ? null : joined[^1];
            var cut = request.Range is null ? new Streams(video, audio, 0)
                : await CutAsync(new Fetched(video, audio, ends, begins), request.Range, request.Cut, work.FullName, ct);
            fetched();
            return cut;
        }
        catch (ToolException ex) when (!ErrorText.HitsEveryVideo(ex) && ex is not ConnectionLostException)
        {
            // The fragments don't make up the section after all. They are no use to yt-dlp, which fetches the whole stream.
            FragmentStream.DeleteAll(work.Streams);
            throw;
        }
    }

    /// <summary>Finds the bytes of a stream that hold a section. All of them when that can't be told.</summary>
    async Task<ByteRange> FindPartAsync(AddressSource source, StreamFormat format, TimeRange range, CancellationToken ct)
    {
        StreamAddress? address = null;
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            address = await source(address, ct);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                var probe = await ProcessRunner.RunAsync(tools.Ffprobe, CutPlanner.PlaceProbeArgs(address, !format.HasVideo, range), ct: limit.Token);
                if (probe.ExitCode == 0) return CutPlanner.ParsePlaces(probe.StdOut, range);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        return ByteRange.All;
    }

    async Task FetchPartsAsync(IReadOnlyList<(string Path, AddressSource Address, ByteRange Part)> streams, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        var files = new List<PieceFile>();
        try
        {
            foreach (var s in streams) files.Add(await PieceFile.OpenAsync(http, s.Address, s.Path, ct));
            var counts = files.Select((f, i) => f.Count(streams[i].Part)).ToList();
            var meter = new ProgressMeter(counts.Sum(c => c.Done), counts.Sum(c => c.Total), DownloadShare, progress);
            for (int i = 0; i < files.Count; i++) await files[i].FetchAsync(streams[i].Part, meter.Add, ct);
        }
        finally
        {
            foreach (var f in files) f.Dispose();
        }
    }

    /// <summary>Has yt-dlp download the streams from beginning to end, each as its own file, continuing any that are partly there.</summary>
    async Task FetchWithYtDlpAsync(DownloadRequest request, string folder, IProgress<DownloadProgress>? progress, CancellationToken ct)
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

    /// <summary>Cuts the downloaded streams. A lossless cut can start a little before the time that was asked for.</summary>
    async Task<Streams> CutAsync(Fetched streams, TimeRange range, CutMode mode, string work, CancellationToken ct)
    {
        double from = range.Start;
        bool seek = streams.Begins is null;
        string? cutVideo = null, cutAudio = null;
        if (streams.Video is { } video)
        {
            cutVideo = Path.Combine(work, "cut-video.mkv");
            bool exact = mode == CutMode.Exact;
            // An exact cut counts from where the file begins.
            var inFile = streams.Begins is double begins ? new TimeRange(range.Start - begins, range.End - begins) : range;
            await Ffmpeg(exact ? CutPlanner.ExactVideoArgs(video, cutVideo, inFile) : CutPlanner.LosslessVideoArgs(video, cutVideo, range, seek), ct);
            var span = await SpanAsync(cutVideo, ct);
            // A lossless cut keeps the video's own times, so its "duration" is the time it ends at.
            if (streams.Ends is double ends) CutPlanner.CheckComplete(span, exact ? 0 : range.Start, Math.Min(range.End, ends) - (exact ? range.Start : 0));
            if (!exact) from = CutPlanner.ParseStartTime(span, range.Start);
        }
        if (streams.Audio is { } audio)
        {
            cutAudio = Path.Combine(work, "cut-audio.mka");
            await Ffmpeg(CutPlanner.AudioArgs(audio, cutAudio, from, range.End, seek), ct);
            if (streams.Ends is double ends) CutPlanner.CheckComplete(await SpanAsync(cutAudio, ct), 0, Math.Min(range.End, ends) - from);
        }
        return new Streams(cutVideo, cutAudio, from);
    }

    async Task<string> SpanAsync(string file, CancellationToken ct)
    {
        var probe = await ProcessRunner.RunAsync(tools.Ffprobe, CutPlanner.SpanProbeArgs(file), ct: ct);
        return probe.ExitCode == 0 ? probe.StdOut : throw new ToolException(ProcessRunner.LastErrorLine(probe.StdErr));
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

    async Task Ffmpeg(string[] args, CancellationToken ct)
    {
        var result = await ProcessRunner.RunAsync(tools.Ffmpeg, args, ct: ct);
        if (result.ExitCode != 0) throw new ToolException(ProcessRunner.LastErrorLine(result.StdErr));
    }

    static string Find(string directory, string baseName) =>
        Directory.GetFiles(directory).FirstOrDefault(f => Path.GetFileNameWithoutExtension(f) == baseName && !f.EndsWith(".part") && !f.EndsWith(".ytdl"))
        ?? throw new ToolException("The download finished but its file is missing.");
}
