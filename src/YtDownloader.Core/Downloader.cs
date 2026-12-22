using System.Text;
using System.Text.Json;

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
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(info);
        if (info.Live == LiveState.IsLive) throw new ToolException("This stream is live right now. Load its own link to record it.");
        if (info.Live == LiveState.Upcoming) throw new ToolException("This stream hasn't started yet.");
        var quality = QualityCatalog.Resolve(QualityCatalog.Build(info), job.Quality);
        var range = job.Range is null ? null : TimeRange.Create(job.Range.Start, job.Range.End, info.Duration);
        var subtitles = SubtitleTrack.Find(info, job.Subtitles);
        return (new DownloadRequest(info, quality, range, job.Cut, job.Folder, subtitles),
            subtitles is null && job.Subtitles is not null ? "this video has no subtitles" : null);
    }

    /// <summary>The streams to fetch: the picture, the sound, or both.</summary>
    internal IEnumerable<StreamFormat> Formats => new[] { Quality.Video, Quality.Audio }.OfType<StreamFormat>();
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
    public async Task<ProbeResult> ProbeAsync(string url, bool wholePlaylist = false, string[]? extraArgs = null, CancellationToken ct = default)
    {
        string[] args =
        [
            .. tools.YtDlpBase, "--no-warnings", "--encoding", "utf-8",
            "--flat-playlist", wholePlaylist ? "--yes-playlist" : "--no-playlist", .. extraArgs ?? [], "-J", url,
        ];
        var result = await YtDlpRunner.RunAsync(tools, args, ct: ct).ConfigureAwait(false);
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StdOut))
            throw new ToolException(ProcessRunner.LastErrorLine(result.StdErr));
        return YtDlpJson.Parse(result.StdOut);
    }
}

/// <summary>Downloads a whole video, or only the section that is wanted, without re-encoding unless asked.</summary>
public sealed class Downloader(ToolPaths tools, HttpClient http)
{
    const double DownloadShare = DownloadProgress.DownloadShare;

    /// <summary>One picture is re-encoded at a time: that takes the whole processor and a lot of memory.</summary>
    static readonly SemaphoreSlim Reencoding = new(1, 1);

    /// <summary>How long to wait after a first failure, when not as long as usual.</summary>
    internal TimeSpan? Pause { get; init; }

    /// <summary>The fetched video and audio, not joined yet, and the time in the video at which they start.</summary>
    sealed record Streams(string? Video, string? Audio, double Start);

    /// <summary>What to cut a section from.</summary>
    /// <param name="Ends">The time by which the cut may end at the latest, when only a part was fetched. The cuts are then checked, and one that isn't complete is an error.</param>
    /// <param name="Begins">The time at which the files begin, when they begin where the section does and not where the video does.</param>
    sealed record Fetched(string? Video, string? Audio, double? Ends = null, double? Begins = null);

    /// <summary>Runs the download and returns the finished file.</summary>
    /// <param name="partial">Where to continue from. It is updated when the download stops or fails before it is done.</param>
    public async Task<DownloadResult> RunAsync(DownloadRequest request, IProgress<DownloadProgress>? progress = null, PartialDownload? partial = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var contents = Describe(request);
        var work = await WorkFolder.CreateAsync(request.OutputDirectory, partial?.Folder, contents).ConfigureAwait(false);
        await using (work.ConfigureAwait(false))
        {
            if (partial is not null) partial.Folder = null;
            bool fetched = false;
            try
            {
                return await RunAsync(request, work, () => fetched = true, progress, ct).ConfigureAwait(false);
            }
            catch (Exception) when (partial is not null && (ct.IsCancellationRequested ? partial.KeepWhenStopped : !fetched))
            {
                // After a failure with everything fetched, the streams themselves may be what is wrong, so those aren't kept.
                partial.Folder = await work.SetAsideAsync(contents).ConfigureAwait(false);
                throw;
            }
        }
    }

    /// <summary>
    /// Names the exact streams of a download, so that kept files are only ever continued with the same
    /// ones. "pieces" sets them apart from what earlier versions kept, which fetched whole streams in order.
    /// </summary>
    static string Describe(DownloadRequest request) =>
        string.Join(' ', request.Formats.Select(s => $"{s.Id}:{s.FileSize}").Prepend(request.Info.Id).Prepend("pieces"));

    async Task<DownloadResult> RunAsync(DownloadRequest request, WorkFolder work, Action fetched, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        // The section as it is cut. The one that was asked for names the file.
        var range = request.Range is { } asked ? CutPlanner.ToTheEnd(asked, request.Info.Duration) : null;
        progress?.Report(new DownloadProgress(DownloadStage.Starting));
        // The cover and the subtitles come in while the streams do. They have a folder of their own, which starting over leaves alone.
        var extras = Directory.CreateDirectory(work.PathOf("extras")).FullName;
        var finisher = new Finisher(tools);
        using var stopExtras = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var coverComing = request.Info.Thumbnail is { } thumbnail ? finisher.FetchCoverAsync(thumbnail, extras, stopExtras.Token) : null;
        var subtitlesComing = request.Subtitles is { } track ? FetchSubtitlesAsync(request.Info.Url, track, extras, stopExtras.Token) : null;
        try
        {
            return await RunAsync(request, range, work, fetched, finisher, coverComing, subtitlesComing, progress, ct).ConfigureAwait(false);
        }
        finally
        {
            // Their programs have to be gone before the folder is.
            await stopExtras.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(coverComing ?? Task.CompletedTask, subtitlesComing ?? Task.CompletedTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            try { Directory.Delete(extras, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // It goes with the rest of the work folder.
        }
    }

    async Task<DownloadResult> RunAsync(DownloadRequest request, TimeRange? range, WorkFolder work, Action fetched, Finisher finisher,
        Task<string?>? coverComing, Task<(string? File, string? Note)>? subtitlesComing, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        var q = request.Quality;
        Streams streams;
        try
        {
            // A live stream that has ended comes in fragments for some hours and as one file after that.
            streams = request.Formats.Any(f => f.IsFragmented)
                ? await FetchFragmentsAsync(request, range, work, fetched, progress, ct).ConfigureAwait(false)
                : await FetchAsync(request, range, work, fetched, progress, ct).ConfigureAwait(false);
        }
        catch (ToolException ex) when (!ErrorText.HitsEveryVideo(ex) && !PieceFile.AnyStarted(work.Streams) && !FragmentStream.AnyStarted(work.Streams))
        {
            // Nothing came through this way, so yt-dlp gets to try its own.
            work.Clear();
            PieceFile.DeleteAll(work.Streams);
            FragmentStream.DeleteAll(work.Streams);
            await FetchWithYtDlpAsync(request, work.Streams, progress, ct).ConfigureAwait(false);
            fetched();
            var video = q.Video is null ? null : Find(work.Streams, q.Video.Id);
            var audio = q.Audio is null ? null : Find(work.Streams, q.Audio.Id);
            if (range is not null) progress?.Report(new DownloadProgress(DownloadStage.Cutting, DownloadShare));
            streams = range is null ? new Streams(video, audio, 0) : await CutAsync(new Fetched(video, audio), range, request.Cut, work.FullName, ct).ConfigureAwait(false);
        }

        string? subtitles = null, subtitleNote = null;
        progress?.Report(new DownloadProgress(q.IsMp3 ? DownloadStage.Converting : DownloadStage.Finishing, 0.98));
        if (subtitlesComing is not null)
        {
            (var asSent, subtitleNote) = await subtitlesComing.ConfigureAwait(false);
            if (asSent is not null)
                (subtitles, subtitleNote) = await CutSubtitlesAsync(asSent, request.Subtitles!, streams.Start, range?.End ?? double.MaxValue, work.FullName, ct).ConfigureAwait(false);
        }

        var built = work.PathOf("finished." + q.Container);
        var inputs = new List<FinishInput>();
        if (streams.Video is not null) inputs.Add(new FinishInput(streams.Video, "v:0"));
        if (streams.Audio is not null) inputs.Add(new FinishInput(streams.Audio, "a:0"));
        var labelNote = await finisher.RunAsync(inputs, FileLabels.For(request.Info, request.Range, streams.Start), coverComing, work.FullName, built, ct).ConfigureAwait(false);

        // Only finished files reach the save folder, and the subtitles get the video's name.
        var final = FileNames.Publish(request.OutputDirectory, FileNames.Build(request.Info.Title, request.Range), built, subtitles);
        progress?.Report(new DownloadProgress(DownloadStage.Done, 1));
        var notes = new[] { subtitleNote, labelNote }.OfType<string>().ToList();
        return new DownloadResult(final, notes.Count == 0 ? null : string.Join(", and ", notes));
    }

    /// <summary>
    /// Where each stream can be read. The addresses that came with the video are used while they
    /// work, which saves asking yt-dlp, and YouTube, for them again.
    /// </summary>
    Func<string, AddressSource> AddressesOf(DownloadRequest request)
    {
        var ids = request.Formats.Select(f => f.Id).ToList();
        return StreamSources.Renewing(c => StreamSources.GetAsync(tools, request.Info.Url, ids, c), StreamSources.Usable(request.Info.Addresses, ids));
    }

    /// <summary>
    /// Fetches the streams over many connections, continuing what is there already. Of a section, only
    /// the bytes that hold it are fetched.
    /// </summary>
    async Task<Streams> FetchAsync(DownloadRequest request, TimeRange? range, WorkFolder work, Action fetched, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        // What was kept of a stream in fragments is no use for one that is a single file.
        FragmentStream.DeleteAll(work.Streams);
        var formats = request.Formats.ToList();
        var address = AddressesOf(request);
        string? PathOf(StreamFormat? f) => f is null ? null : Path.Combine(work.Streams, $"{f.Id}.{f.Ext}{PieceFile.Extension}");
        string? video = PathOf(request.Quality.Video), audio = PathOf(request.Quality.Audio);

        try
        {
            if (range is not null)
            {
                await FetchPartsAsync(formats.Select(f => (PathOf(f)!, address(f.Id), FindPartAsync(address(f.Id), f, range, ct))).ToList(), progress, ct).ConfigureAwait(false);
                progress?.Report(new DownloadProgress(DownloadStage.Cutting, DownloadShare));
                try
                {
                    var cut = await CutAsync(new Fetched(video, audio, Ends: request.Info.Duration ?? range.End), range, request.Cut, work.FullName, ct).ConfigureAwait(false);
                    fetched();
                    return cut;
                }
                // The index didn't tell the truth. With the rest of the streams the section is there for certain.
                catch (ToolException ex) when (!ErrorText.HitsEveryVideo(ex)) { work.Clear(); }
            }

            await FetchPartsAsync(formats.Select(f => (PathOf(f)!, address(f.Id), Task.FromResult(ByteRange.All))).ToList(), progress, ct).ConfigureAwait(false);
        }
        catch (StreamChangedException)
        {
            // What was fetched before belongs to another version of the video.
            PieceFile.DeleteAll(work.Streams);
            throw;
        }
        fetched();
        if (range is null) return new Streams(video, audio, 0);
        progress?.Report(new DownloadProgress(DownloadStage.Cutting, DownloadShare));
        return await CutAsync(new Fetched(video, audio), range, request.Cut, work.FullName, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches streams that come as numbered fragments, many at once. Of a section, only the fragments
    /// that hold it are fetched.
    /// </summary>
    async Task<Streams> FetchFragmentsAsync(DownloadRequest request, TimeRange? range, WorkFolder work, Action fetched, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        // What was kept of a stream that is a single file is no use for one in fragments.
        PieceFile.DeleteAll(work.Streams);
        var formats = request.Formats.ToList();
        var address = AddressesOf(request);
        var streams = await Task.WhenAll(formats.Select(f => FragmentStream.OpenAsync(http, address(f.Id), Path.Combine(work.Streams, $"{f.Id}.{f.Ext}"),
            FragmentSpanAsync, ct, Pause))).ConfigureAwait(false);
        try
        {
            // The streams are numbered alike, so the first of them, the picture if there is one, says which fragments are wanted.
            int first = 0, last = streams.Min(s => s.Last);
            double? begins = null, ends = null;
            if (range is not null)
            {
                var found = await Task.WhenAll(streams[0].FindAsync(range.Start, ct), streams[0].FindAsync(range.End, ct)).ConfigureAwait(false);
                (first, last) = (found[0], Math.Min(found[1], last));
                begins = (await streams[0].SpanAsync(first, ct).ConfigureAwait(false)).Start;
                ends = (await streams[0].SpanAsync(last, ct).ConfigureAwait(false)).End;
            }
            // Sound is cut to where the picture turns out to begin, and its fragments don't begin at quite the same times.
            var runs = streams.Select((s, i) => i == 0 ? (First: first, Last: last) : (First: Math.Max(0, first - 1), Last: Math.Min(s.Last, last + 1))).ToList();
            var wanted = streams.SelectMany((s, i) => Enumerable.Range(runs[i].First, runs[i].Last - runs[i].First + 1).Select(n => (Stream: s, Number: n))).ToList();
            var missing = wanted.Where(w => !w.Stream.Has(w.Number)).OrderBy(w => w.Number).ToList();
            var meter = new ProgressMeter(wanted.Count - missing.Count, wanted.Count, DownloadShare, progress, inSteps: true);
            await Parallel.ForEachAsync(missing, new ParallelOptions { MaxDegreeOfParallelism = FragmentStream.Connections, CancellationToken = ct }, async (w, stop) =>
            {
                await w.Stream.FetchAsync(w.Number, meter.Add, stop).ConfigureAwait(false);
                meter.Step();
            }).ConfigureAwait(false);

            if (range is not null) progress?.Report(new DownloadProgress(DownloadStage.Cutting, DownloadShare));
            var joined = formats.Select((f, i) => work.PathOf($"joined-{i}.{f.Ext}")).ToList();
            await Task.WhenAll(streams.Select((s, i) => s.JoinAsync(runs[i].First, runs[i].Last, joined[i], ct))).ConfigureAwait(false);
            string? video = request.Quality.Video is null ? null : joined[0], audio = request.Quality.Audio is null ? null : joined[^1];
            var cut = range is null ? new Streams(video, audio, 0)
                : await CutAsync(new Fetched(video, audio, ends, begins), range, request.Cut, work.FullName, ct).ConfigureAwait(false);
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
            // The second time with a new address: the first may have stopped working.
            address = await source(address, ct).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                var probes = await Task.WhenAll(CutPlanner.PlacesToFind(!format.HasVideo, range).Select(time =>
                    ProcessRunner.RunAsync(tools.Ffprobe, CutPlanner.PlaceProbeArgs(address, !format.HasVideo, time), ct: limit.Token))).ConfigureAwait(false);
                if (probes.All(p => p.ExitCode == 0)) return CutPlanner.ParsePlaces(string.Concat(probes.Select(p => p.StdOut)), range);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        return ByteRange.All;
    }

    /// <summary>Fetches a part of each stream. Which part may still be looked up meanwhile: the first piece is needed in any case.</summary>
    async Task FetchPartsAsync(IReadOnlyList<(string Path, AddressSource Address, Task<ByteRange> Part)> streams, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        var opening = streams.Select(s => PieceFile.OpenAsync(http, s.Address, s.Path, ct, Pause)).ToList();
        try
        {
            var files = await Task.WhenAll(opening).ConfigureAwait(false);
            var parts = await Task.WhenAll(streams.Select(s => s.Part)).ConfigureAwait(false);
            var counts = files.Select((f, i) => f.Count(parts[i])).ToList();
            var meter = new ProgressMeter(counts.Sum(c => c.Done), counts.Sum(c => c.Total), DownloadShare, progress);
            await PieceFile.FetchAllAsync(files.Select((f, i) => (f, parts[i])), meter.Add, ct).ConfigureAwait(false);
        }
        finally
        {
            // All of them have ended by now. One that opened has to be closed even if another one didn't.
            foreach (var o in opening.Where(o => o.IsCompletedSuccessfully)) (await o.ConfigureAwait(false)).Dispose();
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
            "-N", "4", "-f", string.Join(',', request.Formats.Select(f => f.Id)),
            // The folder goes in separately: inside the name, a "%(" in it would be read as a placeholder.
            "-P", folder, "-o", "%(format_id)s.%(ext)s", request.Info.Url,
        ];

        long expected = (q.Video?.FileSize ?? 0) + (q.Audio?.FileSize ?? 0);
        // Streams that were finished before a pause aren't reported again.
        long finishedFiles = Directory.GetFiles(folder).Where(f => !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase)).Sum(f => new FileInfo(f).Length);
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
        }, ct).ConfigureAwait(false);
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
            if (exact) await EncodeAsync(CutPlanner.ExactVideoArgs(video, cutVideo, inFile), ct).ConfigureAwait(false);
            else await Ffmpeg(CutPlanner.LosslessVideoArgs(video, cutVideo, range, seek), ct).ConfigureAwait(false);
            var span = await SpanAsync(cutVideo, ct).ConfigureAwait(false);
            // A lossless cut keeps the video's own times, so its "duration" is the time it ends at.
            if (streams.Ends is double ends) CutPlanner.CheckComplete(span, exact ? 0 : range.Start, Math.Min(range.End, ends) - (exact ? range.Start : 0));
            if (!exact) from = CutPlanner.ParseStartTime(span, range.Start);
        }
        if (streams.Audio is { } audio)
        {
            cutAudio = Path.Combine(work, "cut-audio.mka");
            await Ffmpeg(CutPlanner.AudioArgs(audio, cutAudio, from, range.End, seek), ct).ConfigureAwait(false);
            if (streams.Ends is double ends) CutPlanner.CheckComplete(await SpanAsync(cutAudio, ct).ConfigureAwait(false), 0, Math.Min(range.End, ends) - from);
        }
        return new Streams(cutVideo, cutAudio, from);
    }

    /// <summary>The times at which a fragment starts and ends.</summary>
    async Task<(double Start, double End)> FragmentSpanAsync(string file, CancellationToken ct) => Path.GetFileName(file).Contains(".webm.", StringComparison.OrdinalIgnoreCase)
        ? CutPlanner.ParsePackets(await ProbeAsync(CutPlanner.PacketProbeArgs(file), ct).ConfigureAwait(false))
        : CutPlanner.ParseSpan(await SpanAsync(file, ct).ConfigureAwait(false));

    Task<string> SpanAsync(string file, CancellationToken ct) => ProbeAsync(CutPlanner.SpanProbeArgs(file), ct);

    async Task<string> ProbeAsync(string[] args, CancellationToken ct)
    {
        var probe = await ProcessRunner.RunAsync(tools.Ffprobe, args, ct: ct).ConfigureAwait(false);
        return probe.ExitCode == 0 ? probe.StdOut : throw new ToolException(ProcessRunner.LastErrorLine(probe.StdErr));
    }

    /// <summary>
    /// Fetches subtitles in YouTube's own format. Subtitles are never a reason to lose a download, so
    /// what goes wrong comes back as a note.
    /// </summary>
    async Task<(string? File, string? Note)> FetchSubtitlesAsync(string url, SubtitleTrack track, string folder, CancellationToken ct)
    {
        const int Attempts = 3;
        for (int attempt = 1; ; attempt++)
        {
            ProcessResult result;
            try { result = await YtDlpRunner.RunAsync(tools, Subtitles.Args(tools, url, track, folder), ct: ct).ConfigureAwait(false); }
            // Lending yt-dlp the cookies file can fail too, when another program is writing it.
            catch (Exception ex) when (ex is ToolException or IOException or UnauthorizedAccessException) { return (null, "subtitles couldn't be fetched"); }
            if (Directory.GetFiles(folder, "subs.*json3").FirstOrDefault() is { } file) return (file, null);
            bool tooMany = result.StdErr.Contains("429", StringComparison.Ordinal);
            if (attempt == Attempts || !tooMany) return (null, tooMany ? "YouTube refused the subtitles for now" : "subtitles couldn't be fetched");
            // YouTube limits subtitle requests; a short wait is often enough.
            await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct).ConfigureAwait(false);
        }
    }

    /// <summary>Makes an .srt in the work folder, timed to match the video.</summary>
    static async Task<(string? File, string? Note)> CutSubtitlesAsync(string file, SubtitleTrack track, double from, double to, string work, CancellationToken ct)
    {
        try
        {
            var cues = Subtitles.Cut(Subtitles.Parse(await File.ReadAllTextAsync(file, ct).ConfigureAwait(false)), from, to, track.Automatic);
            if (cues.Count == 0) return (null, "no subtitles in this part");
            var srt = Path.Combine(work, "finished.srt");
            await File.WriteAllTextAsync(srt, Subtitles.ToSrt(cues), new UTF8Encoding(true), ct).ConfigureAwait(false);
            return (srt, null);
        }
        catch (JsonException)
        {
            return (null, "subtitles couldn't be read");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, "subtitles couldn't be saved");
        }
    }

    async Task EncodeAsync(string[] args, CancellationToken ct)
    {
        await Reencoding.WaitAsync(ct).ConfigureAwait(false);
        try { await Ffmpeg(args, ct).ConfigureAwait(false); }
        finally { Reencoding.Release(); }
    }

    async Task Ffmpeg(string[] args, CancellationToken ct)
    {
        var result = await ProcessRunner.RunAsync(tools.Ffmpeg, args, ct: ct).ConfigureAwait(false);
        if (result.ExitCode != 0) throw new ToolException(ProcessRunner.LastErrorLine(result.StdErr));
    }

    /// <summary>Finds the finished file yt-dlp saved for a stream.</summary>
    static string Find(string directory, string baseName) =>
        Directory.GetFiles(directory).FirstOrDefault(f => Path.GetFileNameWithoutExtension(f) == baseName
            && !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase))
        ?? throw new ToolException("The download finished but its file is missing.");
}
