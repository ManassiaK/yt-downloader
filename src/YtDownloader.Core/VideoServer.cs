using System.Net;

namespace YtDownloader.Core;

/// <summary>
/// Asks one of YouTube's video servers for something until it comes: again after a broken
/// connection, and under a new address after a refusal.
/// </summary>
static class VideoServer
{
    const int Attempts = 6;
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    /// <summary>Reads more of an answer into the buffer. Gives 0 at its end.</summary>
    public delegate ValueTask<int> Reader(Memory<byte> buffer);

    sealed class Broken : Exception;

    /// <summary>For throwing when an answer ended before all of it had come.</summary>
    public static Exception BrokeOff() => new Broken();

    /// <param name="pause">How long to wait after a first failure; later waits are longer.</param>
    /// <param name="take">
    /// Takes what it needs from an answer, reading it through the reader. Null says that the answer
    /// isn't what was asked for. Its own errors, such as a full disk, are not a reason to ask again.
    /// </param>
    /// <param name="received">Told how many bytes came in, from several threads. Negative when they have to be fetched again.</param>
    public static async Task<T> AskAsync<T>(HttpClient http, AddressSource source, TimeSpan pause, Func<StreamAddress, HttpRequestMessage> ask,
        Func<HttpResponseMessage, Reader, Task<T?>> take, Action<int>? received, CancellationToken ct) where T : struct
    {
        var address = await source(null, ct);
        for (int attempt = 1; ; attempt++)
        {
            int got = 0;
            HttpStatusCode? refused = null;
            try
            {
                // Runs out when nothing arrives for a while, not when an answer takes long.
                using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
                quiet.CancelAfter(Patience);
                bool Failed(Exception ex) => ex is HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested);

                using var request = ask(address);
                HttpResponseMessage response;
                try { response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, quiet.Token); }
                catch (Exception ex) when (Failed(ex)) { throw new Broken(); }
                using (response)
                {
                    if (response.StatusCode == HttpStatusCode.TooManyRequests) throw new ToolException("HTTP Error 429: Too Many Requests");
                    Stream body;
                    try { body = await response.Content.ReadAsStreamAsync(quiet.Token); }
                    catch (Exception ex) when (Failed(ex)) { throw new Broken(); }
                    async ValueTask<int> Read(Memory<byte> buffer)
                    {
                        int read;
                        try { read = await body.ReadAsync(buffer, quiet.Token); }
                        catch (Exception ex) when (Failed(ex)) { throw new Broken(); }
                        got += read;
                        if (read > 0) received?.Invoke(read);
                        quiet.CancelAfter(Patience);
                        return read;
                    }
                    if (await take(response, Read) is { } taken) return taken;
                    refused = response.StatusCode;
                }
            }
            catch (Broken) { }
            if (got > 0) received?.Invoke(-got);
            // What two new addresses don't cure, more of them won't either.
            if (attempt == (refused is null ? Attempts : 3))
                throw refused is null ? new ConnectionLostException() : new ToolException($"YouTube refused to send the video (HTTP {(int)refused}).");
            await Task.Delay(pause * attempt, ct);
            // A server that keeps failing may work under another address. Without any connection, asking for one says so.
            if (refused is not null || attempt >= 3) address = await source(address, ct);
        }
    }
}

/// <summary>The connection kept failing. What was fetched until then is as good as before.</summary>
public sealed class ConnectionLostException() : ToolException("The connection to YouTube broke off.");
