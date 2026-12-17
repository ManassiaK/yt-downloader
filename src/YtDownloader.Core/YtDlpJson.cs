using System.Globalization;
using System.Text.Json;

namespace YtDownloader.Core;

/// <summary>Reads the JSON that "yt-dlp -J --flat-playlist" prints.</summary>
public static class YtDlpJson
{
    public static ProbeResult Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        return Str(root, "_type") == "playlist"
            ? new ProbeResult(null, ParsePlaylist(root))
            : new ProbeResult(ParseVideo(root), null);
    }

    static MediaInfo ParseVideo(JsonElement e)
    {
        var formats = new List<StreamFormat>();
        Storyboard? storyboard = null;
        if (e.TryGetProperty("formats", out var fs) && fs.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in fs.EnumerateArray())
            {
                var vcodec = Codec(f, "vcodec");
                var acodec = Codec(f, "acodec");
                if (vcodec is null && acodec is null)
                {
                    // Keep the sharpest set of preview frames.
                    if (Str(f, "format_note") == "storyboard" && ParseStoryboard(f) is { } board
                        && board.TileWidth > (storyboard?.TileWidth ?? 0)) storyboard = board;
                    continue;
                }
                formats.Add(new StreamFormat(
                    Str(f, "format_id") ?? "",
                    Str(f, "ext") ?? "",
                    (int?)Num(f, "width"),
                    (int?)Num(f, "height"),
                    Num(f, "fps"),
                    vcodec,
                    acodec,
                    Num(f, "tbr") ?? Num(f, "vbr") ?? Num(f, "abr"),
                    (long?)(Num(f, "filesize") ?? Num(f, "filesize_approx")),
                    Str(f, "protocol") ?? "",
                    Str(f, "dynamic_range"),
                    (int?)Num(f, "audio_channels"),
                    (int)(Num(f, "language_preference") ?? -1),
                    IsPremium: Num(f, "source_preference") >= 90 || (Str(f, "format_note")?.Contains("Premium") ?? false)));
            }
        }

        var chapters = new List<Chapter>();
        if (e.TryGetProperty("chapters", out var cs) && cs.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in cs.EnumerateArray())
            {
                if (Num(c, "start_time") is double s && Num(c, "end_time") is double end)
                    chapters.Add(new Chapter(Str(c, "title") ?? "", s, end));
            }
        }

        var id = Str(e, "id") ?? "";
        return new MediaInfo(
            id,
            Str(e, "title") ?? id,
            Str(e, "channel") ?? Str(e, "uploader"),
            Num(e, "duration"),
            Live(Str(e, "live_status")),
            Str(e, "webpage_url") ?? Str(e, "original_url") ?? "",
            Str(e, "thumbnail"),
            chapters,
            formats,
            storyboard,
            Str(e, "language"),
            ParseSubtitles(e),
            DateOnly.TryParseExact(Str(e, "upload_date"), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null);
    }

    /// <summary>
    /// Lists written subtitles, plus the automatic ones for the language spoken. YouTube also offers
    /// machine translations into some 150 languages; those are left out.
    /// </summary>
    static List<SubtitleTrack> ParseSubtitles(JsonElement e)
    {
        var tracks = new List<SubtitleTrack>();
        void Add(string property, bool automatic, Func<string, bool> wanted)
        {
            if (!e.TryGetProperty(property, out var all) || all.ValueKind != JsonValueKind.Object) return;
            foreach (var track in all.EnumerateObject())
            {
                if (track.Value.ValueKind != JsonValueKind.Array || !wanted(track.Name)) continue;
                var forms = track.Value.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.Object).ToList();
                if (!forms.Any(f => Str(f, "ext") == "json3")) continue;
                var name = forms.Select(f => Str(f, "name")).FirstOrDefault(n => !string.IsNullOrEmpty(n)) ?? track.Name;
                tracks.Add(new SubtitleTrack(track.Name, name.Replace(" (Original)", ""), automatic));
            }
        }
        Add("subtitles", false, code => code != "live_chat");
        var spoken = Str(e, "language") is { } l ? SubtitleTrack.Base(l) : null;
        Add("automatic_captions", true, code => code.EndsWith("-orig") && (spoken is null || SubtitleTrack.Base(code) == spoken));
        return tracks;
    }

    static Storyboard? ParseStoryboard(JsonElement f)
    {
        if (!f.TryGetProperty("fragments", out var fragments) || fragments.ValueKind != JsonValueKind.Array) return null;
        var sheets = new List<StoryboardSheet>();
        foreach (var fragment in fragments.EnumerateArray())
        {
            if (Str(fragment, "url") is string url && Num(fragment, "duration") is double duration)
                sheets.Add(new StoryboardSheet(url, duration));
        }
        int width = (int)(Num(f, "width") ?? 0), height = (int)(Num(f, "height") ?? 0);
        int rows = (int)(Num(f, "rows") ?? 0), columns = (int)(Num(f, "columns") ?? 0);
        double fps = Num(f, "fps") ?? 0;
        if (sheets.Count == 0 || width <= 0 || height <= 0 || rows <= 0 || columns <= 0 || fps <= 0) return null;
        return new Storyboard(width, height, rows, columns, fps, sheets);
    }

    static PlaylistInfo ParsePlaylist(JsonElement e)
    {
        var entries = new List<PlaylistEntry>();
        var seen = new HashSet<string>();
        bool listsPlaylists = false;
        void Add(JsonElement list, bool nested)
        {
            if (!list.TryGetProperty("entries", out var es) || es.ValueKind != JsonValueKind.Array) return;
            foreach (var x in es.EnumerateArray())
            {
                if (x.ValueKind != JsonValueKind.Object) continue;
                // A channel's own link holds its Videos, Live and Shorts tabs, each with videos inside.
                if (Str(x, "_type") == "playlist") { Add(x, nested: true); continue; }
                var id = Str(x, "id") ?? "";
                var url = Str(x, "url") ?? Str(x, "webpage_url");
                if (url is null) continue;
                if (Str(x, "ie_key") == "YoutubeTab") { listsPlaylists = true; continue; }
                // The same video can be on two tabs; a playlist may repeat one on purpose.
                if (!seen.Add(url) && nested) continue;
                entries.Add(new PlaylistEntry(id, Str(x, "title") ?? id, url, Num(x, "duration"), Live(Str(x, "live_status"))));
            }
        }
        Add(e, nested: false);
        var pid = Str(e, "id") ?? "";
        return new PlaylistInfo(pid, Str(e, "title") ?? pid, Str(e, "channel") ?? Str(e, "uploader"), entries, listsPlaylists);
    }

    static LiveState Live(string? status) => status switch
    {
        "is_live" => LiveState.IsLive,
        "was_live" or "post_live" => LiveState.WasLive,
        "is_upcoming" => LiveState.Upcoming,
        _ => LiveState.NotLive,
    };

    static string? Codec(JsonElement e, string name)
    {
        var s = Str(e, name);
        return string.IsNullOrEmpty(s) || s == "none" ? null : s;
    }

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static double? Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
}
