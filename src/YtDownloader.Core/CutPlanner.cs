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
    /// Stream-copies video for the range, keeping the source's timestamps. A copy can only begin
    /// on a keyframe, so the result starts at or before the requested start; which keyframe the
    /// tool picks can't be predicted reliably, so the real start is read back afterwards.
    /// </summary>
    public static string[] LosslessVideoArgs(string input, string output, TimeRange range) =>
    [
        "-v", "error", "-y", "-ss", Timecode.ForTool(range.Start), "-copyts", "-i", input,
        "-to", Timecode.ForTool(range.End), "-map", "0:v:0", "-c", "copy", output,
    ];

    /// <summary>ffprobe arguments that print the time a cut video really starts at.</summary>
    public static string[] StartTimeProbeArgs(string file) =>
        ["-v", "error", "-show_entries", "format=start_time", "-of", "csv=p=0", file];

    /// <summary>Reads ffprobe's start time. Falls back to the requested start if it is missing or implausible.</summary>
    public static double ParseStartTime(string ffprobeOutput, double requestedStart)
    {
        var text = ffprobeOutput.Trim().TrimEnd(',');
        bool ok = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var t);
        return ok && t >= 0 && t <= requestedStart + 0.05 ? t : requestedStart;
    }

    /// <summary>Re-encodes video so it starts on the exact requested frame.</summary>
    public static string[] ExactVideoArgs(string input, string output, TimeRange range) =>
    [
        "-v", "error", "-y", "-ss", Timecode.ForTool(range.Start), "-i", input,
        "-t", Timecode.ForTool(range.Length), "-map", "0:v:0",
        "-c:v", "libx264", "-crf", "16", "-preset", "medium", output,
    ];

    /// <summary>Stream-copies audio from an exact time. Reads from the file's start, which is cheap for audio.</summary>
    public static string[] AudioArgs(string input, string output, double from, double end) =>
    [
        "-v", "error", "-y", "-i", input, "-ss", Timecode.ForTool(from),
        "-t", Timecode.ForTool(end - from), "-map", "0:a:0", "-c", "copy", output,
    ];

    /// <summary>Joins the cut video and audio without re-encoding.</summary>
    public static string[] MuxArgs(string video, string audio, string output)
    {
        var args = new List<string> { "-v", "error", "-y", "-i", video, "-i", audio, "-map", "0:v:0", "-map", "1:a:0", "-c", "copy" };
        if (output.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) { args.Add("-movflags"); args.Add("+faststart"); }
        args.Add(output);
        return [.. args];
    }

    // ---- Fetching only a slice, straight from the stream's address ----

    /// <summary>
    /// True when fetching just the section should beat downloading the whole video and cutting it.
    /// YouTube paces a slice at a little over playback speed, so a slice takes about as long as
    /// it plays, while a full download runs at 15 MB/s or more. The slice wins for a short
    /// section of a large video, and loses when the whole video is small.
    /// </summary>
    public static bool ShouldFetchSlice(TimeRange? range, long wholeVideoBytes)
    {
        if (range is null || wholeVideoBytes <= 0) return false;
        // Measured: a slice takes about its own playing time plus 20 seconds to get going.
        double sliceSeconds = range.Length * 1.1 + 20;
        double fullSeconds = wholeVideoBytes / 15e6 + 10;
        return sliceSeconds < fullSeconds;
    }

    static List<string> RemoteStart(IReadOnlyDictionary<string, string> headers)
    {
        var args = new List<string> { "-v", "error", "-y" };
        if (headers.Count > 0)
        {
            args.Add("-headers");
            args.Add(string.Concat(headers.Select(h => $"{h.Key}: {h.Value}\r\n")));
        }
        return args;
    }

    /// <summary>Like LosslessVideoArgs, but reads the range over the network and reports progress on stdout.</summary>
    public static string[] SliceVideoArgs(string url, IReadOnlyDictionary<string, string> headers, string output, TimeRange range) =>
    [
        .. RemoteStart(headers), "-ss", Timecode.ForTool(range.Start), "-copyts", "-i", url,
        "-to", Timecode.ForTool(range.End), "-map", "0:v:0", "-c", "copy", "-progress", "pipe:1", "-nostats", output,
    ];

    /// <summary>Like ExactVideoArgs, but reads the range over the network.</summary>
    public static string[] SliceExactVideoArgs(string url, IReadOnlyDictionary<string, string> headers, string output, TimeRange range) =>
    [
        .. RemoteStart(headers), "-ss", Timecode.ForTool(range.Start), "-i", url,
        "-t", Timecode.ForTool(range.Length), "-map", "0:v:0",
        "-c:v", "libx264", "-crf", "16", "-preset", "medium", "-progress", "pipe:1", "-nostats", output,
    ];

    /// <summary>
    /// Fetches audio for the range over the network. The first seek is coarse and lands up to
    /// 30 seconds early; the second trims to the exact time, so only a little extra is fetched.
    /// </summary>
    public static string[] SliceAudioArgs(string url, IReadOnlyDictionary<string, string> headers, string output, double from, double end) =>
    [
        .. RemoteStart(headers), "-ss", Timecode.ForTool(Math.Max(0, from - 30)), "-copyts", "-i", url,
        "-ss", Timecode.ForTool(from), "-to", Timecode.ForTool(end), "-map", "0:a:0", "-c", "copy", output,
    ];

    /// <summary>Reads the bytes written so far from one line of ffmpeg's "-progress" output.</summary>
    public static long? ParseProgressSize(string line) =>
        line.StartsWith("total_size=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(11), out var n) ? n : null;
}
