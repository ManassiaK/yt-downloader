using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace YtDownloader.Core;

/// <summary>
/// Records a live stream from its start: fetches what aired already over many connections until it
/// has caught up, and then what airs, until the stream ends or the recording is stopped. What came in
/// is added to the recording in order as it goes, so there is always a usable recording on the disk.
/// </summary>
sealed class LiveCatchUp : IDisposable
{
    /// <summary>What can go wrong with a connection may pass. After this long without anything coming in, it won't.</summary>
    static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(10);
    static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(1), LongestPatience = TimeSpan.FromMinutes(5);
    /// <summary>After this many fragments in a row that aren't there, something else is wrong.</summary>
    const int MostMissing = 50;

    readonly HttpClient _http;
    readonly IReadOnlyList<(AddressSource Address, FragmentStream Fragments, string File)> _streams;
    readonly Func<CancellationToken, Task<bool>> _isLive;
    readonly TimeSpan _pause;
    /// <summary>How long the stream may stand still before it is asked whether it has ended.</summary>
    readonly TimeSpan _patience;
    /// <summary>Fragments that came in, or that turned out not to exist, and aren't in the recording yet.</summary>
    readonly ConcurrentDictionary<(int Stream, int Number), bool> _arrived = new();
    readonly SemaphoreSlim _writing = new(1, 1), _trouble = new(1, 1);
    LiveSectionDownloader.Head _head;
    long _headRead = Stopwatch.GetTimestamp(), _lastArrival = Stopwatch.GetTimestamp();
    long _bytes;
    int _next, _missing;

    LiveCatchUp(HttpClient http, IReadOnlyList<(AddressSource, FragmentStream, string)> streams, Func<CancellationToken, Task<bool>> isLive,
        LiveSectionDownloader.Head head, TimeSpan? pause, TimeSpan? patience)
    {
        (_http, _streams, _isLive, _head, _pause, _patience) = (http, streams, isLive, head, pause ?? TimeSpan.FromSeconds(1), patience ?? TimeSpan.FromSeconds(30));
    }

    public void Dispose()
    {
        _writing.Dispose();
        _trouble.Dispose();
    }

    /// <summary>How far the recording is behind what airs now.</summary>
    public TimeSpan Behind =>
        TimeSpan.FromSeconds(Math.Max(0, _head.Number - Volatile.Read(ref _next)) * _head.PieceLength) + Stopwatch.GetElapsedTime(Volatile.Read(ref _headRead));

    /// <summary>How much has come in. The size of a file that is being written isn't in its folder's listing yet.</summary>
    public long Bytes => Volatile.Read(ref _bytes);

    /// <summary>Finds out where the stream begins and how far it has got.</summary>
    /// <param name="streams">Where each stream is read, and the file it is recorded to.</param>
    /// <param name="isLive">Asks whether the stream is still live. Only asked when nothing new has come for a while.</param>
    /// <param name="pause">How long to wait after a first failure, and between looks for something new.</param>
    public static async Task<LiveCatchUp> OpenAsync(HttpClient http, IReadOnlyList<(AddressSource Address, string File)> streams,
        Func<CancellationToken, Task<bool>> isLive, CancellationToken ct, TimeSpan? pause = null, TimeSpan? patience = null)
    {
        var head = await ReadHeadAsync(http, streams.Select(s => s.Address), pause, ct).ConfigureAwait(false);
        // The fragments aren't called like the recording, so that after a crash only that is taken for one.
        var all = streams.Select((s, i) => (s.Address,
            FragmentStream.Known(http, s.Address, Path.Combine(Path.GetDirectoryName(s.File)!, $"piece-{i}"), head.Number, pause), s.File)).ToList();
        var opened = new LiveCatchUp(http, all, isLive, head, pause, patience);
        opened._next = await opened.FindFirstAsync(ct).ConfigureAwait(false);
        return opened;
    }

    static async Task<LiveSectionDownloader.Head> ReadHeadAsync(HttpClient http, IEnumerable<AddressSource> streams, TimeSpan? pause, CancellationToken ct) =>
        (await Task.WhenAll(streams.Select(s => FragmentStream.ReadHeadAsync(http, s, ct, pause))).ConfigureAwait(false)).MinBy(h => h.Number)!;

    /// <summary>
    /// The oldest fragment there still is. YouTube keeps the last 120 hours, and of some streams less.
    /// It takes seconds to say that it doesn't have one, so many places are tried at once.
    /// </summary>
    async Task<int> FindFirstAsync(CancellationToken ct)
    {
        const int Places = 16;
        var stream = _streams[0].Fragments;
        int gone = (int)Math.Max(0, _head.Number - AiredRange.MaxHours * 3600 / _head.PieceLength);
        if (await stream.IsOfferedAsync(gone, ct).ConfigureAwait(false)) return gone;
        int there = _head.Number;
        while (there - gone > 1)
        {
            long span = there - gone;
            var places = Enumerable.Range(1, Places).Select(i => gone + (int)(span * i / (Places + 1))).Where(n => n > gone && n < there).Distinct().ToList();
            if (places.Count == 0) places.Add(gone + 1);
            var offered = await Task.WhenAll(places.Select(n => stream.IsOfferedAsync(n, ct))).ConfigureAwait(false);
            int first = Array.IndexOf(offered, true);
            if (first >= 0) there = places[first];
            if (first != 0) gone = places[first < 0 ? places.Count - 1 : first - 1];
        }
        return there;
    }

    /// <summary>
    /// Records until the stream ends or <paramref name="stop"/> is signalled. Returns what ended it
    /// early, or null. What was recorded until then is in the files either way.
    /// </summary>
    public async Task<Exception?> RunAsync(CancellationToken stop)
    {
        Exception? problem = null;
        var files = new List<FileStream>();
        try
        {
            foreach (var s in _streams) files.Add(new FileStream(s.File, FileMode.Create, FileAccess.Write, FileShare.Read, 1, useAsync: true));
            try
            {
                await Parallel.ForEachAsync(NumbersAsync(stop), new ParallelOptions { MaxDegreeOfParallelism = FragmentStream.Connections, CancellationToken = stop }, async (w, ct) =>
                {
                    await FetchAsync(w.Stream, w.Number, ct).ConfigureAwait(false);
                    // Whoever is writing goes on to what has just come in; at the latest the next one to arrive takes it along.
                    if (!await _writing.WaitAsync(0, CancellationToken.None).ConfigureAwait(false)) return;
                    try { await WriteAsync(files).ConfigureAwait(false); }
                    finally { _writing.Release(); }
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            await WriteAsync(files).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ToolException or IOException or UnauthorizedAccessException)
        {
            problem = ex;
            // What came in before it is still good, unless writing is what failed.
            try { if (ex is ToolException) await WriteAsync(files).ConfigureAwait(false); }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException) { }
        }
        finally
        {
            foreach (var f in files) await f.DisposeAsync().ConfigureAwait(false);
        }
        return problem;
    }

    /// <summary>Adds what follows on the recording to it. Streams stay in step: a number is added once all of them have it.</summary>
    async Task WriteAsync(List<FileStream> files)
    {
        for (; Enumerable.Range(0, _streams.Count).All(i => _arrived.ContainsKey((i, _next))); Volatile.Write(ref _next, _next + 1))
        {
            for (int i = 0; i < _streams.Count; i++)
            {
                // Not cancelled: half a fragment is worse than none.
                if (_arrived.TryRemove((i, _next), out bool there) && there) await _streams[i].Fragments.MoveIntoAsync(_next, files[i], CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Fetches a fragment, for as long as that may still work. One that doesn't exist is left out.</summary>
    async Task FetchAsync(int stream, int number, CancellationToken ct)
    {
        if (await TryFetchAsync(stream, number, ct).ConfigureAwait(false) is null) return;
        // While YouTube can't be reached, one fragment at a time finds out whether it can again.
        await _trouble.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (var pause = _pause * 5; await TryFetchAsync(stream, number, ct).ConfigureAwait(false) is { } problem; pause = pause * 2 < LongestPause ? pause * 2 : LongestPause)
            {
                if (Stopwatch.GetElapsedTime(Volatile.Read(ref _lastArrival)) > GiveUpAfter) throw problem;
                await Task.Delay(pause, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _trouble.Release();
        }
    }

    /// <summary>Returns the problem when it is one that may pass.</summary>
    async Task<ToolException?> TryFetchAsync(int stream, int number, CancellationToken ct)
    {
        try
        {
            await _streams[stream].Fragments.FetchAsync(number, n => Interlocked.Add(ref _bytes, n), ct).ConfigureAwait(false);
            Volatile.Write(ref _missing, 0);
            Volatile.Write(ref _lastArrival, Stopwatch.GetTimestamp());
            _arrived[(stream, number)] = true;
            return null;
        }
        catch (MissingFragmentException) when (Interlocked.Increment(ref _missing) < MostMissing)
        {
            _arrived[(stream, number)] = false;
            return null;
        }
        catch (ToolException ex) when (ex is ConnectionLostException || ErrorText.HitsEveryVideo(ex)) { return ex; }
    }

    /// <summary>The fragments to fetch, in order. When there are no more yet, it waits for them.</summary>
    async IAsyncEnumerable<(int Stream, int Number)> NumbersAsync([EnumeratorCancellation] CancellationToken ct)
    {
        int next = _next;
        bool ended = false;
        var still = Stopwatch.StartNew();
        var patience = _patience;
        while (true)
        {
            // The newest one may still be growing while the stream is live.
            for (int end = ended ? _head.Number : _head.Number - 1; next <= end; next++)
            {
                for (int i = 0; i < _streams.Count; i++) yield return (i, next);
            }
            if (ended) yield break;

            await Task.Delay(_pause * Math.Clamp(_head.PieceLength, 2, 5), ct).ConfigureAwait(false);
            int before = _head.Number;
            await LookAsync(ct).ConfigureAwait(false);
            if (_head.Number > before)
            {
                still.Restart();
                patience = _patience;
            }
            else if (still.Elapsed > patience)
            {
                ended = await HasEndedAsync(ct).ConfigureAwait(false);
                if (ended) await LookAsync(ct).ConfigureAwait(false);
                still.Restart();
                // A stream can stand still for long and go on. Asking takes a yt-dlp run, so that is done less and less.
                patience = patience * 2 < LongestPatience ? patience * 2 : LongestPatience;
            }
        }
    }

    /// <summary>Looks how far the stream has got. Without an answer, what was known stands.</summary>
    async Task LookAsync(CancellationToken ct)
    {
        try
        {
            var head = await ReadHeadAsync(_http, _streams.Select(s => s.Address), _pause, ct).ConfigureAwait(false);
            if (head.Number < _head.Number) return;
            _head = head;
            Volatile.Write(ref _headRead, Stopwatch.GetTimestamp());
        }
        catch (ToolException) { }
    }

    async Task<bool> HasEndedAsync(CancellationToken ct)
    {
        try { return !await _isLive(ct).ConfigureAwait(false); }
        // Such as a stream that was made private when it ended. Without a connection there is no telling.
        catch (ToolException ex) { return !ErrorText.HitsEveryVideo(ex); }
    }
}
