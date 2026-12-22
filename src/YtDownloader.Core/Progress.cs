using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace YtDownloader.Core;

public enum DownloadStage { Starting, Downloading, Cutting, Converting, Finishing, Done }

/// <summary>Progress of one download. Fraction is 0 to 1 across the whole job when known.</summary>
public sealed record DownloadProgress(DownloadStage Stage, double? Fraction = null, double? BytesPerSecond = null, TimeSpan? Eta = null)
{
    /// <summary>How much of the progress bar the download itself takes; the rest is cutting and joining.</summary>
    public const double DownloadShare = 0.95;
}

public static class ProgressLine
{
    public const string Prefix = "YTDL|";

    /// <summary>The template handed to yt-dlp so its progress lines are easy to read back.</summary>
    public const string Template =
        "download:" + Prefix + "%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.total_bytes_estimate)s|%(progress.speed)s|%(progress.eta)s";

    public sealed record Parsed(long Downloaded, long? Total, double? Speed, TimeSpan? Eta);

    public static Parsed? TryParse(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (!line.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var p = line[Prefix.Length..].Split('|');
        if (p.Length < 5 || Num(p[0]) is not double downloaded) return null;
        var total = Num(p[1]) ?? Num(p[2]);
        var eta = Num(p[4]);
        return new Parsed((long)downloaded, total is null ? null : (long)total, Num(p[3]),
            eta is double e && e < TimeSpan.MaxValue.TotalSeconds ? TimeSpan.FromSeconds(e) : null);
    }

    static double? Num(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) && v >= 0 ? v : null;
}

/// <summary>Turns bytes that come in from many connections into progress, with the speed of the last few seconds.</summary>
/// <param name="done">How much is there already, and of how much: in bytes, or in steps when sizes aren't known beforehand.</param>
/// <param name="share">How much of the whole job this is.</param>
/// <param name="inSteps">True when progress is counted with <see cref="Step"/> instead of in bytes.</param>
public sealed class ProgressMeter(long done, long total, double share, IProgress<DownloadProgress>? progress, bool inSteps = false)
{
    static readonly TimeSpan Window = TimeSpan.FromSeconds(5), Interval = TimeSpan.FromMilliseconds(250);
    /// <summary>Longer than this, a time left means nothing to anyone.</summary>
    const double LongestEta = 360000;
    readonly Stopwatch _clock = Stopwatch.StartNew();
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
            speed, speed > 0 && left / speed < LongestEta ? TimeSpan.FromSeconds(Math.Max(0, left / speed)) : null));
    }
}

public static class FileNames
{
    const int MaxLength = 120;
    static readonly SearchValues<char> Invalid = SearchValues.Create(Path.GetInvalidFileNameChars());

    /// <summary>Names Windows keeps for devices, even with an extension after them.</summary>
    static readonly HashSet<string> Reserved = new(
        ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(0, 10).SelectMany(n => new[] { $"COM{n}", $"LPT{n}" }), "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³"],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>Turns a video title into a safe Windows file name, with the range appended for sections.</summary>
    public static string Build(string title, TimeRange? range)
    {
        ArgumentNullException.ThrowIfNull(title);
        var text = new StringBuilder(title.Length);
        bool space = true; // Drops spaces at the start, and runs of them.
        foreach (char c in title)
        {
            if (Invalid.Contains(c) || char.IsWhiteSpace(c))
            {
                if (!space) text.Append(' ');
                space = true;
            }
            else
            {
                text.Append(c);
                space = false;
            }
        }
        var clean = text.ToString().TrimEnd();
        // An emoji takes two characters; half of one makes a name that can't be found again.
        if (clean.Length > MaxLength) clean = clean[..(char.IsHighSurrogate(clean[MaxLength - 1]) ? MaxLength - 1 : MaxLength)];
        clean = clean.TrimEnd('.', ' ');
        if (clean.Length == 0) clean = "video";
        if (Reserved.Contains(clean.Split('.')[0].TrimEnd())) clean = "_" + clean;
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
            var path = Path.Combine(directory, (i == 1 ? name : string.Create(CultureInfo.InvariantCulture, $"{name} ({i})")) + Path.GetExtension(built));
            var subtitlePath = Path.ChangeExtension(path, ".srt");
            if (File.Exists(path) || (subtitles is not null && File.Exists(subtitlePath))) continue;
            try { File.Move(built, path); }
            catch (IOException) when (File.Exists(path)) { continue; } // Another window took the name just now.
            if (subtitles is not null) File.Move(subtitles, subtitlePath, overwrite: true);
            return path;
        }
    }
}
