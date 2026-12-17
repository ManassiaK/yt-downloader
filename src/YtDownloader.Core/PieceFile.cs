using System.Buffers;
using System.Net;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace YtDownloader.Core;

/// <summary>Where a stream can be read. YouTube's addresses stop working after some hours.</summary>
public sealed record StreamAddress(string Url, IReadOnlyDictionary<string, string> Headers);

/// <summary>Gives a stream's address, or a fresh one when the address that was refused is passed in.</summary>
public delegate Task<StreamAddress> AddressSource(StreamAddress? refused, CancellationToken ct);

/// <summary>
/// A stream fetched in pieces over many connections, whole or only in part. Every byte keeps its
/// place in the file and what is missing takes no room, so a part is cut just like the whole.
///
/// Measured: YouTube sends one connection 11 to 14 MB/s of a video that few people watch, and 16
/// together 50 or more. It slows any request for over 10 MB down to about playback speed.
/// </summary>
public sealed class PieceFile : IDisposable
{
    public const int PieceSize = 5 << 20;
    /// <summary>What these files are called. What is in them is listed beside them, under the same name plus ".done".</summary>
    public const string Extension = ".pieces";
    const string ListExtension = ".done";
    const int Connections = 16, Attempts = 6;
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    readonly HttpClient _http;
    readonly AddressSource _address;
    readonly string _path;
    readonly TimeSpan _pause;
    readonly SafeFileHandle _file;
    readonly HashSet<int> _done = [];

    PieceFile(HttpClient http, AddressSource address, string path, TimeSpan pause, SafeFileHandle file, long size)
    {
        (_http, _address, _path, _pause, _file, Size) = (http, address, path, pause, file, size);
    }

    /// <summary>The size of the whole stream.</summary>
    public long Size { get; }

    /// <summary>Opens the file, continuing with the pieces that are in it already.</summary>
    /// <param name="pause">How long to wait after a first failure; later waits are longer.</param>
    public static async Task<PieceFile> OpenAsync(HttpClient http, AddressSource address, string path, CancellationToken ct, TimeSpan? pause = null)
    {
        var wait = pause ?? TimeSpan.FromSeconds(1);
        if (File.Exists(path) && File.Exists(path + ListExtension))
        {
            var kept = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous);
            var again = new PieceFile(http, address, path, wait, kept, RandomAccess.GetLength(kept));
            foreach (var line in File.ReadAllLines(path + ListExtension)) again._done.Add(int.Parse(line));
            // Only written again once this is closed, so a crash can't leave a list that says too much.
            File.Delete(path + ListExtension);
            return again;
        }

        // The first piece says how long the stream is. It also holds the index, which every cut needs.
        var buffer = new byte[PieceSize];
        var (length, size) = await ReadAsync(http, address, wait, 0, buffer, null, ct);
        using (var empty = File.OpenHandle(path, FileMode.Create, FileAccess.ReadWrite))
        {
            LeaveGapsEmpty(empty);
            RandomAccess.SetLength(empty, size);
        }
        var file = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous);
        var opened = new PieceFile(http, address, path, wait, file, size);
        try
        {
            await RandomAccess.WriteAsync(file, buffer.AsMemory(0, length), 0, ct);
            opened._done.Add(0);
            return opened;
        }
        catch
        {
            opened.Dispose();
            throw;
        }
    }

    /// <summary>How many bytes of a part are in the file, and how many the part has, both in whole pieces.</summary>
    public (long Done, long Total) Count(ByteRange part)
    {
        var pieces = Pieces(part).ToList();
        return (pieces.Where(_done.Contains).Sum(Length), pieces.Sum(Length));
    }

    /// <summary>Fetches what is still missing of a part.</summary>
    /// <param name="received">Told how many bytes came in, from several threads. Negative when they have to be fetched again.</param>
    public Task FetchAsync(ByteRange part, Action<int>? received, CancellationToken ct) =>
        Parallel.ForEachAsync(
            Pieces(part).Where(p => !_done.Contains(p)).ToList(),
            new ParallelOptions { MaxDegreeOfParallelism = Connections, CancellationToken = ct },
            async (piece, stop) =>
            {
                var buffer = ArrayPool<byte>.Shared.Rent(PieceSize);
                try
                {
                    var wanted = buffer.AsMemory(0, (int)Length(piece));
                    var (_, size) = await ReadAsync(_http, _address, _pause, Start(piece), wanted, received, stop);
                    if (size != Size) throw new ToolException("The video changed on YouTube while it was downloading. Try again.");
                    await RandomAccess.WriteAsync(_file, wanted, Start(piece), stop);
                    lock (_done) _done.Add(piece);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            });

    static long Start(int piece) => (long)piece * PieceSize;
    long Length(int piece) => Math.Min(PieceSize, Size - Start(piece));

    /// <summary>The pieces a part needs. The first one always belongs to it, because of the index.</summary>
    IEnumerable<int> Pieces(ByteRange part)
    {
        int first = (int)(Math.Max(0, part.From) / PieceSize), last = (int)((Math.Min(part.To, Size) - 1) / PieceSize);
        return Enumerable.Range(first, Math.Max(0, last - first + 1)).Prepend(0).Distinct();
    }

    /// <summary>
    /// Fills the buffer from one place in the stream, trying again when the connection fails.
    /// Returns how much there was to read, which is less at the end, and the size of the whole stream.
    /// </summary>
    static async Task<(int Length, long Size)> ReadAsync(HttpClient http, AddressSource source, TimeSpan pause, long from, Memory<byte> buffer, Action<int>? received, CancellationToken ct)
    {
        var address = await source(null, ct);
        for (int attempt = 1; ; attempt++)
        {
            int got = 0;
            bool refused = false;
            string problem;
            try
            {
                // Runs out when nothing arrives for a while, not when a piece takes long.
                using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
                quiet.CancelAfter(Patience);
                using var request = StreamSources.Request(address.Url, address.Headers);
                request.Headers.Range = new(from, from + buffer.Length - 1);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, quiet.Token);
                if (response.StatusCode == HttpStatusCode.TooManyRequests) throw new ToolException("HTTP Error 429: Too Many Requests");
                if (response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentRange is { Length: long size, From: long start } && start == from)
                {
                    int length = (int)Math.Min(buffer.Length, size - from);
                    await using var body = await response.Content.ReadAsStreamAsync(quiet.Token);
                    int read;
                    while (got < length && (read = await body.ReadAsync(buffer[got..length], quiet.Token)) > 0)
                    {
                        got += read;
                        received?.Invoke(read);
                        quiet.CancelAfter(Patience);
                    }
                    if (got == length) return (length, size);
                    problem = "The connection to YouTube broke off.";
                }
                else
                {
                    refused = true;
                    problem = $"YouTube refused to send the video (HTTP {(int)response.StatusCode}).";
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                problem = "The connection to YouTube broke off.";
            }
            if (got > 0) received?.Invoke(-got);
            // What two new addresses don't cure, more of them won't either.
            if (attempt == (refused ? 3 : Attempts)) throw new ToolException(problem);
            await Task.Delay(pause * attempt, ct);
            // A server that keeps failing may work under another address. Without any connection, asking for one says so.
            if (refused || attempt >= 3) address = await source(address, ct);
        }
    }

    /// <summary>Closes the file and writes down what is in it, so that it can be continued.</summary>
    public void Dispose()
    {
        if (_file.IsClosed) return;
        _file.Dispose();
        try { File.WriteAllLines(_path + ListExtension, _done.Select(p => p.ToString())); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { TryDelete(_path + ListExtension); } // Without a list it starts over.
    }

    /// <summary>True when a folder has more of a stream than the first piece, which every stream begins with.</summary>
    public static bool AnyStarted(string folder) =>
        Directory.GetFiles(folder, "*" + Extension + ListExtension).Any(f => File.ReadLines(f).Skip(1).Any());

    /// <summary>Deletes such files from a folder, with their lists.</summary>
    public static void DeleteAll(string folder)
    {
        foreach (var f in Directory.GetFiles(folder).Where(f => f.EndsWith(Extension) || f.EndsWith(Extension + ListExtension))) File.Delete(f);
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
        if (OperatingSystem.IsWindows()) DeviceIoControl(file, SetSparse, 0, 0, 0, 0, out _, 0);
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
