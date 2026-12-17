using System.Globalization;

namespace YtDownloader.Core;

public enum DownloadStage { Starting, Downloading, Cutting, Finishing, Done }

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

/// <summary>Turns bytes that come in from many connections into progress, with the speed of the last few seconds.</summary>
/// <param name="share">How much of the whole job this is.</param>
public sealed class ProgressMeter(long done, long total, double share, IProgress<DownloadProgress>? progress)
{
    static readonly TimeSpan Window = TimeSpan.FromSeconds(5), Interval = TimeSpan.FromMilliseconds(250);
    readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    readonly Queue<(TimeSpan Time, long Done)> _recent = new([(TimeSpan.Zero, done)]);
    readonly Lock _lock = new();
    TimeSpan _shown = -Interval;

    public void Add(int bytes)
    {
        lock (_lock)
        {
            done += bytes;
            var now = _clock.Elapsed;
            if (now - _shown < Interval) return;
            _shown = now;
            while (_recent.Count > 1 && now - _recent.Peek().Time > Window) _recent.Dequeue();
            var (since, before) = _recent.Peek();
            _recent.Enqueue((now, done));
            double speed = Math.Max(0, (done - before) / Math.Max(0.1, (now - since).TotalSeconds));
            progress?.Report(new DownloadProgress(DownloadStage.Downloading, total > 0 ? Math.Clamp(done / (double)total, 0, 1) * share : null,
                speed, speed > 0 ? TimeSpan.FromSeconds((total - done) / speed) : null));
        }
    }
}

public static class FileNames
{
    /// <summary>Turns a video title into a safe Windows file name, with the range appended for sections.</summary>
    public static string Build(string title, TimeRange? range)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(title.Select(c => invalid.Contains(c) ? ' ' : c).ToArray());
        clean = string.Join(' ', clean.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        // An emoji takes two characters; half of one makes a name that can't be found again.
        if (clean.Length > 120) clean = clean[..(char.IsHighSurrogate(clean[119]) ? 119 : 120)];
        clean = clean.TrimEnd('.', ' ');
        if (clean.Length == 0) clean = "video";
        if (range is not null)
            clean += $" [{Timecode.Format(range.Start).Replace(':', '.')}-{Timecode.Format(range.End).Replace(':', '.')}]";
        return clean;
    }

    /// <summary>
    /// Moves a finished file, and its subtitles if it has any, into the save folder. Both get the same
    /// name, with " (2)", " (3)"... when either is taken, so no earlier download is overwritten.
    /// </summary>
    public static string Publish(string directory, string name, string built, string? subtitles = null)
    {
        for (int i = 1; ; i++)
        {
            var path = Path.Combine(directory, (i == 1 ? name : $"{name} ({i})") + Path.GetExtension(built));
            var subtitlePath = Path.ChangeExtension(path, ".srt");
            if (File.Exists(path) || (subtitles is not null && File.Exists(subtitlePath))) continue;
            try { File.Move(built, path); }
            catch (IOException) when (File.Exists(path)) { continue; } // Another window took the name just now.
            if (subtitles is not null) File.Move(subtitles, subtitlePath, overwrite: true);
            return path;
        }
    }
}
