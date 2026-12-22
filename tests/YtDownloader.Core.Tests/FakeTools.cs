using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using YtDownloader.Core;

namespace YtDownloader.Core.Tests;

/// <summary>
/// Plays yt-dlp, ffmpeg and ffprobe. The app starts them as programs, so this is one: the tests' own
/// exe, which tells from its arguments who it should be. That way a whole download can be tested
/// without YouTube, and on a PC without ffmpeg.
/// </summary>
/// <remarks>
/// A fake media file begins with "SPAN start,end RATE bytes-per-second", and may only hold zeros where
/// nothing was fetched. What fake ffmpeg makes says how it was made: its arguments and what its inputs held.
/// </remarks>
static class FakeTools
{
    /// <summary>In a cover's address, or in a video's title: ffmpeg fails when it meets it.</summary>
    public const string Broken = "BROKEN";
    /// <summary>In a stream: no ffmpeg command that reads it works.</summary>
    public const string Unreadable = "UNREADABLE";

    public static string Exe { get; } = Path.Combine(AppContext.BaseDirectory, "YtDownloader.Core.Tests.exe");

    static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Console.Out.Encoding is UTF8Encoding ? Console.OutputEncoding : new UTF8Encoding(false);
        if (args is ["--js-runtimes", var scenario, ..]) return await YtDlpAsync(scenario, args);
        if (args is ["-version"] or ["--version"]) { Console.WriteLine("fake 99.1"); return 0; }
        if (args is ["-U"]) return Update();
        if (args is ["say", var said, var complaint, var code])
        {
            Console.WriteLine(said);
            await Console.Error.WriteLineAsync(complaint);
            return int.Parse(code, CultureInfo.InvariantCulture);
        }
        return args.Contains("-show_entries") ? Ffprobe(args) : Ffmpeg(args);
    }

    static string? After(string[] args, string name) => Array.IndexOf(args, name) is var i and >= 0 ? args[i + 1] : null;

    static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }

    /// <summary>What it answers is in the scenario's folder, and so is a list of what it was asked.</summary>
    static async Task<int> YtDlpAsync(string scenario, string[] args)
    {
        string At(string name) => Path.Combine(scenario, name);
        bool fromStart = args.Contains("--live-from-start");
        string kind = args.Contains("-J") ? "video" : args.Contains("--print") ? "addresses" : args.Contains("--skip-download") ? "subtitles" : "download";
        if (fromStart) kind += "-from-start";
        var calls = Directory.CreateDirectory(At("calls")).FullName;
        await File.WriteAllLinesAsync(Path.Combine(calls, $"{DateTime.UtcNow.Ticks} {Guid.NewGuid():N} {kind}"), args);
        if (File.Exists(At(kind + ".error"))) return Fail(await File.ReadAllTextAsync(At(kind + ".error")));

        if (args.Contains("-J") || args.Contains("--print"))
        {
            Console.Write(await File.ReadAllTextAsync(At(kind + ".txt")));
            return 0;
        }
        var folder = After(args, "-P")!;
        foreach (var file in Directory.GetFiles(At(kind)))
        {
            File.Copy(file, Path.Combine(folder, Path.GetFileName(file)), overwrite: true);
            long size = new FileInfo(file).Length;
            Console.WriteLine($"{ProgressLine.Prefix}{size / 2}|{size}|NA|1000|1");
            Console.WriteLine($"{ProgressLine.Prefix}{size}|{size}|NA|1000|0");
        }
        // A recording goes on until it is stopped.
        if (File.Exists(At("goes-on"))) await Task.Delay(TimeSpan.FromMinutes(1));
        return 0;
    }

    static int Update()
    {
        File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "updates"), "asked\n");
        return File.Exists(Path.Combine(AppContext.BaseDirectory, "update-fails")) ? Fail("ERROR: no connection") : 0;
    }

    static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);
    static string Text(double number) => number.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>The times a fake media file holds, and its bytes per second. Null for a file that isn't one.</summary>
    static (double Start, double End, double Rate)? Read(byte[] file)
    {
        // Joined fragments each begin with their own: the first says where the file starts, the last where it ends.
        int last = file.AsSpan().LastIndexOf("SPAN "u8);
        if (last < 0 || !file.AsSpan().StartsWith("SPAN "u8)) return null;
        string[] Line(int at) => Encoding.ASCII.GetString(file, at, Math.Min(file.Length - at, 100)).Split('\n')[0].Split(' ', ',');
        return (Number(Line(0)[1]), Number(Line(last)[2]), Number(Line(0)[4]));
    }

    static int Ffprobe(string[] args)
    {
        var input = args[^1];
        if (After(args, "-read_intervals") is { } interval)
        {
            // The address says where things are: "…?rate=1000" for so many bytes a second. Without that, it can't be read.
            var rate = input.Split("rate=");
            if (rate.Length < 2) return Fail("Server returned 403 Forbidden");
            double time = Number(interval.Split('%')[0]);
            Console.WriteLine($"{Text(time)},{(long)(time * Number(rate[1]))}");
            return 0;
        }
        Console.WriteLine(Read(File.ReadAllBytes(input)) is { } span ? $"{Text(span.Start)},{Text(span.End)}" : "N/A,N/A");
        return 0;
    }

    static int Ffmpeg(string[] args)
    {
        var output = args[^1];
        var inputs = args.Index().Where(a => a.Item == "-i").Select(a => args[a.Index + 1]).ToList();
        if (args.Contains("-frames:v"))
        {
            if (inputs[0].Contains(Broken, StringComparison.Ordinal)) return Fail("404 Not Found");
            File.WriteAllText(output, "cover of " + inputs[0]);
            return 0;
        }

        var made = new StringBuilder();
        var first = File.ReadAllBytes(inputs[0]);
        var media = Read(first);
        bool complete = true;
        if (media is { } m && After(args, "-map") is "0:v:0" or "0:a:0" && args.Contains("-to") | args.Contains("-t"))
        {
            var (start, end, rate) = media.Value;
            bool exact = args.Contains("-t"), sound = After(args, "-map") == "0:a:0";
            double from = args.Contains("-ss") ? Number(args[Array.LastIndexOf(args, "-ss") + 1]) : start;
            double to = Math.Min(end, exact ? from + Number(After(args, "-t")!) : Number(After(args, "-to")!));
            // Where only zeros are, nothing was fetched.
            complete = first.AsSpan((int)((from - start) * rate), (int)((to - from) * rate)).IndexOf((byte)0) < 0;
            // A lossless cut starts at the keyframe before, and keeps its times.
            made.Append(exact || sound ? $"SPAN 0,{Text(complete ? to - from : 1)} RATE 0\n"
                : $"SPAN {Text(args.Contains("-ss") ? Math.Max(0, from - 2) : from)},{Text(complete ? to : from + 1)} RATE 0\n");
        }
        made.Append("made with: ").AppendJoin(' ', args).Append('\n');
        foreach (var input in inputs)
        {
            var bytes = File.ReadAllBytes(input);
            var text = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 20_000));
            if (text.Contains(Unreadable, StringComparison.Ordinal)) return Fail("Invalid data found when processing input");
            if (text.StartsWith(";FFMETADATA1", StringComparison.Ordinal) && text.Contains(Broken, StringComparison.Ordinal)) return Fail("Invalid labels");
            made.Append(bytes.Length < 20_000 ? $"<{text}>\n" : $"<{HashOf(bytes)}>\n");
        }
        File.WriteAllText(output, made.ToString());
        return 0;
    }

    public static string HashOf(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}

/// <summary>What fake yt-dlp answers and was asked. Its folder goes to it as the name of the JavaScript runtime, which it is always given.</summary>
sealed class Scenario
{
    readonly string _folder;

    public Scenario(string folder)
    {
        _folder = Directory.CreateDirectory(folder).FullName;
        Tools = new ToolPaths(FakeTools.Exe, FakeTools.Exe, FakeTools.Exe, _folder);
    }

    public ToolPaths Tools { get; }

    /// <summary>What yt-dlp was run for, in order: "video", "addresses", "subtitles" or "download", with "-from-start" when it was a live stream's.</summary>
    public IReadOnlyList<string> Calls => [.. Records.Select(f => f.Split(' ')[^1])];

    public string[] ArgumentsOf(string kind) => File.ReadAllLines(Records.Single(f => f.EndsWith(" " + kind, StringComparison.Ordinal)));

    IEnumerable<string> Records =>
        Directory.Exists(Path.Combine(_folder, "calls")) ? Directory.GetFiles(Path.Combine(_folder, "calls")).Order(StringComparer.Ordinal) : [];

    /// <summary>Sets what is printed when asked for this.</summary>
    public void Answer(string kind, string text) => File.WriteAllText(Path.Combine(_folder, kind + ".txt"), text);

    public void Fail(string kind, string error) => File.WriteAllText(Path.Combine(_folder, kind + ".error"), error);

    /// <summary>Adds a file that is saved when asked for this.</summary>
    public void Save(string kind, string name, byte[] content) =>
        File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(Path.Combine(_folder, kind)).FullName, name), content);

    public void RecordUntilStopped() => File.WriteAllText(Path.Combine(_folder, "goes-on"), "");
}
