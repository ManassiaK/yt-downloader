using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace YtDownloader.Core;

/// <summary>One set of subtitles YouTube has for a video.</summary>
public sealed record SubtitleTrack(string Code, string Name, bool Automatic)
{
    /// <summary>Saved in place of a track to mean "whatever suits the video", for playlists.</summary>
    public const string AutoPick = "auto-pick";

    public string Label => Automatic ? $"{Name} (automatic)" : Name;

    /// <summary>Names a track in a saved download; automatic and written tracks can share a language code.</summary>
    public string Key => (Automatic ? "a:" : "w:") + Code;

    /// <summary>Finds a saved choice. Auto-pick prefers written subtitles in the video's own language.</summary>
    public static SubtitleTrack? Find(MediaInfo info, string? key)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (string.IsNullOrEmpty(key)) return null;
        var tracks = info.Subtitles ?? [];
        if (key != AutoPick) return tracks.FirstOrDefault(t => t.Key == key);
        return tracks.FirstOrDefault(t => !t.Automatic && info.Language is not null && Base(t.Code) == Base(info.Language))
            ?? tracks.FirstOrDefault(t => t.Automatic)
            ?? (tracks.Count > 0 ? tracks[0] : null);
    }

    internal static string Base(string code) => code.Split('-')[0].ToLowerInvariant();
}

public sealed record SubtitleCue(double Start, double End, string Text);

public static class Subtitles
{
    /// <summary>Asks yt-dlp for one track only, in YouTube's own timed format.</summary>
    public static string[] Args(ToolPaths tools, string url, SubtitleTrack track, string workDirectory)
    {
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(track);
        return
        [
            .. tools.YtDlpBase, "--no-warnings", "--encoding", "utf-8", "--no-playlist", "--skip-download",
            track.Automatic ? "--write-auto-subs" : "--write-subs",
            "--sub-langs", Regex.Escape(track.Code), "--sub-format", "json3",
            "-P", workDirectory, "-o", "subs.%(ext)s", url,
        ];
    }

    /// <summary>Reads YouTube's timed-text JSON. What doesn't have the expected shape is left out.</summary>
    public static IReadOnlyList<SubtitleCue> Parse(string json)
    {
        var cues = new List<SubtitleCue>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array) return cues;
        foreach (var e in events.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("segs", out var segs) || segs.ValueKind != JsonValueKind.Array) continue;
            if (Number(e, "tStartMs") is not double startMs || Number(e, "dDurationMs") is not double durationMs) continue;
            var text = new StringBuilder();
            foreach (var s in segs.EnumerateArray())
            {
                if (s.ValueKind == JsonValueKind.Object && s.TryGetProperty("utf8", out var u) && u.ValueKind == JsonValueKind.String) text.Append(u.GetString());
            }
            var clean = string.Join('\n', text.ToString().Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0));
            if (clean.Length == 0) continue;
            double start = startMs / 1000;
            cues.Add(new SubtitleCue(start, start + durationMs / 1000, clean));
        }
        return cues;
    }

    static double? Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    /// <summary>
    /// Keeps what is said between two times and counts from the first of them. Automatic
    /// subtitles overlap as they scroll, so there each line ends when the next one starts.
    /// </summary>
    public static IReadOnlyList<SubtitleCue> Cut(IReadOnlyList<SubtitleCue> cues, double from, double to, bool noOverlap)
    {
        ArgumentNullException.ThrowIfNull(cues);
        var result = new List<SubtitleCue>();
        for (int i = 0; i < cues.Count; i++)
        {
            double end = cues[i].End;
            if (noOverlap && i + 1 < cues.Count) end = Math.Min(end, cues[i + 1].Start);
            double s = Math.Max(cues[i].Start, from), e = Math.Min(end, to);
            if (e - s >= 0.05) result.Add(new SubtitleCue(s - from, e - from, cues[i].Text));
        }
        return result;
    }

    public static string ToSrt(IReadOnlyList<SubtitleCue> cues)
    {
        ArgumentNullException.ThrowIfNull(cues);
        var text = new StringBuilder();
        for (int i = 0; i < cues.Count; i++)
        {
            text.Append(i + 1).Append("\r\n")
                .Append(Stamp(cues[i].Start)).Append(" --> ").Append(Stamp(cues[i].End)).Append("\r\n")
                .Append(cues[i].Text.Replace("\n", "\r\n", StringComparison.Ordinal)).Append("\r\n\r\n");
        }
        return text.ToString();
    }

    static string Stamp(double seconds)
    {
        var t = TimeSpan.FromMilliseconds(Math.Round(seconds * 1000));
        return string.Create(CultureInfo.InvariantCulture, $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}");
    }
}
