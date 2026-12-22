using System.Globalization;

namespace YtDownloader.Core;

/// <summary>A stretch of a live stream by the clock, so it stays the same stretch while waiting in the queue.</summary>
public sealed record AiredRange(DateTimeOffset From, DateTimeOffset To)
{
    public const int MaxHours = 120;

    /// <summary>Reads "how long ago" boxes. The problem says what to correct, or is null.</summary>
    public static (AiredRange? Range, string? Problem) Read(string? fromText, string? toText, DateTimeOffset now)
    {
        if (!Timecode.TryParse(fromText, out var from) || !Timecode.TryParse(toText, out var to) || from - to < 1)
            return (null, "Enter how long ago the part started and ended, like 0:05:00 and 0:02:00. The first must be longer ago.");
        if (from > MaxHours * 3600) return (null, $"YouTube keeps at most the last {MaxHours} hours of a stream.");
        return (new AiredRange(now.AddSeconds(-from), now.AddSeconds(-to)), null);
    }
}

/// <summary>
/// Saves a part of a live stream that already aired. yt-dlp can't cut a live stream, but YouTube
/// keeps it as numbered pieces of a few seconds, so this fetches only the pieces that are needed,
/// many at once.
/// </summary>
public sealed class LiveSectionDownloader(ToolPaths tools, HttpClient http)
{
    public async Task<DownloadResult> RunAsync(string url, string title, QualityPreference quality, AiredRange aired, string outputDirectory,
        IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(aired);
        var work = await WorkFolder.CreateAsync(outputDirectory).ConfigureAwait(false);
        await using (work.ConfigureAwait(false))
        {
            progress?.Report(new DownloadProgress(DownloadStage.Starting));
            string[] fromStart = ["--live-from-start"];
            var info = (await new YtDlpClient(tools).ProbeAsync(url, extraArgs: fromStart, ct: ct).ConfigureAwait(false)).Video;
            if (info?.Live != LiveState.IsLive)
                throw new ToolException("This stream has ended. Load its link again to get a section of the finished video.");
            var option = QualityCatalog.Resolve(QualityCatalog.Build(info), quality);
            var formats = new[] { option.Video, option.Audio }.OfType<StreamFormat>().ToList();
            var ids = formats.Select(f => f.Id).ToList();
            var address = StreamSources.Renewing(c => StreamSources.GetAsync(tools, url, ids, c, fromStart), StreamSources.Usable(info.Addresses, ids));

            // Both streams use the same numbering, so one set of numbers keeps them in step.
            Head? head = null;
            foreach (var id in ids)
            {
                var source = await address(id)(null, ct).ConfigureAwait(false);
                var h = await ReadHeadAsync(source.Url, source.Headers, ct).ConfigureAwait(false);
                if (head is null || h.Number < head.Number) head = h;
            }
            var (first, last) = Pieces(head!, DateTimeOffset.UtcNow, aired);
            var files = formats.Select(f => work.PathOf($"{f.Id}.{f.Ext}")).ToList();
            await FetchAsync(ids.Select((id, i) => (address(id), files[i])).ToList(), first, last, progress, ct).ConfigureAwait(false);

            progress?.Report(new DownloadProgress(DownloadStage.Cutting, DownloadProgress.DownloadShare));
            string clockText = string.Create(CultureInfo.InvariantCulture, $"[{aired.From.LocalDateTime:HH.mm.ss}-{aired.To.LocalDateTime:HH.mm.ss}]");
            var built = work.PathOf("finished." + option.Container);
            var labels = FileLabels.For(info) with
            {
                Title = string.Create(CultureInfo.InvariantCulture, $"{title} [{aired.From.LocalDateTime:yyyy-MM-dd HH:mm:ss}-{aired.To.LocalDateTime:HH:mm:ss}]"),
                Chapters = [],
            };
            var inputs = files.Select((f, i) => new FinishInput(f, i == 0 && option.Video is not null ? "v:0" : "a:0")).ToList();
            var note = await new Finisher(tools).RunAsync(inputs, labels, info.Thumbnail, work.FullName, built, ct).ConfigureAwait(false);
            var final = FileNames.Publish(outputDirectory, $"{FileNames.Build(title, null)} {clockText}", built);
            progress?.Report(new DownloadProgress(DownloadStage.Done, 1));
            return new DownloadResult(final, note);
        }
    }

    /// <summary>
    /// Fetches the same run of numbered pieces of each stream, many at once, and joins each stream's
    /// pieces into the file given for it.
    /// </summary>
    internal async Task FetchAsync(IReadOnlyList<(AddressSource Address, string File)> streams, int first, int last,
        IProgress<DownloadProgress>? progress, CancellationToken ct, TimeSpan? pause = null)
    {
        var fragments = streams.Select(s => FragmentStream.Known(http, s.Address, s.File, last, pause)).ToList();
        // In order of time, so that what is fetched first is what the file begins with.
        var wanted = Enumerable.Range(first, last - first + 1).SelectMany(n => fragments.Select(f => (Stream: f, Number: n))).ToList();
        var meter = new ProgressMeter(0, wanted.Count, DownloadProgress.DownloadShare, progress, inSteps: true);
        try
        {
            await Parallel.ForEachAsync(wanted, new ParallelOptions { MaxDegreeOfParallelism = FragmentStream.Connections, CancellationToken = ct }, async (w, stop) =>
            {
                await w.Stream.FetchAsync(w.Number, meter.Add, stop).ConfigureAwait(false);
                meter.Step();
            }).ConfigureAwait(false);
        }
        catch (ToolException ex) when (ex is not ConnectionLostException && !ErrorText.HitsEveryVideo(ex))
        {
            throw new ToolException($"Part of that section isn't available. Streams go back at most {AiredRange.MaxHours} hours, some less.");
        }
        for (int i = 0; i < fragments.Count; i++) await fragments[i].JoinAsync(first, last, streams[i].File, ct).ConfigureAwait(false);
    }

    /// <summary>The newest piece of a stream: its number, and the stream time in seconds at which it begins.</summary>
    public sealed record Head(int Number, double Time)
    {
        public double PieceLength => Number > 0 && Time > 0 ? Time / Number : 5;

        /// <summary>Reads it from the headers that come with every piece of a stream. Null when they are missing.</summary>
        public static Head? Read(HttpResponseMessage response)
        {
            ArgumentNullException.ThrowIfNull(response);
            double? Value(string name) => response.Headers.TryGetValues(name, out var v)
                && double.TryParse(v.First(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : null;
            return Value("X-Head-Seqnum") is double number && number is >= 0 and <= int.MaxValue
                ? new Head((int)number, (Value("X-Head-Time-Millis") ?? 0) / 1000)
                : null;
        }
    }

    /// <summary>
    /// Works out which numbered pieces cover a stretch of clock time, with one to spare at the start
    /// because a stream runs a few seconds behind the clock.
    /// </summary>
    public static (int First, int Last) Pieces(Head head, DateTimeOffset now, AiredRange aired)
    {
        ArgumentNullException.ThrowIfNull(head);
        ArgumentNullException.ThrowIfNull(aired);
        int Number(DateTimeOffset t) => head.Number - (int)Math.Floor((now - t).TotalSeconds / head.PieceLength);
        if (Number(aired.To) < 0) throw new ToolException("The stream hadn't started yet at that time.");
        int first = Math.Max(0, Number(aired.From) - 1);
        int last = Math.Min(head.Number, Number(aired.To));
        if (last < first) throw new ToolException("That part of the stream hasn't aired yet.");
        return (first, last);
    }

    public static string PieceUrl(string address, int number)
    {
        ArgumentNullException.ThrowIfNull(address);
        return address.Contains('?', StringComparison.Ordinal)
            ? string.Create(CultureInfo.InvariantCulture, $"{address}&sq={number}")
            : string.Create(CultureInfo.InvariantCulture, $"{address.TrimEnd('/')}/sq/{number}");
    }

    internal async Task<Head> ReadHeadAsync(string address, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        try
        {
            using var request = StreamSources.Request(address, headers);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (Head.Read(response) is { } head) return head;
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested)) { } // No connection, or no answer in time.
        throw new ToolException("YouTube didn't say how far back this stream goes. Try again.");
    }
}
