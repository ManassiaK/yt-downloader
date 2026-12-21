using System.Buffers;
using System.Text.RegularExpressions;

namespace YtDownloader.Core;

/// <summary>
/// A stream that YouTube keeps as numbered fragments of a few seconds each, as it does for some
/// hours after a live stream has ended. Every fragment is a small file of its own that knows which
/// time it holds, so any run of them, joined, can be cut and played.
///
/// Measured: a fragment takes over a second to arrive, however small it is, so speed comes from
/// asking for many at once. 16 at a time brought 10 a second, 32 brought 18 and 48 brought 25.
/// </summary>
public sealed partial class FragmentStream
{
    public const int Connections = 32;

    readonly HttpClient _http;
    readonly AddressSource _address;
    readonly string _path;
    readonly TimeSpan _pause;
    readonly Func<string, CancellationToken, Task<(double Start, double End)>> _spanOf;
    double _usualLength = 5;

    FragmentStream(HttpClient http, AddressSource address, string path, TimeSpan pause, Func<string, CancellationToken, Task<(double Start, double End)>> spanOf)
    {
        (_http, _address, _path, _pause, _spanOf) = (http, address, path, pause, spanOf);
    }

    /// <summary>The number of the last fragment. The first is 0.</summary>
    public int Last { get; private set; }

    /// <summary>Opens the stream by fetching its first fragment, which comes with the number of the last one.</summary>
    /// <param name="path">What the fragments' files are called, before their numbers.</param>
    /// <param name="spanOf">Reads from a fragment's file the times at which it starts and ends.</param>
    /// <param name="pause">How long to wait after a first failure; later waits are longer.</param>
    public static async Task<FragmentStream> OpenAsync(HttpClient http, AddressSource address, string path,
        Func<string, CancellationToken, Task<(double Start, double End)>> spanOf, CancellationToken ct, TimeSpan? pause = null)
    {
        var stream = new FragmentStream(http, address, path, pause ?? TimeSpan.FromSeconds(1), spanOf);
        // A fragment that is there already doesn't say this again.
        File.Delete(stream.FileOf(0));
        var head = await stream.FetchAsync(0, null, ct) ?? throw new ToolException("YouTube didn't say how long this stream is.");
        stream.Last = head.Number;
        stream._usualLength = head.PieceLength;
        return stream;
    }

    string FileOf(int number) => $"{_path}.sq{number}";

    public bool Has(int number) => File.Exists(FileOf(number));

    /// <summary>Fetches a fragment, unless it is there already.</summary>
    /// <param name="received">Told how many bytes came in, from several threads. Negative when they have to be fetched again.</param>
    public async Task<LiveSectionDownloader.Head?> FetchAsync(int number, Action<int>? received, CancellationToken ct)
    {
        if (Has(number)) return null;
        // What stopping a download leaves of this is recognized by ".temp." and not kept.
        var unfinished = $"{_path}.temp.sq{number}";
        var fetched = await VideoServer.AskAsync<(LiveSectionDownloader.Head Head, bool Any)>(_http, _address, _pause,
            address => StreamSources.Request(LiveSectionDownloader.PieceUrl(address.Url, number), address.Headers),
            async (response, read) =>
            {
                if (!response.IsSuccessStatusCode) return null;
                // Every fragment comes with these. Without them this is something else, and it may be the whole video.
                var head = LiveSectionDownloader.Head.Read(response) ?? throw new ToolException("This stream doesn't come in fragments.");
                var buffer = ArrayPool<byte>.Shared.Rent(1 << 17);
                try
                {
                    await using var file = new FileStream(unfinished, FileMode.Create, FileAccess.Write, FileShare.None, 1, useAsync: true);
                    int n;
                    while ((n = await read(buffer)) > 0) await file.WriteAsync(buffer.AsMemory(0, n), ct);
                    if (file.Length == 0) throw VideoServer.BrokeOff();
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
                return (head, true);
            }, received, ct);
        File.Move(unfinished, FileOf(number), overwrite: true);
        return fetched.Head;
    }

    /// <summary>The times at which a fragment starts and ends. It is fetched for that, and stays.</summary>
    public async Task<(double Start, double End)> SpanAsync(int number, CancellationToken ct)
    {
        await FetchAsync(number, null, ct);
        return await _spanOf(FileOf(number), ct);
    }

    /// <summary>Finds the fragment that holds a time: the last one when the stream ends before it.</summary>
    public async Task<int> FindAsync(double time, CancellationToken ct)
    {
        // Fragments aren't all of one length, so the first guess can be a few off.
        int number = Math.Clamp((int)(time / _usualLength), 0, Last);
        for (int tries = 0; tries < 8; tries++)
        {
            var (start, end) = await SpanAsync(number, ct);
            int steps = time < start ? -Math.Max(1, (int)Math.Ceiling((start - time) / _usualLength))
                : time >= end ? (int)((time - end) / _usualLength) + 1 : 0;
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
        await using var joined = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
        for (int number = first; number <= last; number++)
        {
            await using (var fragment = new FileStream(FileOf(number), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
                await fragment.CopyToAsync(joined, ct);
            await joined.FlushAsync(ct);
            File.Delete(FileOf(number));
        }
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
