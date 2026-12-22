using System.Net;

namespace YtDownloader.Core;

/// <summary>
/// Asks one of YouTube's video servers for something until it comes: again after a broken
/// connection, and under a new address after a refusal.
/// </summary>
static class VideoServer
{
    const int Attempts = 6;
    /// <summary>After this many refusals, new addresses won't help either.</summary>
    const int Refusals = 3;
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    /// <summary>
    /// How much longer than after a broken connection to wait when YouTube finds that it is asked too
    /// much at once. Measured: it says so with a 401, and takes the same address again within a minute.
    /// </summary>
    const int SlowDown = 5;

    /// <summary>Reads more of an answer into the buffer. Gives 0 at its end.</summary>
    public delegate ValueTask<int> Reader(Memory<byte> buffer);

    sealed class Broken : Exception;

    /// <summary>For throwing when an answer ended before all of it had come.</summary>
    public static Exception BrokeOff() => new Broken();

    static ToolException TooManyRequests() => new("HTTP Error 429: Too Many Requests");

    /// <param name="pause">How long to wait after a first failure; later waits are longer.</param>
    /// <param name="take">
    /// Takes what it needs from an answer, reading it through the reader. Null says that the answer
    /// isn't what was asked for. Its own errors, such as a full disk, are not a reason to ask again.
    /// </param>
    /// <param name="patience">How long nothing may arrive before the connection counts as broken.</param>
    /// <param name="received">Told how many bytes came in, from several threads. Negative when they have to be fetched again.</param>
    public static async Task<T> AskAsync<T>(HttpClient http, AddressSource source, TimeSpan pause, Func<StreamAddress, HttpRequestMessage> ask,
        Func<HttpResponseMessage, Reader, Task<T?>> take, Action<int>? received, CancellationToken ct, TimeSpan? patience = null) where T : struct
    {
        var address = await source(null, ct).ConfigureAwait(false);
        var limit = patience ?? Patience;
        int refusals = 0;
        for (int attempt = 1; ; attempt++)
        {
            int got = 0;
            HttpStatusCode? refused = null;
            bool tooMuch = false;
            try
            {
                // Runs out when nothing arrives for a while, not when an answer takes long.
                using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
                quiet.CancelAfter(limit);
                bool Failed(Exception ex) => ex is HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested);

                using var request = ask(address);
                HttpResponseMessage response;
                try { response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, quiet.Token).ConfigureAwait(false); }
                catch (Exception ex) when (Failed(ex)) { throw new Broken(); }
                using (response)
                {
                    if (response.StatusCode == HttpStatusCode.TooManyRequests) throw TooManyRequests();
                    if (tooMuch = response.StatusCode == HttpStatusCode.Unauthorized) throw new Broken();
                    Stream body;
                    try { body = await response.Content.ReadAsStreamAsync(quiet.Token).ConfigureAwait(false); }
                    catch (Exception ex) when (Failed(ex)) { throw new Broken(); }
                    quiet.CancelAfter(Timeout.InfiniteTimeSpan);
                    async ValueTask<int> Read(Memory<byte> buffer)
                    {
                        int read;
                        quiet.CancelAfter(limit);
                        try { read = await body.ReadAsync(buffer, quiet.Token).ConfigureAwait(false); }
                        catch (Exception ex) when (Failed(ex)) { throw new Broken(); }
                        // Doesn't run while what came is written down: a slow disk isn't a broken connection.
                        quiet.CancelAfter(Timeout.InfiniteTimeSpan);
                        got += read;
                        if (read > 0) received?.Invoke(read);
                        return read;
                    }
                    if (await take(response, Read).ConfigureAwait(false) is { } taken) return taken;
                    refused = response.StatusCode;
                }
            }
            catch (Broken) { }
            if (got > 0) received?.Invoke(-got);
            if (refused is not null) refusals++;
            // Counted apart, so that refusals after some broken connections still come to an end.
            if (refusals == Refusals || attempt == Attempts)
                throw tooMuch ? TooManyRequests() : refused is null ? new ConnectionLostException() : new ToolException($"YouTube refused to send the video (HTTP {(int)refused}).");
            await Task.Delay(pause * (tooMuch ? attempt * SlowDown : attempt), ct).ConfigureAwait(false);
            // A server that keeps failing may work under another address. Without any connection, asking for one says so.
            if (refused is not null || attempt >= Refusals) address = await source(address, ct).ConfigureAwait(false);
        }
    }
}

/// <summary>The connection kept failing. What was fetched until then is as good as before.</summary>
public sealed class ConnectionLostException() : ToolException("The connection to YouTube broke off.");
