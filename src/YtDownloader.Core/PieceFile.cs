using System.Buffers;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace YtDownloader.Core;

/// <summary>
/// A stream fetched in pieces over many connections, whole or only in part. Every byte keeps its
/// place in the file and what is missing takes no room, so a part is cut just like the whole.
/// What arrives is written straight to its place, so memory use stays small however many
/// connections there are.
///
/// Measured: YouTube sends one connection 11 to 14 MB/s of a video that few people watch, and 16
/// together 50 or more. It slows any request for over 10 MB down to about playback speed. Five videos
/// at once took no longer with these 16 between them than with 32 or 80, so all downloads share them.
/// </summary>
public sealed class PieceFile : IDisposable
{
    public const int PieceSize = 5 << 20;
    /// <summary>What these files are called. What is in them is listed beside them, under the same name plus ".done".</summary>
    public const string Extension = ".pieces";
    const string ListExtension = ".done";
    /// <summary>The list is written under this name first, so that a crash can't leave half a list.</summary>
    const string NewListExtension = ".done.new";
    const int Connections = 16;
    /// <summary>The connections that are free, for all downloads together.</summary>
    static readonly SemaphoreSlim Free = new(Connections, Connections);
    const int BufferSize = 256 << 10;

    readonly HttpClient _http;
    readonly AddressSource _address;
    readonly string _path;
    readonly TimeSpan _pause;
    readonly SafeFileHandle _file;
    readonly HashSet<int> _done;
    readonly Lock _lock = new();

    PieceFile(HttpClient http, AddressSource address, string path, TimeSpan pause, SafeFileHandle file, long size, HashSet<int> done)
    {
        (_http, _address, _path, _pause, _file, Size, _done) = (http, address, path, pause, file, size, done);
    }

    /// <summary>The size of the whole stream.</summary>
    public long Size { get; }

    /// <summary>Opens the file, continuing with the pieces that are in it already.</summary>
    /// <param name="pause">How long to wait after a first failure; later waits are longer.</param>
    public static async Task<PieceFile> OpenAsync(HttpClient http, AddressSource address, string path, CancellationToken ct, TimeSpan? pause = null)
    {
        var wait = pause ?? TimeSpan.FromSeconds(1);
        if (Reopen(http, address, path, wait) is { } kept) return kept;

        // The first piece says how long the stream is. It also holds the index, which every cut needs.
        SafeFileHandle? file = null;
        try
        {
            long size = await ReadAsync(http, address, wait, 0, PieceSize, total =>
                file is null ? file = Create(path, total)
                : RandomAccess.GetLength(file) == total ? file
                : throw new StreamChangedException(), null, ct).ConfigureAwait(false);
            return new PieceFile(http, address, path, wait, file!, size, [0]);
        }
        catch
        {
            file?.Dispose();
            TryDelete(path); // Without a list it would never be continued.
            throw;
        }
    }

    /// <summary>Opens a file that was closed properly before. Null when there is none that can be trusted.</summary>
    static PieceFile? Reopen(HttpClient http, AddressSource address, string path, TimeSpan pause)
    {
        var list = path + ListExtension;
        if (!File.Exists(path) || !File.Exists(list)) return null;
        var file = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous);
        try
        {
            long size = RandomAccess.GetLength(file);
            var done = ReadList(list, (int)((size + PieceSize - 1) / PieceSize));
            // Only written again once this is closed, so a crash can't leave a list that says too much.
            File.Delete(list);
            if (done is not null && done.Contains(0)) return new PieceFile(http, address, path, pause, file, size, done);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        file.Dispose();
        return null;
    }

    /// <summary>Reads the numbers of the pieces that are in the file. Null when the list isn't one this class wrote.</summary>
    static HashSet<int>? ReadList(string list, int pieces)
    {
        var done = new HashSet<int>();
        foreach (var line in File.ReadLines(list))
        {
            if (!int.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out var piece) || piece >= pieces) return null;
            done.Add(piece);
        }
        return done;
    }

    static SafeFileHandle Create(string path, long size)
    {
        // Made sparse through a handle of its own: that call needs one that isn't asynchronous.
        using (var empty = File.OpenHandle(path, FileMode.Create, FileAccess.ReadWrite))
        {
            LeaveGapsEmpty(empty);
            RandomAccess.SetLength(empty, size);
        }
        return File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous);
    }

    /// <summary>How many bytes of a part are in the file, and how many the part has, both in whole pieces.</summary>
    public (long Done, long Total) Count(ByteRange part)
    {
        var pieces = Pieces(part).ToList();
        lock (_lock) return (pieces.Where(_done.Contains).Sum(Length), pieces.Sum(Length));
    }

    /// <summary>Fetches what is still missing of a part.</summary>
    /// <param name="received">Told how many bytes came in, from several threads. Negative when they have to be fetched again.</param>
    public Task FetchAsync(ByteRange part, Action<int>? received, CancellationToken ct) => FetchAllAsync([(this, part)], received, ct);

    /// <summary>
    /// Fetches what is still missing of parts of several files. They share the connections, so none
    /// is idle while the last pieces of one file come in.
    /// </summary>
    /// <param name="received">Told how many bytes came in, from several threads. Negative when they have to be fetched again.</param>
    public static Task FetchAllAsync(IEnumerable<(PieceFile File, ByteRange Part)> parts, Action<int>? received, CancellationToken ct)
    {
        var missing = parts.SelectMany(p => p.File.Missing(p.Part).Select(piece => (p.File, Piece: piece))).ToList();
        return Parallel.ForEachAsync(missing, new ParallelOptions { MaxDegreeOfParallelism = Connections, CancellationToken = ct },
            async (m, stop) =>
            {
                await Free.WaitAsync(stop).ConfigureAwait(false);
                try { await m.File.FetchPieceAsync(m.Piece, received, stop).ConfigureAwait(false); }
                finally { Free.Release(); }
            });
    }

    List<int> Missing(ByteRange part)
    {
        lock (_lock) return [.. Pieces(part).Where(p => !_done.Contains(p))];
    }

    async Task FetchPieceAsync(int piece, Action<int>? received, CancellationToken ct)
    {
        await ReadAsync(_http, _address, _pause, Start(piece), (int)Length(piece),
            size => size == Size ? _file : throw new StreamChangedException(), received, ct).ConfigureAwait(false);
        lock (_lock) _done.Add(piece);
    }

    static long Start(int piece) => (long)piece * PieceSize;
    long Length(int piece) => Math.Min(PieceSize, Size - Start(piece));

    /// <summary>The pieces a part needs. The first one always belongs to it, because of the index.</summary>
    IEnumerable<int> Pieces(ByteRange part)
    {
        int first = (int)(Math.Max(0, part.From) / PieceSize), last = (int)((Math.Min(part.To, Size) - 1) / PieceSize);
        return Enumerable.Range(first, Math.Max(0, last - first + 1)).Prepend(0).Distinct();
    }

    /// <summary>
    /// Writes one stretch of the stream into its place in the file, trying again when the connection
    /// fails. The stretch ends early where the stream does. Returns the size of the whole stream.
    /// </summary>
    /// <param name="fileFor">Gives the file to write to, once the size of the stream is known; throws when that size is wrong.</param>
    static Task<long> ReadAsync(HttpClient http, AddressSource source, TimeSpan pause, long from, int length,
        Func<long, SafeFileHandle> fileFor, Action<int>? received, CancellationToken ct) =>
        VideoServer.AskAsync<long>(http, source, pause,
            address =>
            {
                var request = StreamSources.Request(address.Url, address.Headers);
                request.Headers.Range = new(from, from + length - 1);
                return request;
            },
            async (response, read) =>
            {
                if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange is not { Length: long size, From: long start } || start != from) return null;
                var file = fileFor(size);
                long end = Math.Min(from + length, size), at = from;
                var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
                try
                {
                    while (at < end)
                    {
                        // Gathers a full buffer before writing, so that the disk gets few large writes.
                        int wanted = (int)Math.Min(buffer.Length, end - at), filled = 0;
                        while (filled < wanted)
                        {
                            int n = await read(buffer.AsMemory(filled, wanted - filled)).ConfigureAwait(false);
                            if (n == 0) throw VideoServer.BrokeOff();
                            filled += n;
                        }
                        await RandomAccess.WriteAsync(file, buffer.AsMemory(0, filled), at, ct).ConfigureAwait(false);
                        at += filled;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
                return size;
            }, received, ct);

    /// <summary>Closes the file and writes down what is in it, so that it can be continued.</summary>
    public void Dispose()
    {
        if (_file.IsClosed) return;
        _file.Dispose();
        string[] lines;
        lock (_lock) lines = [.. _done.Order().Select(p => p.ToString(CultureInfo.InvariantCulture))];
        try
        {
            File.WriteAllLines(_path + NewListExtension, lines);
            File.Move(_path + NewListExtension, _path + ListExtension, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without a list it starts over.
            TryDelete(_path + NewListExtension);
            TryDelete(_path + ListExtension);
        }
    }

    /// <summary>True when a folder has more of a stream than the first piece, which every stream begins with.</summary>
    public static bool AnyStarted(string folder) =>
        Directory.GetFiles(folder, "*" + Extension + ListExtension).Any(f => File.ReadLines(f).Skip(1).Any());

    /// <summary>Deletes such files from a folder, with their lists.</summary>
    public static void DeleteAll(string folder)
    {
        foreach (var f in Directory.GetFiles(folder))
        {
            if (f.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)
                || f.EndsWith(Extension + ListExtension, StringComparison.OrdinalIgnoreCase)
                || f.EndsWith(Extension + NewListExtension, StringComparison.OrdinalIgnoreCase)) File.Delete(f);
        }
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Has Windows take no room for parts that were never written. Where a drive can't, it only costs room.</summary>
    static void LeaveGapsEmpty(SafeFileHandle file)
    {
        const uint SetSparse = 0x900C4;
        if (OperatingSystem.IsWindows()) _ = DeviceIoControl(file, SetSparse, 0, 0, 0, 0, out _, 0);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeviceIoControl(SafeFileHandle device, uint code, nint input, uint inputSize, nint output, uint outputSize, out uint returned, nint overlapped);
}

/// <summary>A stretch of a file: from its first byte up to, but not including, the last.</summary>
public readonly record struct ByteRange(long From, long To)
{
    public static readonly ByteRange All = new(0, long.MaxValue);
}

/// <summary>The stream on YouTube isn't the size it was. What was fetched of it before is no use.</summary>
public sealed class StreamChangedException() : ToolException("The video changed on YouTube while it was downloading. Try again.");
