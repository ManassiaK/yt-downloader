using System.Text.Json;

namespace YtDownloader.Core;

/// <param name="Page">Where GitHub shows the release.</param>
/// <param name="Installer">Its installation wizard. Null when the release has none that can be checked.</param>
public sealed record NewVersion(Version Version, string Page, PublishedFile? Installer = null);

public sealed record PublishedFile(string Url, string Sha256);

/// <summary>Looks for a newer release on GitHub. An answer that can't be used counts as none.</summary>
public static class UpdateCheck
{
    const string Repository = "ManassiaK/yt-downloader";
    const string InstallerName = "YtDownloader-Setup.exe";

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
            return Short(latest) > Short(current) ? new NewVersion(Short(latest), page, FindInstaller(doc.RootElement)) : null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    static PublishedFile? FindInstaller(JsonElement release)
    {
        const string Hash = "sha256:";
        if (!release.TryGetProperty("assets", out var assets)) return null;
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != InstallerName) continue;
            var url = asset.GetProperty("browser_download_url").GetString();
            var digest = asset.TryGetProperty("digest", out var given) ? given.GetString() : null;
            return url?.StartsWith($"https://github.com/{Repository}/releases/download/", StringComparison.Ordinal) == true
                && digest?.StartsWith(Hash, StringComparison.Ordinal) == true ? new PublishedFile(url, digest[Hash.Length..]) : null;
        }
        return null;
    }
}
