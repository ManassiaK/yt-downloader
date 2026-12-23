using System.Globalization;
using System.Text.Json;

namespace YtDownloader.Core;

/// <summary>The choices the app remembers between runs.</summary>
/// <param name="SignIn">"firefox" to use the sign-in from there. Older versions knew other browsers and files, which no longer count.</param>
/// <param name="Theme">"light" or "dark" when that was chosen in the app, or null to follow Windows.</param>
/// <param name="PutOff">The new version that "Later" was pressed for, which isn't offered again by itself.</param>
public sealed record AppSettings(string? Folder = null, string? SignIn = null, string? Theme = null, string? PutOff = null)
{
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>Where the app keeps its settings, queue and helper programs.</summary>
    public static string DataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YtDownloader");

    public static string DefaultPath => Path.Combine(DataDirectory, "settings.json");

    /// <summary>Reads settings; a missing or damaged file gives the defaults.</summary>
    public static AppSettings Load(string? path = null)
    {
        try
        {
            path ??= DefaultPath;
            return File.Exists(path) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new() : new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or NotSupportedException or UnauthorizedAccessException)
        {
            return new();
        }
    }

    public void Save(string? path = null)
    {
        try
        {
            path ??= DefaultPath;
            SafeFile.Write(path, JsonSerializer.Serialize(this, Indented));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not being able to remember a setting shouldn't stop a download.
        }
    }

    /// <summary>
    /// Up to version 1.0.2 the app could sign in to YouTube with a copy of a cookies file, which a crash
    /// could leave behind. Whoever has such a file can use the account, so it doesn't stay on the PC.
    /// </summary>
    public static void DeleteOldSignIn(string? directory = null)
    {
        directory = Path.Combine(directory ?? DataDirectory, "sign-in");
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        // The next start tries again.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>Writes small files so that a crash halfway leaves the old one, never half of the new one.</summary>
static class SafeFile
{
    public static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".new";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>
/// Keeps a record of errors nobody expected, so that they can be looked into later. The record is
/// kept small: when it grows too large, the older half goes.
/// </summary>
public static class ErrorLog
{
    const long MaxSize = 256 << 10;
    static readonly Lock Gate = new();

    public static string DefaultPath => Path.Combine(AppSettings.DataDirectory, "errors.log");

    /// <summary>Adds an error to the record. Never throws: a record that can't be written is left out.</summary>
    public static void Write(Exception error, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(error);
        path ??= DefaultPath;
        var entry = string.Create(CultureInfo.InvariantCulture, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}{Environment.NewLine}{error}{Environment.NewLine}{Environment.NewLine}");
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                if (File.Exists(path) && new FileInfo(path).Length > MaxSize)
                {
                    var text = File.ReadAllText(path);
                    SafeFile.Write(path, text[(text.Length / 2)..]);
                }
                File.AppendAllText(path, entry);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
