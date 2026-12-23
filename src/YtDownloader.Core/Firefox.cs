namespace YtDownloader.Core;

/// <summary>
/// Signing in to YouTube, for private, members-only and age-restricted videos: yt-dlp reads the cookies of
/// Firefox, in which the user is signed in already. The app never sees a password. It is only Firefox because
/// Chrome and its relatives lock and encrypt their cookies on Windows, which keeps yt-dlp out.
/// </summary>
public static class Firefox
{
    /// <summary>What yt-dlp calls it, and what the settings hold when it is used.</summary>
    public const string Name = "firefox";

    /// <summary>
    /// Whether there are cookies to read. They are looked for where yt-dlp does it: Firefox from its own
    /// installer, and the one from the Microsoft Store.
    /// </summary>
    /// <param name="roaming">The user's roaming app data. Null for the real one.</param>
    /// <param name="local">The user's local app data. Null for the real one.</param>
    public static bool HasCookies(string? roaming = null, string? local = null)
    {
        roaming ??= Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        local ??= Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string profiles = Path.Combine("Mozilla", "Firefox", "Profiles");
        return HasProfile(Path.Combine(roaming, profiles))
            || HasProfile(Path.Combine(local, "Packages", "Mozilla.Firefox_n80bbvh6b1yt2", "LocalCache", "Roaming", profiles));
    }

    static bool HasProfile(string folder)
    {
        try { return Directory.Exists(folder) && Directory.EnumerateDirectories(folder).Any(d => File.Exists(Path.Combine(d, "cookies.sqlite"))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
