namespace YtDownloader.Core;

public enum LiveState { NotLive, IsLive, WasLive, Upcoming }

public sealed record Chapter(string Title, double Start, double End);

/// <summary>One stream YouTube offers for a video (video-only, audio-only or both).</summary>
public sealed record StreamFormat(
    string Id,
    string Ext,
    int? Width,
    int? Height,
    double? Fps,
    string? VideoCodec,
    string? AudioCodec,
    double? BitrateKbps,
    long? FileSize,
    string Protocol,
    string? DynamicRange,
    int? AudioChannels,
    int LanguagePreference,
    bool IsPremium = false)
{
    /// <summary>What "1080p" counts: the height of a wide video, the width of an upright one such as a Short.</summary>
    public int? Lines => Width is int w && Height is int h ? Math.Min(w, h) : Height;

    public bool HasVideo => VideoCodec is not null;
    public bool HasAudio => AudioCodec is not null;
    public bool IsHdr => DynamicRange is not null && !DynamicRange.Equals("SDR", StringComparison.OrdinalIgnoreCase);

    /// <summary>Direct (DASH) streams download at full speed; HLS ones are listed but not used.</summary>
    public bool IsDirect => Protocol.StartsWith("http", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True for a stream that comes as numbered fragments instead of one file. YouTube serves a live
    /// stream that way for some hours after it has ended.
    /// </summary>
    public bool IsFragmented => Protocol.Equals("http_dash_segments", StringComparison.OrdinalIgnoreCase);

    public string VideoCodecName => VideoCodec switch
    {
        null => "",
        var c when Is(c, "av01") => "AV1",
        var c when Is(c, "vp09") || Is(c, "vp9") => "VP9",
        var c when Is(c, "avc") => "H.264",
        var c when Is(c, "hev") || Is(c, "hvc") => "HEVC",
        var c => c,
    };

    public string AudioCodecName => AudioCodec switch
    {
        null => "",
        var c when Is(c, "opus") => "Opus",
        var c when Is(c, "mp4a") => "AAC",
        var c => c,
    };

    static bool Is(string codec, string family) => codec.StartsWith(family, StringComparison.OrdinalIgnoreCase);
}

/// <param name="Addresses">
/// Where each stream could be read when the video was looked up, by format id. They stop working
/// after some hours, and then new ones are asked for.
/// </param>
public sealed record MediaInfo(
    string Id,
    string Title,
    string? Channel,
    double? Duration,
    LiveState Live,
    string Url,
    string? Thumbnail,
    IReadOnlyList<Chapter> Chapters,
    IReadOnlyList<StreamFormat> Formats,
    Storyboard? Storyboard = null,
    string? Language = null,
    IReadOnlyList<SubtitleTrack>? Subtitles = null,
    DateOnly? Published = null,
    IReadOnlyDictionary<string, StreamAddress>? Addresses = null);

/// <summary>Works out the section after the start or end time was typed in.</summary>
public static class RangeEdit
{
    /// <summary>
    /// Keeps times that are in order. When the edited time passes the other one, the section moves
    /// there and keeps its length. Null when the times can't make a section of this video.
    /// </summary>
    public static (double Start, double End)? Apply(double start, double end, double previousLength, double duration, bool startEdited)
    {
        if (start < 0 || start >= duration || end <= 0) return null;
        end = Math.Min(end, duration);
        if (end - start < TimeRange.MinLength)
        {
            if (startEdited) end = Math.Min(duration, start + previousLength);
            else start = Math.Max(0, end - previousLength);
        }
        return end - start < TimeRange.MinLength ? null : (start, end);
    }

    /// <summary>A slider moves in whole seconds, except that its far end is the video's real end.</summary>
    public static double Snap(double value, double duration) =>
        value >= duration - 0.5 ? duration : Math.Round(value, MidpointRounding.AwayFromZero);
}

public sealed record PlaylistEntry(string Id, string Title, string Url, double? Duration, LiveState Live = LiveState.NotLive);

/// <param name="ListsPlaylists">True for a page of playlists, such as a channel's Playlists tab. Those are left out of Entries.</param>
public sealed record PlaylistInfo(string Id, string Title, string? Channel, IReadOnlyList<PlaylistEntry> Entries, bool ListsPlaylists = false);

/// <summary>What a pasted link turned out to be: exactly one of Video or Playlist is set.</summary>
public sealed record ProbeResult(MediaInfo? Video, PlaylistInfo? Playlist);

/// <summary>A section of a video, in seconds from its start.</summary>
public sealed record TimeRange(double Start, double End)
{
    /// <summary>An end that means "to the end of the video", used while its exact length isn't known.</summary>
    public const double OpenEnd = 360000;

    /// <summary>The shortest section there can be.</summary>
    internal const double MinLength = 0.1;

    public double Length => End - Start;

    public static TimeRange Create(double start, double end, double? duration = null)
    {
        // The message is shown as it is, so it names no parameter.
        if (start < 0) throw new ArgumentException("Start can't be negative.");
        if (duration is double d)
        {
            if (start >= d) throw new ArgumentException($"The start is past the end of the video, which is {Timecode.Format(d)} long.");
            end = Math.Min(end, d);
        }
        if (end - start < MinLength) throw new ArgumentException("End must be after start.");
        return new TimeRange(start, end);
    }

    /// <summary>
    /// Reads a typed section. An empty box means the beginning or the end; two empty boxes mean the
    /// whole video, which gives no range. The problem says what to correct, or is null.
    /// </summary>
    public static (TimeRange? Range, string? Problem) Read(string? startText, string? endText, double? duration)
    {
        bool hasStart = !string.IsNullOrWhiteSpace(startText), hasEnd = !string.IsNullOrWhiteSpace(endText);
        if (!hasStart && !hasEnd) return (null, null);
        double start = 0, end = OpenEnd;
        if (hasStart && !Timecode.TryParse(startText, out start)) return (null, "Can't read the start");
        if (hasEnd && !Timecode.TryParse(endText, out end)) return (null, "Can't read the end");
        if (duration is double d && start >= d) return (null, "Start is too late");
        if (end - start < MinLength) return (null, "End is before start");
        // Near the very end the listed length, which is in whole seconds, is too coarse to cut by.
        return (new TimeRange(start, duration is double all && end >= all ? OpenEnd : end), null);
    }
}

public enum CutMode
{
    /// <summary>No re-encode. The cut starts on the keyframe at or before the requested start.</summary>
    Lossless,
    /// <summary>Starts on the exact frame. Re-encodes the video of the section.</summary>
    Exact,
}

/// <summary>A failure whose message is meant for the user: it says what went wrong, or what to do about it.</summary>
public class ToolException(string message) : Exception(message);
