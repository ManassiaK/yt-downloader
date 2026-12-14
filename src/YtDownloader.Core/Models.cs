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
    int LanguagePreference)
{
    public bool HasVideo => VideoCodec is not null;
    public bool HasAudio => AudioCodec is not null;
    public bool IsHdr => DynamicRange is not null && !DynamicRange.Equals("SDR", StringComparison.OrdinalIgnoreCase);

    /// <summary>Direct (DASH) streams download at full speed; HLS ones are listed but not used.</summary>
    public bool IsDirect => Protocol.StartsWith("http", StringComparison.OrdinalIgnoreCase);

    public string VideoCodecName => VideoCodec switch
    {
        null => "",
        var c when c.StartsWith("av01") => "AV1",
        var c when c.StartsWith("vp09") || c.StartsWith("vp9") => "VP9",
        var c when c.StartsWith("avc") => "H.264",
        var c when c.StartsWith("hev") || c.StartsWith("hvc") => "HEVC",
        var c => c,
    };

    public string AudioCodecName => AudioCodec switch
    {
        null => "",
        var c when c.StartsWith("opus") => "Opus",
        var c when c.StartsWith("mp4a") => "AAC",
        var c => c,
    };
}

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
    Storyboard? Storyboard = null);

public sealed record PlaylistEntry(string Id, string Title, string Url, double? Duration);

public sealed record PlaylistInfo(string Id, string Title, string? Channel, IReadOnlyList<PlaylistEntry> Entries);

/// <summary>What a pasted link turned out to be: exactly one of Video or Playlist is set.</summary>
public sealed record ProbeResult(MediaInfo? Video, PlaylistInfo? Playlist);

/// <summary>A section of a video, in seconds from its start.</summary>
public sealed record TimeRange(double Start, double End)
{
    public double Length => End - Start;

    public static TimeRange Create(double start, double end, double? duration = null)
    {
        if (start < 0) throw new ArgumentException("Start can't be negative.");
        if (duration is double d && end > d) end = d;
        if (end - start < 0.1) throw new ArgumentException("End must be after start.");
        return new TimeRange(start, end);
    }
}

public enum CutMode
{
    /// <summary>No re-encode. The cut starts on the keyframe at or before the requested start.</summary>
    Lossless,
    /// <summary>Starts on the exact frame. Re-encodes the video of the section.</summary>
    Exact,
}

public class ToolException(string message) : Exception(message);
