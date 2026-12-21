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
/// <param name="done">How much is there already, and of how much: in bytes, or in steps when sizes aren't known beforehand.</param>
/// <param name="share">How much of the whole job this is.</param>
/// <param name="inSteps">True when progress is counted with <see cref="Step"/> instead of in bytes.</param>
public sealed class ProgressMeter(long done, long total, double share, IProgress<DownloadProgress>? progress, bool inSteps = false)
{
    static readonly TimeSpan Window = TimeSpan.FromSeconds(5), Interval = TimeSpan.FromMilliseconds(250);
    readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    readonly Queue<(TimeSpan Time, long Bytes)> _recent = new([(TimeSpan.Zero, 0)]);
    readonly Lock _lock = new();
    readonly long _doneBefore = done;
    long _done = done;
    TimeSpan _shown = -Interval;
    long _bytes;

    /// <summary>Counts bytes that came in. Negative when they have to be fetched again.</summary>
    public void Add(int bytes)
    {
        lock (_lock)
        {
            _bytes += bytes;
            if (!inSteps) _done += bytes;
            Report();
        }
    }

    /// <summary>Counts one finished step.</summary>
    public void Step()
    {
        lock (_lock)
        {
            _done++;
            Report();
        }
    }

    void Report()
    {
        var now = _clock.Elapsed;
        if (now - _shown < Interval) return;
        _shown = now;
        while (_recent.Count > 1 && now - _recent.Peek().Time > Window) _recent.Dequeue();
        var (since, before) = _recent.Peek();
        _recent.Enqueue((now, _bytes));
        double speed = Math.Max(0, (_bytes - before) / Math.Max(0.1, (now - since).TotalSeconds));
        // What is left is as large as what came so far, step for step, when it is counted in steps.
        double left = inSteps ? (total - _done) * (_bytes / (double)Math.Max(1, _done - _doneBefore)) : total - _done;
        progress?.Report(new DownloadProgress(DownloadStage.Downloading, total > 0 ? Math.Clamp(_done / (double)total, 0, 1) * share : null,
            speed, speed > 0 && left / speed < 360000 ? TimeSpan.FromSeconds(Math.Max(0, left / speed)) : null));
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
