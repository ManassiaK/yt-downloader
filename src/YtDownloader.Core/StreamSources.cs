using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace YtDownloader.Core;

/// <summary>Where a stream can be read. YouTube's addresses stop working after some hours.</summary>
public sealed partial record StreamAddress(string Url, IReadOnlyDictionary<string, string> Headers)
{
    /// <summary>True when the address says it stops working before the given time. Addresses that don't say are taken to work.</summary>
    public bool ExpiresBefore(DateTimeOffset time)
    {
        var match = Expiry().Match(Url);
        return match.Success
            && long.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            && seconds < time.ToUnixTimeSeconds();
    }

    /// <summary>YouTube puts the time an address stops working in it, as "expire=…" or "/expire/…".</summary>
    [GeneratedRegex(@"[?&/]expire[=/](\d{1,12})(?:[&/]|$)")]
    private static partial Regex Expiry();
}

/// <summary>Gives a stream's address, or a fresh one when the address that was refused is passed in.</summary>
public delegate Task<StreamAddress> AddressSource(StreamAddress? refused, CancellationToken ct);

/// <summary>Fresh addresses of a video's streams, for reading them without yt-dlp.</summary>
public static class StreamSources
{
    /// <summary>How long a known address must still work for, to be used instead of asking for a new one.</summary>
    static readonly TimeSpan Margin = TimeSpan.FromMinutes(30);

    public static async Task<Dictionary<string, StreamAddress>> GetAsync(
        ToolPaths tools, string url, IEnumerable<string> formatIds, CancellationToken ct, string[]? extraArgs = null)
    {
        ArgumentNullException.ThrowIfNull(tools);
        string[] args =
        [
            .. tools.YtDlpBase, "--no-warnings", "--encoding", "utf-8", "--no-playlist", .. extraArgs ?? [],
            "-f", string.Join(',', formatIds), "--print", "%(format_id)s\t%(url)s\t%(http_headers)j", url,
        ];
        var probe = await YtDlpRunner.RunAsync(tools, args, ct: ct).ConfigureAwait(false);
        if (probe.ExitCode != 0) throw new ToolException(ProcessRunner.LastErrorLine(probe.StdErr));
        return Parse(probe.StdOut);
    }

    /// <summary>Reads "format id, address, headers as JSON" lines, separated by tabs.</summary>
    public static Dictionary<string, StreamAddress> Parse(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var result = new Dictionary<string, StreamAddress>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('\t');
            if (parts.Length < 2 || !parts[1].StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
            IReadOnlyDictionary<string, string> headers = new Dictionary<string, string>();
            if (parts.Length > 2)
            {
                try
                {
                    using var doc = JsonDocument.Parse(parts[2]);
                    headers = ReadHeaders(doc.RootElement);
                }
                catch (JsonException) { } // Without them the stream may still be read.
            }
            result[parts[0]] = new StreamAddress(parts[1], headers);
        }
        return result;
    }

    /// <summary>Reads a JSON object of header names and values. What isn't text is left out.</summary>
    internal static Dictionary<string, string> ReadHeaders(JsonElement element)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (element.ValueKind != JsonValueKind.Object) return headers;
        foreach (var h in element.EnumerateObject())
            if (h.Value.ValueKind == JsonValueKind.String) headers[h.Name] = h.Value.GetString()!;
        return headers;
    }

    /// <summary>
    /// The addresses that came with a video when it was looked up, if they cover every wanted stream
    /// and still work for a while. Null when new ones have to be asked for anyway.
    /// </summary>
    public static IReadOnlyDictionary<string, StreamAddress>? Usable(IReadOnlyDictionary<string, StreamAddress>? known, IEnumerable<string> formatIds)
    {
        if (known is null) return null;
        var until = DateTimeOffset.UtcNow + Margin;
        return formatIds.All(id => known.TryGetValue(id, out var a) && !a.ExpiresBefore(until)) ? known : null;
    }

    public static HttpRequestMessage Request(string url, IReadOnlyDictionary<string, string> headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        // No Accept-Encoding: the bytes are used as they come.
        foreach (var h in headers)
        {
            if (!h.Key.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)) request.Headers.TryAddWithoutValidation(h.Key, h.Value);
        }
        return request;
    }

    /// <summary>
    /// Keeps the addresses of one video's streams, and asks for new ones when one is refused or
    /// missing. Many connections can find that out at the same time; they share one new set.
    /// </summary>
    /// <param name="known">Addresses to start with, such as those that came with the video when it was looked up.</param>
    public static Func<string, AddressSource> Renewing(
        Func<CancellationToken, Task<Dictionary<string, StreamAddress>>> get, IReadOnlyDictionary<string, StreamAddress>? known = null)
    {
        ArgumentNullException.ThrowIfNull(get);
        var gate = new SemaphoreSlim(1, 1);
        var current = known;
        return id => async (refused, ct) =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var address = current?.GetValueOrDefault(id);
                if (address is null || (refused is not null && ReferenceEquals(address, refused)))
                {
                    current = await get(ct).ConfigureAwait(false);
                    address = current.GetValueOrDefault(id);
                }
                return address ?? throw new ToolException("The stream's address wasn't returned.");
            }
            finally
            {
                gate.Release();
            }
        };
    }
}
