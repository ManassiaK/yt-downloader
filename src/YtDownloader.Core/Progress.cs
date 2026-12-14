using System.Globalization;

namespace YtDownloader.Core;

public enum DownloadStage { Starting, Downloading, Cutting, Done }

/// <summary>Progress of one download. Fraction is 0 to 1 across the whole job when known.</summary>
public sealed record DownloadProgress(DownloadStage Stage, double? Fraction = null, double? BytesPerSecond = null, TimeSpan? Eta = null);

public static class ProgressLine
{
    public const string Prefix = "YTDL|";

    /// <summary>The template handed to yt-dlp so its progress lines are easy to read back.</summary>
    public const string Template =
        "download:" + Prefix + "%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.total_bytes_estimate)s|%(progress.speed)s|%(progress.eta)s";

    public sealed record Parsed(long Downloaded, long? Total, double? Speed, TimeSpan? Eta);

    public static Parsed? TryParse(string line)
    {
        if (!line.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var p = line[Prefix.Length..].Split('|');
        if (p.Length < 5 || Num(p[0]) is not double downloaded) return null;
        var total = Num(p[1]) ?? Num(p[2]);
        var eta = Num(p[4]);
        return new Parsed((long)downloaded, total is null ? null : (long)total, Num(p[3]), eta is null ? null : TimeSpan.FromSeconds(eta.Value));
    }

    static double? Num(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
}

public static class FileNames
{
    /// <summary>Turns a video title into a safe Windows file name, with the range appended for sections.</summary>
    public static string Build(string title, TimeRange? range)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(title.Select(c => invalid.Contains(c) ? ' ' : c).ToArray());
        clean = string.Join(' ', clean.Split(' ', StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.');
        if (clean.Length > 120) clean = clean[..120].TrimEnd();
        if (clean.Length == 0) clean = "video";
        if (range is not null)
            clean += $" [{Timecode.Format(range.Start).Replace(':', '.')}-{Timecode.Format(range.End).Replace(':', '.')}]";
        return clean;
    }

    /// <summary>Returns the path, or the same name with " (2)", " (3)"... if it's taken.</summary>
    public static string Unique(string directory, string name, string ext)
    {
        var path = Path.Combine(directory, $"{name}.{ext}");
        for (int i = 2; File.Exists(path); i++) path = Path.Combine(directory, $"{name} ({i}).{ext}");
        return path;
    }
}
