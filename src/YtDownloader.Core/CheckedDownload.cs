using System.Security.Cryptography;

namespace YtDownloader.Core;

/// <summary>Downloads programs, and keeps one only if it matches its published checksum.</summary>
static class CheckedDownload
{
    /// <param name="name">What the user knows it as.</param>
    /// <param name="findSum">Finds the SHA-256 it has to have.</param>
    /// <param name="patience">A download that brings nothing for this long has broken off.</param>
    /// <param name="percent">Is told how much has arrived.</param>
    /// <param name="tryAgain">What the user does to try again, such as "restart this app".</param>
    public static async Task FetchAsync(HttpClient http, string name, string url, Func<CancellationToken, Task<string>> findSum,
        string destination, TimeSpan patience, Action<int>? percent, string tryAgain, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temp = destination + ".download";
        try
        {
            var expected = await findSum(ct).ConfigureAwait(false);

            using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                long? total = response.Content.Headers.ContentLength;
                var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using (source.ConfigureAwait(false))
                {
                    var file = File.Create(temp);
                    await using (file.ConfigureAwait(false))
                    {
                        var buffer = new byte[1 << 17];
                        long done = 0;
                        int read, shown = -1;
                        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        quiet.CancelAfter(patience);
                        while ((read = await source.ReadAsync(buffer, quiet.Token).ConfigureAwait(false)) > 0)
                        {
                            quiet.CancelAfter(Timeout.InfiniteTimeSpan); // Only waiting for the network counts, not for the disk.
                            await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                            done += read;
                            int now = total > 0 ? (int)(done * 100 / total.Value) : 0;
                            if (now != shown) percent?.Invoke(now);
                            shown = now;
                            quiet.CancelAfter(patience);
                        }
                    }
                }
            }

            if (!await MatchesAsync(temp, expected, ct).ConfigureAwait(false))
                throw new ToolException($"What was downloaded for {name} didn't match its checksum, so it was discarded. To try again, {tryAgain}.");
            File.Move(temp, destination, overwrite: true);
        }
        // A request that gets no answer in time is cancelled by the client itself, which is a failure and not a cancel.
        catch (Exception ex) when (ex is HttpRequestException or HttpIOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new ToolException($"Couldn't download {name}. Check your internet connection, then {tryAgain}.");
        }
        finally
        {
            TryDelete(temp);
        }
    }

    public static async Task<bool> MatchesAsync(string path, string sha256, CancellationToken ct)
    {
        var file = File.OpenRead(path);
        await using (file.ConfigureAwait(false))
            return Convert.ToHexString(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false)).Equals(sha256, StringComparison.OrdinalIgnoreCase);
    }

    public static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
