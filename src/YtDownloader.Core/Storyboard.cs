namespace YtDownloader.Core;

/// <summary>One image sheet of preview frames, covering a stretch of the video.</summary>
public sealed record StoryboardSheet(string Url, double Duration);

/// <summary>Where one preview frame sits: which sheet, and which tile on it.</summary>
public sealed record StoryboardTile(string SheetUrl, int Column, int Row);

/// <summary>
/// YouTube's small preview frames for a video (the ones shown when hovering its seek bar).
/// Frames are packed as tiles on a series of image sheets.
/// </summary>
public sealed record Storyboard(int TileWidth, int TileHeight, int Rows, int Columns, double Fps, IReadOnlyList<StoryboardSheet> Sheets)
{
    /// <summary>Finds the preview frame for a time in the video; null when there are no sheets.</summary>
    public StoryboardTile? Locate(double seconds)
    {
        if (Sheets.Count == 0 || Fps <= 0 || Rows <= 0 || Columns <= 0) return null;
        double sheetStart = 0;
        for (int i = 0; i < Sheets.Count; i++)
        {
            var sheet = Sheets[i];
            bool last = i == Sheets.Count - 1;
            if (seconds < sheetStart + sheet.Duration || last)
            {
                int framesOnSheet = Math.Max(1, Math.Min(Rows * Columns, (int)Math.Ceiling(sheet.Duration * Fps)));
                int index = Math.Clamp((int)((seconds - sheetStart) * Fps), 0, framesOnSheet - 1);
                return new StoryboardTile(sheet.Url, index % Columns, index / Columns);
            }
            sheetStart += sheet.Duration;
        }
        return null;
    }
}
