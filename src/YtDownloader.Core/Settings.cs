using System.Text.Json;

namespace YtDownloader.Core;

/// <summary>The choices the app remembers between runs.</summary>
public sealed record AppSettings(string? Folder = null, string? SignIn = null)
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YtDownloader", "settings.json");

    /// <summary>Reads settings; a missing or damaged file gives the defaults.</summary>
    public static AppSettings Load(string? path = null)
    {
        try
        {
            path ??= DefaultPath;
            return File.Exists(path) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new() : new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new();
        }
    }

    public void Save(string? path = null)
    {
        try
        {
            path ??= DefaultPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not being able to remember a setting shouldn't stop a download.
        }
    }
}

/// <summary>
/// How yt-dlp signs in to YouTube, for Premium quality and members-only or age-restricted videos.
/// The app never sees a password: yt-dlp reads the cookies of a browser that is already signed in,
/// or a cookies file the user exported.
/// </summary>
public static class SignIn
{
    public static readonly string[] Browsers = ["firefox", "chrome", "edge", "brave", "opera", "vivaldi"];

    static bool IsBrowser(string? choice) => choice is not null && Browsers.Contains(choice, StringComparer.OrdinalIgnoreCase);

    /// <summary>True when the saved choice is a cookies file rather than a browser.</summary>
    public static bool IsFile(string? choice) => !string.IsNullOrWhiteSpace(choice) && !IsBrowser(choice);

    /// <summary>Chrome and its relatives lock their cookies on Windows, which often keeps yt-dlp out. Firefox doesn't.</summary>
    public static bool IsChromium(string choice) => IsBrowser(choice) && !choice.Equals("firefox", StringComparison.OrdinalIgnoreCase);

    public static string BrowserName(string browser) => char.ToUpperInvariant(browser[0]) + browser[1..].ToLowerInvariant();

    /// <summary>Turns the saved choice (a browser name, a cookies file path, or nothing) into yt-dlp arguments.</summary>
    public static string[] ToArgs(string? choice)
    {
        if (string.IsNullOrWhiteSpace(choice)) return [];
        if (IsBrowser(choice)) return ["--cookies-from-browser", choice.ToLowerInvariant()];
        return ["--cookies", choice];
    }
}
