namespace YtDownloader.Core;

/// <summary>Fresh addresses of a video's streams, for reading them without yt-dlp.</summary>
public static class StreamSources
{
    public static async Task<Dictionary<string, (string Url, IReadOnlyDictionary<string, string> Headers)>> GetAsync(
        ToolPaths tools, string url, IEnumerable<string> formatIds, CancellationToken ct, string[]? extraArgs = null)
    {
        string[] args =
        [
            .. tools.YtDlpBase, "--no-warnings", "--encoding", "utf-8", "--no-playlist", .. extraArgs ?? [],
            "-f", string.Join(',', formatIds), "--print", "%(format_id)s\t%(url)s\t%(http_headers)j", url,
        ];
        var probe = await ProcessRunner.RunAsync(tools.YtDlp, args, ct: ct);
        if (probe.ExitCode != 0) throw new ToolException(ProcessRunner.LastErrorLine(probe.StdErr));
        return Parse(probe.StdOut);
    }

    /// <summary>Reads "format id, address, headers as JSON" lines, separated by tabs.</summary>
    public static Dictionary<string, (string Url, IReadOnlyDictionary<string, string> Headers)> Parse(string output)
    {
        var result = new Dictionary<string, (string, IReadOnlyDictionary<string, string>)>();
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
            result[parts[0]] = (parts[1], headers);
        }
        return result;
    }
}
