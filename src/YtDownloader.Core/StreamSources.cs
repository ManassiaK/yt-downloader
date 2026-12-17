namespace YtDownloader.Core;

/// <summary>Fresh addresses of a video's streams, for reading them without yt-dlp.</summary>
public static class StreamSources
{
    public static async Task<Dictionary<string, StreamAddress>> GetAsync(
        ToolPaths tools, string url, IEnumerable<string> formatIds, CancellationToken ct, string[]? extraArgs = null)
    {
        string[] args =
        [
            .. tools.YtDlpBase, "--no-warnings", "--encoding", "utf-8", "--no-playlist", .. extraArgs ?? [],
            "-f", string.Join(',', formatIds), "--print", "%(format_id)s\t%(url)s\t%(http_headers)j", url,
        ];
        var probe = await YtDlpRunner.RunAsync(tools, args, ct: ct);
        if (probe.ExitCode != 0) throw new ToolException(ProcessRunner.LastErrorLine(probe.StdErr));
        return Parse(probe.StdOut);
    }

    /// <summary>Reads "format id, address, headers as JSON" lines, separated by tabs.</summary>
    public static Dictionary<string, StreamAddress> Parse(string output)
    {
        var result = new Dictionary<string, StreamAddress>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('\t');
            if (parts.Length < 2 || !parts[1].StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
            var headers = new Dictionary<string, string>();
            if (parts.Length > 2)
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(parts[2]);
                    foreach (var h in doc.RootElement.EnumerateObject())
                        if (h.Value.ValueKind == System.Text.Json.JsonValueKind.String) headers[h.Name] = h.Value.GetString()!;
                }
                catch (System.Text.Json.JsonException) { }
            }
            result[parts[0]] = new StreamAddress(parts[1], headers);
        }
        return result;
    }

    public static HttpRequestMessage Request(string url, IReadOnlyDictionary<string, string> headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        // No Accept-Encoding: the bytes are used as they come.
        foreach (var h in headers.Where(h => !h.Key.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)))
            request.Headers.TryAddWithoutValidation(h.Key, h.Value);
        return request;
    }

    /// <summary>
    /// Keeps the addresses of one video's streams, and asks for new ones when one is refused. Many
    /// connections can find that out at the same time; they share one new set.
    /// </summary>
    public static Func<string, AddressSource> Renewing(Func<CancellationToken, Task<Dictionary<string, StreamAddress>>> get)
    {
        var gate = new SemaphoreSlim(1, 1);
        Dictionary<string, StreamAddress>? current = null;
        return id => async (refused, ct) =>
        {
            await gate.WaitAsync(ct);
            try
            {
                if (current is null || (refused is not null && ReferenceEquals(current.GetValueOrDefault(id), refused))) current = await get(ct);
                return current.GetValueOrDefault(id) ?? throw new ToolException("The stream's address wasn't returned.");
            }
            finally
            {
                gate.Release();
            }
        };
    }
}
