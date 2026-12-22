using System.Globalization;

namespace YtDownloader.Core;

/// <summary>
/// Builds the ffmpeg and ffprobe commands for cutting a section out of downloaded streams.
/// Video and audio are cut separately: cutting both in one stream-copy pass leaves several
/// seconds of sound before the picture starts, because audio can only be seeked coarsely.
/// </summary>
public static class CutPlanner
{
    /// <summary>
    /// A section that reaches the listed end of the video is cut to the end of its streams instead.
    /// The listed length is often in whole seconds, and the streams run a little past it.
    /// </summary>
    public static TimeRange ToTheEnd(TimeRange range, double? duration)
    {
        ArgumentNullException.ThrowIfNull(range);
        return duration is double d && range.End >= d - 0.001 && range.End < TimeRange.OpenEnd ? range with { End = TimeRange.OpenEnd } : range;
    }

    /// <summary>
    /// Stream-copies video for the range, keeping the source's timestamps. A copy can only begin
    /// on a keyframe, so the result starts at or before the requested start; which keyframe the
    /// tool picks can't be predicted reliably, so the real start is read back afterwards.
    /// </summary>
    /// <param name="seek">False for a file that begins where the cut should: there is nothing to skip, and no index to find it by.</param>
    public static string[] LosslessVideoArgs(string input, string output, TimeRange range, bool seek = true)
    {
        ArgumentNullException.ThrowIfNull(range);
        return
        [
            "-v", "error", "-y", .. seek ? new[] { "-ss", Timecode.ForTool(range.Start) } : [], "-copyts", "-i", input,
            "-to", Timecode.ForTool(range.End), "-map", "0:v:0", "-c", "copy", output,
        ];
    }

    /// <summary>ffprobe arguments that print the time a file starts at and its duration, as "start,duration".</summary>
    public static string[] SpanProbeArgs(string file) =>
        ["-v", "error", "-show_entries", "format=start_time,duration", "-of", "csv=p=0", file];

    static double Field(string ffprobeOutput, int index) =>
        double.TryParse(ffprobeOutput.Trim().Split(',').ElementAtOrDefault(index), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : double.NaN;

    /// <summary>Reads the start time. Falls back to the requested start if it is missing or implausible.</summary>
    public static double ParseStartTime(string span, double requestedStart)
    {
        double t = Field(span, 0);
        return t >= 0 && t <= requestedStart + 0.05 ? t : requestedStart;
    }

    /// <summary>
    /// Reads the times at which a file that keeps its video's own times starts and ends. There the
    /// "duration" is the time it ends at. Throws when they are missing.
    /// </summary>
    public static (double Start, double End) ParseSpan(string span)
    {
        double start = Field(span, 0), end = Field(span, 1);
        return start >= 0 && end > start ? (start, end) : throw new ToolException("A part of the stream doesn't say which time it holds.");
    }

    /// <summary>
    /// ffprobe arguments that print the time and length of every packet of a small file. A WebM
    /// fragment doesn't say how long it is, so what is in it has to.
    /// </summary>
    public static string[] PacketProbeArgs(string file) =>
        ["-v", "error", "-show_entries", "packet=pts_time,duration_time", "-of", "csv=p=0", file];

    /// <summary>Reads from that the times at which a file starts and ends. Throws when they are missing.</summary>
    public static (double Start, double End) ParsePackets(string packets)
    {
        ArgumentNullException.ThrowIfNull(packets);
        double start = double.PositiveInfinity, last = double.NegativeInfinity, length = double.NaN;
        int count = 0;
        foreach (var line in packets.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            double time = Field(line, 0);
            if (!double.IsFinite(time)) continue;
            count++;
            start = Math.Min(start, time);
            if (time >= last) (last, length) = (time, Field(line, 1));
        }
        // A last picture without a length lasts as long as the others do on average.
        if (!(length > 0)) length = count > 1 ? (last - start) / (count - 1) : 0;
        return count > 0 && start >= 0 && last + length > start ? (start, last + length) : throw new ToolException("A part of the stream doesn't say which time it holds.");
    }

    /// <summary>Throws when a cut starts too late or stops too early. A stream can be a little shorter than its video.</summary>
    public static void CheckComplete(string span, double start, double duration)
    {
        if (!(Field(span, 0) <= start + 1 && Field(span, 1) >= duration - 5)) throw new ToolException("Part of the section is missing.");
    }

    /// <summary>Re-encodes video so it starts on the exact requested frame.</summary>
    public static string[] ExactVideoArgs(string input, string output, TimeRange range)
    {
        ArgumentNullException.ThrowIfNull(range);
        return
        [
            "-v", "error", "-y", "-ss", Timecode.ForTool(range.Start), "-i", input,
            "-t", Timecode.ForTool(range.Length), "-map", "0:v:0",
            "-c:v", "libx264", "-crf", "16", "-preset", "medium", output,
        ];
    }

    /// <summary>
    /// Stream-copies audio from an exact time. The first seek is coarse and lands up to 30 seconds
    /// early; the second trims to the exact time, so nothing far from the section is read.
    /// </summary>
    /// <param name="seek">False for a file that begins shortly before the cut: there the first seek has no index to go by.</param>
    public static string[] AudioArgs(string input, string output, double from, double end, bool seek = true) =>
    [
        "-v", "error", "-y", .. seek ? new[] { "-ss", Timecode.ForTool(Math.Max(0, from - 30)) } : [], "-copyts", "-i", input,
        "-ss", Timecode.ForTool(from), "-to", Timecode.ForTool(end), "-map", "0:a:0", "-c", "copy", output,
    ];

    // ---- Finding a section in a stream that isn't downloaded yet ----

    /// <summary>How much earlier than asked to begin. Sound is small, and has to reach back to wherever the picture starts.</summary>
    static double LeadIn(bool sound) => sound ? 300 : 10;

    /// <summary>
    /// The times to look up to find a section: one before it, and two after it, in case the keyframes
    /// are far apart. Each takes a second or so, and they can be looked up at the same time.
    /// </summary>
    public static double[] PlacesToFind(bool sound, TimeRange range)
    {
        ArgumentNullException.ThrowIfNull(range);
        return [Math.Max(0, range.Start - LeadIn(sound)), range.End + 10, range.End + 60];
    }

    /// <summary>ffprobe arguments that print the time and place of the packet that a seek to a time lands on.</summary>
    public static string[] PlaceProbeArgs(StreamAddress address, bool sound, double time)
    {
        ArgumentNullException.ThrowIfNull(address);
        string[] headers = address.Headers.Count == 0 ? [] : ["-headers", string.Concat(address.Headers.Select(h => $"{h.Key}: {h.Value}\r\n"))];
        return
        [
            "-v", "error", .. headers, "-select_streams", sound ? "a:0" : "v:0",
            "-read_intervals", Timecode.ForTool(time) + "%+#1",
            "-show_entries", "packet=pts_time,pos", "-of", "csv=p=0", address.Url,
        ];
    }

    /// <summary>
    /// Reads from that which bytes hold the section. Where the answer isn't clear, the part reaches to
    /// the beginning or the end of the stream, so that it always holds at least the section.
    /// </summary>
    public static ByteRange ParsePlaces(string ffprobeOutput, TimeRange range)
    {
        ArgumentNullException.ThrowIfNull(ffprobeOutput);
        ArgumentNullException.ThrowIfNull(range);
        const long Spare = 1 << 20;
        long before = 0, after = long.MaxValue - Spare;
        foreach (var line in ffprobeOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(',');
            if (parts.Length < 2 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var time)
                || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var place)) continue;
            if (time <= range.Start) before = Math.Max(before, place);
            if (time >= range.End) after = Math.Min(after, place);
        }
        return new ByteRange(Math.Max(0, before - Spare), after + Spare);
    }
}
