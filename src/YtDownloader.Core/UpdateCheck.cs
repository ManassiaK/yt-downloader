using System.Text.Json;

namespace YtDownloader.Core;

public sealed record NewVersion(Version Version, string Page);

/// <summary>Looks for a newer release on GitHub. Finds nothing while the repository is private.</summary>
public static class UpdateCheck
{
    const string Repository = "ManassiaK/yt-downloader";

    public static async Task<NewVersion?> FindAsync(HttpClient http, Version current, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
            request.Headers.TryAddWithoutValidation("User-Agent", "YtDownloader");
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false), current) : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    /// <summary>Reads GitHub's answer; null when that release isn't newer than the running one.</summary>
    public static NewVersion? Parse(string json, Version current)
    {
        ArgumentNullException.ThrowIfNull(current);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var tag = doc.RootElement.GetProperty("tag_name").GetString();
            var page = doc.RootElement.GetProperty("html_url").GetString();
            if (!Version.TryParse(tag?.TrimStart('v'), out var latest) || page?.StartsWith("https://github.com/", StringComparison.Ordinal) != true) return null;
            static Version Short(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));
            return Short(latest) > Short(current) ? new NewVersion(Short(latest), page) : null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }
}
