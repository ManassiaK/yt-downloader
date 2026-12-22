using System.Globalization;

namespace YtDownloader.Core;

/// <summary>One row of the quality list: a video stream, an audio stream, or both.</summary>
public sealed record QualityOption(string Label, string Detail, StreamFormat? Video, StreamFormat? Audio, string Container, bool IsCompatible)
{
    /// <summary>What the best variable rate of an MP3 comes to for music. It is mostly more than the stream it is made from has.</summary>
    const double Mp3Kbps = 245;

    public bool IsAudioOnly => Video is null;
    /// <summary>The one kind of file whose sound isn't kept as YouTube sends it, which has no MP3.</summary>
    public bool IsMp3 => Container == "mp3";
    /// <summary>The format, for the rows that are there because of it: the one that plays everywhere and the ones with only sound.</summary>
    public string? Tag => IsMp3 ? "MP3" : IsAudioOnly ? Audio!.AudioCodecName : IsCompatible ? Video!.VideoCodecName : null;

    /// <summary>Estimated size of the given number of seconds, from the streams' bitrates.</summary>
    public long EstimateBytes(double seconds)
    {
        double kbps = IsMp3 ? Mp3Kbps : (Video?.BitrateKbps ?? 0) + (Audio?.BitrateKbps ?? 0);
        return (long)(kbps * 1000 / 8 * seconds);
    }
}

/// <summary>The queue is saved with these as numbers, so a new one goes at the end.</summary>
public enum QualityKind { Best, MaxHeight, Compatible, AudioOnly, Mp3 }

/// <summary>A quality choice that can be applied to any video, used for playlists.</summary>
public sealed record QualityPreference(QualityKind Kind, int MaxHeight = 0)
{
    public static readonly QualityPreference Best = new(QualityKind.Best);
}

public static class QualityCatalog
{
    /// <summary>Builds the quality list, best first, ending with audio only, as it is and as MP3.</summary>
    public static IReadOnlyList<QualityOption> Build(MediaInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        var direct = info.Formats.Where(f => f.IsDirect).ToList();
        // "-sr" streams are copies that YouTube enlarged with AI, not a size the video was uploaded in.
        var videos = direct.Where(f => f.HasVideo && !f.HasAudio && f.Height is not null
            && !f.Id.Contains("-sr", StringComparison.OrdinalIgnoreCase)).ToList();
        // "-drc" streams are YouTube's volume-levelled copies, not the original sound.
        var audios = direct.Where(f => f.HasAudio && !f.HasVideo && (f.AudioChannels ?? 2) <= 2
            && !f.Id.Contains("drc", StringComparison.OrdinalIgnoreCase)).ToList();

        var opus = BestAudio(audios, "Opus");
        var aac = BestAudio(audios, "AAC");
        var bestAudio = opus ?? aac;

        var options = new List<QualityOption>();
        foreach (var group in videos.GroupBy(v => v.Lines!.Value).OrderByDescending(g => g.Key))
        {
            var v = group
                .OrderByDescending(f => Math.Round(f.Fps ?? 0))
                .ThenByDescending(f => f.IsHdr)
                // Premium is the same size at a higher bitrate, so it beats a newer codec.
                .ThenByDescending(f => f.IsPremium)
                .ThenByDescending(f => CodecRank(f))
                .ThenByDescending(f => f.BitrateKbps ?? 0)
                .First();
            options.Add(Make(options.Count == 0 ? "Best available" : Res(v), v, bestAudio, false));
        }

        var h264 = videos.Where(f => f.VideoCodecName == "H.264")
            .OrderByDescending(f => f.Lines).ThenByDescending(f => Math.Round(f.Fps ?? 0)).ThenByDescending(f => f.BitrateKbps ?? 0)
            .FirstOrDefault();
        if (h264 is not null && aac is not null)
        {
            var compat = Make(Res(h264), h264, aac, true) with { Detail = "Plays everywhere" };
            int at = options.FindIndex(o => o.Video!.Lines < h264.Lines);
            options.Insert(at < 0 ? options.Count : at, compat);
        }

        if (bestAudio is not null)
        {
            options.Add(new QualityOption("Audio only", "Original sound", null, bestAudio, bestAudio.AudioCodecName == "Opus" ? "opus" : "m4a", false));
            options.Add(new QualityOption("Audio only", "Plays everywhere, re-encoded", null, bestAudio, "mp3", false));
        }

        return options;
    }

    /// <summary>Describes a row so that Resolve picks the same one when the video is read again.</summary>
    public static QualityPreference PreferenceFor(QualityOption option) =>
        option is null ? throw new ArgumentNullException(nameof(option))
        : option.IsMp3 ? new(QualityKind.Mp3)
        : option.IsAudioOnly ? new(QualityKind.AudioOnly)
        : option.IsCompatible ? new(QualityKind.Compatible)
        : new(QualityKind.MaxHeight, option.Video!.Lines ?? 0);

    public static QualityOption Resolve(IReadOnlyList<QualityOption> options, QualityPreference pref)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(pref);
        if (options.Count == 0) throw new ToolException("This video has no downloadable streams.");
        var videoRows = options.Where(o => !o.IsAudioOnly).ToList();
        QualityOption? pick = pref.Kind switch
        {
            QualityKind.AudioOnly => options.FirstOrDefault(o => o.IsAudioOnly && !o.IsMp3),
            QualityKind.Mp3 => options.FirstOrDefault(o => o.IsMp3),
            QualityKind.Compatible => options.FirstOrDefault(o => o.IsCompatible),
            QualityKind.MaxHeight => videoRows.FirstOrDefault(o => !o.IsCompatible && o.Video!.Lines <= pref.MaxHeight) ?? videoRows.LastOrDefault(),
            _ => null,
        };
        return pick ?? options[0];
    }

    static QualityOption Make(string label, StreamFormat v, StreamFormat? a, bool compatible)
    {
        string detail = $"{Res(v)} · {v.VideoCodecName}" + (a is null ? "" : $" + {a.AudioCodecName}");
        string container = v.VideoCodecName == "H.264" && (a is null || a.AudioCodecName == "AAC") ? "mp4" : "mkv";
        return new QualityOption(label, detail, v, a, container, compatible);
    }

    static string Res(StreamFormat v)
    {
        int fps = (int)Math.Round(v.Fps ?? 0);
        return string.Create(CultureInfo.InvariantCulture, $"{v.Lines}p{(fps > 30 ? fps.ToString(CultureInfo.InvariantCulture) : "")}{(v.IsHdr ? " HDR" : "")}{(v.IsPremium ? " Premium" : "")}");
    }

    static int CodecRank(StreamFormat f) => f.VideoCodecName switch { "AV1" => 3, "VP9" => 2, "HEVC" => 1, _ => 0 };

    static StreamFormat? BestAudio(List<StreamFormat> audios, string codec) => audios
        .Where(a => a.AudioCodecName == codec)
        .OrderByDescending(a => a.LanguagePreference)
        .ThenByDescending(a => a.BitrateKbps ?? 0)
        .FirstOrDefault();
}
