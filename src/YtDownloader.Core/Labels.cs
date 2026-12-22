using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace YtDownloader.Core;

/// <summary>What a saved file says about itself: title, channel, date, link and chapters.</summary>
public sealed record FileLabels(string Title, string? Channel, DateOnly? Published, string Url, IReadOnlyList<Chapter> Chapters)
{
    /// <param name="from">The time in the video at which the saved file really starts, which can be a little before the section.</param>
    public static FileLabels For(MediaInfo info, TimeRange? range = null, double from = 0)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (range is null) return new(info.Title, info.Channel, info.Published, info.Url, info.Chapters);
        double end = Math.Min(range.End, info.Duration ?? range.End);
        var chapters = new List<Chapter>();
        foreach (var c in info.Chapters)
        {
            // Judged by the section that was asked for, so an early start doesn't bring in a sliver of the chapter before.
            double start = Math.Max(c.Start, range.Start), stop = Math.Min(c.End, end);
            if (stop - start < 1) continue;
            chapters.Add(new Chapter(c.Title, chapters.Count == 0 ? 0 : start - from, stop - from));
        }
        return new($"{info.Title} [{Timecode.Format(range.Start)}-{Timecode.Format(end)}]", info.Channel, info.Published, info.Url, chapters);
    }

    /// <summary>Writes the labels in ffmpeg's own text format. A picture given here is for Ogg files, which have no other place for one.</summary>
    public string ToFfmetadata(byte[]? oggPicture = null)
    {
        var text = new StringBuilder(";FFMETADATA1\n");
        void Tag(string name, string? value)
        {
            if (!string.IsNullOrEmpty(value)) text.Append(name).Append('=').Append(Escape(value)).Append('\n');
        }
        Tag("title", Title);
        Tag("artist", Channel);
        Tag("date", Published?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Tag("comment", Url);
        if (oggPicture is not null) Tag("METADATA_BLOCK_PICTURE", Convert.ToBase64String(PictureBlock(oggPicture)));
        foreach (var c in Chapters)
        {
            text.Append("[CHAPTER]\nTIMEBASE=1/1000\n");
            Tag("START", ((long)Math.Round(c.Start * 1000)).ToString(CultureInfo.InvariantCulture));
            Tag("END", ((long)Math.Round(c.End * 1000)).ToString(CultureInfo.InvariantCulture));
            Tag("title", c.Title);
        }
        return text.ToString();
    }

    static string Escape(string value)
    {
        var text = new StringBuilder();
        foreach (char c in value.ReplaceLineEndings("\n"))
        {
            if (c is '=' or ';' or '#' or '\\' or '\n') text.Append('\\');
            text.Append(c);
        }
        return text.ToString();
    }

    /// <summary>A JPEG as the "front cover" block that Ogg and FLAC files use.</summary>
    static byte[] PictureBlock(byte[] jpeg)
    {
        const string mime = "image/jpeg";
        var block = new byte[32 + mime.Length + jpeg.Length];
        int at = 0;
        void Number(int value) { BinaryPrimitives.WriteInt32BigEndian(block.AsSpan(at), value); at += 4; }
        Number(3); // Front cover.
        Number(mime.Length);
        at += Encoding.ASCII.GetBytes(mime, block.AsSpan(at));
        for (int i = 0; i < 5; i++) Number(0); // No description; width, height, depth and palette are left for the reader to find.
        Number(jpeg.Length);
        jpeg.CopyTo(block, at);
        return block;
    }
}

/// <summary>A file that goes into the saved one, and which of its streams to take: "v:0", "a:0", or empty for all.</summary>
public sealed record FinishInput(string File, string Streams);

/// <summary>Joins finished streams into the file that gets saved, with its labels and cover inside. Only the sound of an MP3 is re-encoded.</summary>
public sealed class Finisher(ToolPaths tools)
{
    /// <summary>Builds the file. Returns what is missing from it, or null: labels are never a reason to lose a download.</summary>
    /// <param name="coverComing">The cover that <see cref="FetchCoverAsync"/> is fetching. Null when the video has none.</param>
    public async Task<string?> RunAsync(IReadOnlyList<FinishInput> inputs, FileLabels labels, Task<string?>? coverComing, string work, string built, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(labels);
        var cover = coverComing is null ? null : await coverComing.ConfigureAwait(false);
        if (cover is not null && await TryAsync(inputs, labels, cover, work, built, ct).ConfigureAwait(false)) return null;
        if (await TryAsync(inputs, labels, null, work, built, ct).ConfigureAwait(false)) return coverComing is null ? null : "the cover couldn't be added";
        var plain = await ProcessRunner.RunAsync(tools.Ffmpeg, Args(inputs, null, null, built), ct: ct).ConfigureAwait(false);
        if (plain.ExitCode != 0) throw new ToolException(ProcessRunner.LastErrorLine(plain.StdErr));
        return "the title and cover couldn't be added";
    }

    async Task<bool> TryAsync(IReadOnlyList<FinishInput> inputs, FileLabels labels, string? cover, string work, string built, CancellationToken ct)
    {
        var picture = cover is not null && IsOgg(built) ? await File.ReadAllBytesAsync(cover, ct).ConfigureAwait(false) : null;
        var text = Path.Combine(work, "labels.txt");
        await File.WriteAllTextAsync(text, labels.ToFfmetadata(picture), new UTF8Encoding(false), ct).ConfigureAwait(false);
        return (await ProcessRunner.RunAsync(tools.Ffmpeg, Args(inputs, text, cover, built), ct: ct).ConfigureAwait(false)).ExitCode == 0;
    }

    static bool IsOgg(string file) => file.EndsWith(".opus", StringComparison.OrdinalIgnoreCase);
    static bool IsMp3(string file) => file.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase);
    static bool IsMp4(string file) =>
        Path.GetExtension(file).Equals(".mp4", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(file).Equals(".m4a", StringComparison.OrdinalIgnoreCase);

    /// <summary>Builds the ffmpeg command. Every file type keeps its cover in its own way.</summary>
    public static string[] Args(IReadOnlyList<FinishInput> inputs, string? labels, string? cover, string output)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var args = new List<string> { "-v", "error", "-y" };
        foreach (var input in inputs) args.AddRange(["-i", input.File]);
        if (labels is not null) args.AddRange(["-f", "ffmetadata", "-i", labels]);
        bool coverStream = cover is not null && (IsMp4(output) || IsMp3(output));
        if (coverStream) args.AddRange(["-i", cover!]);

        for (int i = 0; i < inputs.Count; i++)
            args.AddRange(["-map", inputs[i].Streams.Length == 0 ? $"{i}" : $"{i}:{inputs[i].Streams}"]);
        if (coverStream) args.AddRange(["-map", $"{inputs.Count + (labels is null ? 0 : 1)}:v:0"]);
        if (labels is not null) args.AddRange(["-map_metadata", $"{inputs.Count}", "-map_chapters", $"{inputs.Count}"]);
        args.AddRange(["-c", "copy"]);
        // The best variable rate, so that as little as possible is lost. Windows and older players want labels of version 3.
        if (IsMp3(output)) args.AddRange(["-c:a", "libmp3lame", "-q:a", "0", "-id3v2_version", "3"]);
        if (coverStream) args.AddRange([$"-disposition:v:{inputs.Count(i => i.Streams.StartsWith('v'))}", "attached_pic"]);
        else if (cover is not null && !IsOgg(output))
            args.AddRange(["-attach", cover, "-metadata:s:t", "mimetype=image/jpeg", "-metadata:s:t", "filename=cover.jpg"]);
        // Without this an MP3 says its picture is of some other kind, and not every player shows that one.
        if (coverStream && IsMp3(output)) args.AddRange(["-metadata:s:v", "comment=Cover (front)"]);
        if (IsMp4(output)) args.AddRange(["-movflags", "+faststart"]);
        args.Add(output);
        return [.. args];
    }

    /// <summary>
    /// Saves the video's cover as a JPEG, because YouTube's WebP isn't shown by most players. Null when
    /// it can't be had. Meant to be started early, so that it is there by the time the streams are.
    /// </summary>
    public async Task<string?> FetchCoverAsync(string url, string work, CancellationToken ct)
    {
        var file = Path.Combine(work, "cover.jpg");
        if (File.Exists(file)) return file;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var result = await ProcessRunner.RunAsync(tools.Ffmpeg, ["-v", "error", "-y", "-i", url, "-frames:v", "1", "-q:v", "2", file], ct: limit.Token).ConfigureAwait(false);
            return result.ExitCode == 0 && File.Exists(file) && new FileInfo(file).Length > 0 ? file : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
