using System.Diagnostics;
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
/// keeps it as numbered pieces of a few seconds, so this fetches only the pieces that are needed.
/// </summary>
public sealed class LiveSectionDownloader(ToolPaths tools, HttpClient http)
{
    const int Parallel = 6;

    public async Task<DownloadResult> RunAsync(string url, string title, QualityPreference quality, AiredRange aired, string outputDirectory,
        IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
    {
        await using var work = await WorkFolder.CreateAsync(outputDirectory);
        progress?.Report(new DownloadProgress(DownloadStage.Starting));
        string[] fromStart = ["--live-from-start"];
        var info = (await new YtDlpClient(tools).ProbeAsync(url, ct: ct, extraArgs: fromStart)).Video;
        if (info?.Live != LiveState.IsLive)
            throw new ToolException("This stream has ended. Load its link again to get a section of the finished video.");
        var option = QualityCatalog.Resolve(QualityCatalog.Build(info), quality);
        var ids = new[] { option.Video?.Id, option.Audio?.Id }.OfType<string>().ToList();
        var sources = await StreamSources.GetAsync(tools, url, ids, ct, fromStart);

        // Both streams use the same numbering, so one set of numbers keeps them in step.
        Head? head = null;
        foreach (var id in ids)
        {
            if (!sources.TryGetValue(id, out var s)) throw new ToolException("The stream's address wasn't returned.");
            var h = await ReadHeadAsync(s.Url, s.Headers, ct);
            if (head is null || h.Number < head.Number) head = h;
        }
        var (first, last) = Pieces(head!, DateTimeOffset.UtcNow, aired);

        int total = (last - first + 1) * ids.Count, done = 0;
        long bytes = 0;
        var clock = Stopwatch.StartNew();
        var files = new List<string>();
        foreach (var id in ids)
        {
            var file = work.PathOf($"{id}.mp4");
            files.Add(file);
            await using var output = File.Create(file);
            var (address, headers) = sources[id];
            for (int at = first; at <= last; at += Parallel)
            {
                var batch = Enumerable.Range(at, Math.Min(Parallel, last - at + 1))
                    .Select(n => FetchAsync(PieceUrl(address, n), headers, ct)).ToList();
                foreach (var piece in await Task.WhenAll(batch))
                {
                    await output.WriteAsync(piece, ct);
                    bytes += piece.Length;
                    done++;
                }
                double elapsed = clock.Elapsed.TotalSeconds;
                progress?.Report(new DownloadProgress(DownloadStage.Downloading, done * 0.95 / total, bytes / Math.Max(0.1, elapsed),
                    TimeSpan.FromSeconds(elapsed / done * (total - done))));
            }
        }

        progress?.Report(new DownloadProgress(DownloadStage.Cutting, 0.95));
        string clockText = $"[{aired.From.LocalDateTime:HH.mm.ss}-{aired.To.LocalDateTime:HH.mm.ss}]";
        var built = work.PathOf("finished." + option.Container);
        var labels = FileLabels.For(info) with { Title = $"{title} [{aired.From.LocalDateTime:yyyy-MM-dd HH:mm:ss}-{aired.To.LocalDateTime:HH:mm:ss}]", Chapters = [] };
        var inputs = files.Select((f, i) => new FinishInput(f, i == 0 && option.Video is not null ? "v:0" : "a:0")).ToList();
        var note = await new Finisher(tools).RunAsync(inputs, labels, info.Thumbnail, work.FullName, built, ct);
        var final = FileNames.Publish(outputDirectory, $"{FileNames.Build(title, null)} {clockText}", built);
        progress?.Report(new DownloadProgress(DownloadStage.Done, 1));
        return new DownloadResult(final, note);
    }

    /// <summary>The newest piece of a stream: its number, and the stream time in seconds at which it begins.</summary>
    public sealed record Head(int Number, double Time)
    {
        public double PieceLength => Number > 0 && Time > 0 ? Time / Number : 5;
    }

    /// <summary>
    /// Works out which numbered pieces cover a stretch of clock time, with one to spare at the start
    /// because a stream runs a few seconds behind the clock.
    /// </summary>
    public static (int First, int Last) Pieces(Head head, DateTimeOffset now, AiredRange aired)
    {
        int Number(DateTimeOffset t) => head.Number - (int)Math.Floor((now - t).TotalSeconds / head.PieceLength);
        if (Number(aired.To) < 0) throw new ToolException("The stream hadn't started yet at that time.");
        int first = Math.Max(0, Number(aired.From) - 1);
        int last = Math.Min(head.Number, Number(aired.To));
        if (last < first) throw new ToolException("That part of the stream hasn't aired yet.");
        return (first, last);
    }

    public static string PieceUrl(string address, int number) =>
        address.Contains('?') ? $"{address}&sq={number}" : $"{address.TrimEnd('/')}/sq/{number}";

    internal async Task<Head> ReadHeadAsync(string address, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        try
        {
            using var request = Request(address, headers);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            double? Value(string name) => response.Headers.TryGetValues(name, out var v)
                && double.TryParse(v.First(), CultureInfo.InvariantCulture, out var n) ? n : null;
            if (Value("X-Head-Seqnum") is double number)
                return new Head((int)number, (Value("X-Head-Time-Millis") ?? 0) / 1000);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested)) { } // No connection, or no answer in time.
        throw new ToolException("YouTube didn't say how far back this stream goes. Try again.");
    }

    async Task<byte[]> FetchAsync(string address, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var request = Request(address, headers);
                using var response = await http.SendAsync(request, ct);
                response.EnsureSuccessStatusCode();
                var data = await response.Content.ReadAsByteArrayAsync(ct);
                if (data.Length > 0) return data;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is TaskCanceledException && !ct.IsCancellationRequested)) { }
            if (attempt == 4) throw new ToolException("Part of that section isn't available. Streams go back at most 120 hours, some less.");
            await Task.Delay(attempt * 1000, ct);
        }
    }

    static HttpRequestMessage Request(string address, IReadOnlyDictionary<string, string> headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, address);
        // No Accept-Encoding: the pieces are used byte for byte.
        foreach (var h in headers.Where(h => !h.Key.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)))
            request.Headers.TryAddWithoutValidation(h.Key, h.Value);
        return request;
    }
}
