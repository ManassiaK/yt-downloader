using System.Globalization;

namespace YtDownloader.Core;

public static class Timecode
{
    /// <summary>Reads "75", "12:30", "1:02:03" or "1:02:03.5" as seconds.</summary>
    public static bool TryParse(string? text, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split(':');
        if (parts.Length > 3) return false;
        double total = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            bool last = i == parts.Length - 1;
            var style = last ? NumberStyles.AllowDecimalPoint : NumberStyles.None;
            if (!double.TryParse(parts[i], style, CultureInfo.InvariantCulture, out var value)) return false;
            if ((i > 0 && value >= 60) || !double.IsFinite(value)) return false;
            total = total * 60 + value;
        }
        seconds = total;
        return true;
    }

    /// <summary>Formats seconds as h:mm:ss.</summary>
    public static string Format(double seconds)
    {
        var t = double.IsFinite(seconds) ? (long)Math.Floor(Math.Clamp(seconds, 0, TimeRange.OpenEnd * 100)) : 0;
        return string.Create(CultureInfo.InvariantCulture, $"{t / 3600}:{t % 3600 / 60:00}:{t % 60:00}");
    }

    /// <summary>Invariant seconds with microsecond precision, for ffmpeg and ffprobe arguments.</summary>
    public static string ForTool(double seconds) => seconds.ToString("0.######", CultureInfo.InvariantCulture);
}
