using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;

namespace YtDownloader.Core;

/// <summary>
/// A stream that YouTube keeps as numbered fragments of a few seconds each, as it does while a
/// stream is live and for some hours after it has ended. Every fragment is a small file of its own
/// that knows which time it holds, so any run of them, joined, can be cut and played.
///
/// Measured: a fragment takes over a second to arrive, however small it is, so speed comes from
/// asking for many at once. 16 at a time brought 12 a second, 32 brought 25 and 64 brought 45.
/// Fragments that somebody else asked for lately come in at once. Then as many connections ask for
/// hundreds a second, which YouTube refuses for a while, so there is a limit to that too.
/// </summary>
public sealed partial class FragmentStream
{
    public const int Connections = 64;
    /// <summary>How many fragments a second are asked for at most, by all downloads together. 80 a second still went well.</summary>
    const int PerSecond = 60;
    static readonly Lock Pacing = new();
    static long s_nextTurn;
    const int BufferSize = 128 << 10;
    /// <summary>How often a fragment that YouTube says it doesn't have is asked for.</summary>
    const int MissingTries = 3;

    readonly HttpClient _http;
    readonly AddressSource _address;
    readonly string _path;
    readonly TimeSpan _pause;
    readonly Func<string, CancellationToken, Task<(double Start, double End)>>? _spanOf;
    readonly ConcurrentDictionary<int, Lazy<Task<(double Start, double End)>>> _spans = new();
    double _usualLength = 5;

    FragmentStream(HttpClient http, AddressSource address, string path, TimeSpan? pause, Func<string, CancellationToken, Task<(double Start, double End)>>? spanOf)
    {
        (_http, _address, _path, _pause, _spanOf) = (http, address, path, pause ?? TimeSpan.FromSeconds(1), spanOf);
    }

    /// <summary>The number of the last fragment. The first is 0.</summary>
    public int Last { get; private set; }

    /// <summary>Opens the stream by fetching its first fragment, which comes with the number of the last one.</summary>
    /// <param name="path">What the fragments' files are called, before their numbers.</param>
    /// <param name="spanOf">Reads from a fragment's file the times at which it starts and ends.</param>
    /// <param name="pause">How long to wait after a first failure; later waits are longer. The time between requests goes by it too.</param>
    public static async Task<FragmentStream> OpenAsync(HttpClient http, AddressSource address, string path,
        Func<string, CancellationToken, Task<(double Start, double End)>> spanOf, CancellationToken ct, TimeSpan? pause = null)
    {
        ArgumentNullException.ThrowIfNull(spanOf);
        var stream = new FragmentStream(http, address, path, pause, spanOf);
        // A fragment that is there already doesn't say this again.
        File.Delete(stream.FileOf(0));
        var head = await stream.FetchAsync(0, null, ct).ConfigureAwait(false) ?? throw new ToolException("YouTube didn't say how long this stream is.");
        stream.Last = head.Number;
        stream._usualLength = head.PieceLength;
        return stream;
    }

    /// <summary>
    /// A stream known to come in fragments, whose last one is known already, such as one that is live.
    /// Its fragments can be fetched and joined, but not looked up by time.
    /// </summary>
    public static FragmentStream Known(HttpClient http, AddressSource address, string path, int last, TimeSpan? pause = null) =>
        new(http, address, path, pause, null) { Last = last };

    /// <summary>True for a stream opened without knowing that it comes in fragments: each fragment then has to say so.</summary>
    bool MustProveFragments => _spanOf is not null;

    string FileOf(int number) => $"{_path}.sq{number}";

    public bool Has(int number) => File.Exists(FileOf(number));

    /// <summary>Fetches a fragment, unless it is there already.</summary>
    /// <param name="received">Told how many bytes came in, from several threads. Negative when they have to be fetched again.</param>
    public async Task<LiveSectionDownloader.Head?> FetchAsync(int number, Action<int>? received, CancellationToken ct)
    {
        if (Has(number)) return null;
        for (int tries = 1; ; tries++)
        {
            try { return await FetchOnceAsync(number, received, ct).ConfigureAwait(false); }
            catch (MissingFragmentException) when (tries < MissingTries) { await Task.Delay(_pause, ct).ConfigureAwait(false); }
        }
    }

    async Task<LiveSectionDownloader.Head?> FetchOnceAsync(int number, Action<int>? received, CancellationToken ct)
    {
        await TakeTurnAsync(ct).ConfigureAwait(false);
        // What stopping a download leaves of this is recognized by ".temp." and not kept.
        var unfinished = $"{_path}.temp.sq{number}";
        var fetched = await VideoServer.AskAsync<Fetched>(_http, _address, _pause,
            address => StreamSources.Request(LiveSectionDownloader.PieceUrl(address.Url, number), address.Headers),
            async (response, read) =>
            {
                var head = LiveSectionDownloader.Head.Read(response);
                // With these the address works and it is the fragment that isn't there, so a new address won't help.
                if (response.StatusCode == HttpStatusCode.NotFound && head is not null) throw new MissingFragmentException();
                if (!response.IsSuccessStatusCode) return null;
                // Every fragment comes with these. Without them this is something else, and it may be the whole video.
                if (head is null && MustProveFragments) throw new ToolException("This stream doesn't come in fragments.");
                var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
                try
                {
                    var file = new FileStream(unfinished, FileMode.Create, FileAccess.Write, FileShare.None, 1, useAsync: true);
                    await using (file.ConfigureAwait(false))
                    {
                        int n;
                        while ((n = await read(buffer).ConfigureAwait(false)) > 0) await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                        if (file.Length == 0) throw VideoServer.BrokeOff();
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
                return new Fetched(head);
            }, received, ct).ConfigureAwait(false);
        File.Move(unfinished, FileOf(number), overwrite: true);
        return fetched.Head;
    }

    /// <summary>Waits until the next fragment may be asked for.</summary>
    async Task TakeTurnAsync(CancellationToken ct)
    {
        long now = Stopwatch.GetTimestamp(), turn;
        lock (Pacing)
        {
            turn = Math.Max(now, s_nextTurn);
            s_nextTurn = turn + (long)(_pause.TotalSeconds * Stopwatch.Frequency / PerSecond);
        }
        if (turn > now) await Task.Delay(Stopwatch.GetElapsedTime(now, turn), ct).ConfigureAwait(false);
    }

    /// <summary>What fetching a fragment tells, wrapped so that it can stand for "nothing yet".</summary>
    readonly record struct Fetched(LiveSectionDownloader.Head? Head);

    /// <summary>
    /// The times at which a fragment starts and ends. It is fetched for that, and stays. Several can be
    /// asked for at once, also when they turn out to be the same one.
    /// </summary>
    public Task<(double Start, double End)> SpanAsync(int number, CancellationToken ct) =>
        _spans.GetOrAdd(number, n => new(() => ReadSpanAsync(n, ct))).Value;

    async Task<(double Start, double End)> ReadSpanAsync(int number, CancellationToken ct)
    {
        if (_spanOf is null) throw new InvalidOperationException("The fragments of this stream can't be looked up by time.");
        await FetchAsync(number, null, ct).ConfigureAwait(false);
        return await _spanOf(FileOf(number), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks how far a stream has got by now. Trying again and new addresses are taken care of, and an
    /// answer that isn't a fragment is good enough: every answer says this.
    /// </summary>
    internal static async Task<LiveSectionDownloader.Head> ReadHeadAsync(HttpClient http, AddressSource address, CancellationToken ct, TimeSpan? pause = null)
    {
        var fetched = await VideoServer.AskAsync<Fetched>(http, address, pause ?? TimeSpan.FromSeconds(1),
            a => StreamSources.Request(a.Url, a.Headers),
            (response, _) => Task.FromResult<Fetched?>(LiveSectionDownloader.Head.Read(response) is { } head ? new Fetched(head) : null), null, ct).ConfigureAwait(false);
        return fetched.Head!;
    }

    /// <summary>Asks once whether YouTube still has a fragment, without fetching it.</summary>
    internal async Task<bool> IsOfferedAsync(int number, CancellationToken ct)
    {
        var address = await _address(null, ct).ConfigureAwait(false);
        using var request = StreamSources.Request(LiveSectionDownloader.PieceUrl(address.Url, number), address.Headers);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested)) { return false; }
    }

    /// <summary>Finds the fragment that holds a time: the last one when the stream ends before it.</summary>
    public async Task<int> FindAsync(double time, CancellationToken ct)
    {
        // Fragments aren't all of one length, so the first guess can be a few off.
        int number = (int)Math.Clamp(time / _usualLength, 0, Last);
        for (int tries = 0; tries < 8; tries++)
        {
            var (start, end) = await SpanAsync(number, ct).ConfigureAwait(false);
            int steps = time < start ? -Math.Max(1, (int)Math.Ceiling((start - time) / _usualLength))
                : time >= end ? (int)Math.Min(Last, (time - end) / _usualLength) + 1 : 0;
            int next = Math.Clamp(number + steps, 0, Last);
            if (next == number) return number;
            number = next;
        }
        throw new ToolException("The fragments of this stream aren't in order.");
    }

    /// <summary>
    /// Moves a run of fragments into one file, in order. Each is deleted once it is in there, so that
    /// a stream never takes up twice its size.
    /// </summary>
    public async Task JoinAsync(int first, int last, string output, CancellationToken ct)
    {
        var joined = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
        await using (joined.ConfigureAwait(false))
        {
            for (int number = first; number <= last; number++) await MoveIntoAsync(number, joined, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Adds a fragment to the end of a file, and deletes it once it is in there.</summary>
    internal async Task MoveIntoAsync(int number, FileStream joined, CancellationToken ct)
    {
        // Without a buffer of its own: it is copied in large parts anyway, and there can be tens of thousands.
        var fragment = new FileStream(FileOf(number), FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (fragment.ConfigureAwait(false)) await fragment.CopyToAsync(joined, ct).ConfigureAwait(false);
        await joined.FlushAsync(ct).ConfigureAwait(false);
        File.Delete(FileOf(number));
    }

    [GeneratedRegex(@"\.sq\d+$")]
    private static partial Regex Fragment();

    static IEnumerable<string> FilesIn(string folder) => Directory.GetFiles(folder).Where(f => Fragment().IsMatch(f));

    /// <summary>True when a folder has more than the first fragments, which every stream begins with.</summary>
    public static bool AnyStarted(string folder) => FilesIn(folder).Skip(2).Any();

    /// <summary>Deletes the fragments in a folder.</summary>
    public static void DeleteAll(string folder)
    {
        foreach (var f in FilesIn(folder)) File.Delete(f);
    }
}

/// <summary>YouTube has no such fragment of a stream, though it does have the stream.</summary>
public sealed class MissingFragmentException() : ToolException("YouTube doesn't have that part of the stream.");
