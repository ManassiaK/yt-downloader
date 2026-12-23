namespace YtDownloader.Core;

/// <summary>Turns the helper programs' error lines into something a person can act on.</summary>
public static class ErrorText
{
    const string TurnOn = "turn on Firefox sign-in in the menu at the top right, then try again.";

    enum Cause { TheVideo, BotCheck, RateLimit, Offline, DiskFull, SignIn, MissingProgram }

    /// <summary>
    /// True when the cause isn't the video, so the next download would fail the same way and a queue
    /// had better wait than go through all of them.
    /// </summary>
    public static bool HitsEveryVideo(Exception ex) =>
        ex is null ? throw new ArgumentNullException(nameof(ex)) : ex is DirectoryNotFoundException || IsDiskFull(ex) || (ex is ToolException && Find(ex.Message) != Cause.TheVideo);

    /// <summary>Windows words this error in its own language, so only the number tells.</summary>
    static bool IsDiskFull(Exception ex) => ex is IOException && (ex.HResult & 0xFFFF) is 0x70 or 0x27;

    static Cause Find(string text)
    {
        bool Has(params string[] parts) => parts.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase));
        if (Has("not a bot", "captcha challenge")) return Cause.BotCheck;
        if (Has("rate-limited", "available, try again later", "HTTP Error 429", "Too Many Requests")) return Cause.RateLimit;
        // Only what means there is no connection at all. A server that is slow to answer may be just one video's.
        if (Has("getaddrinfo failed", "Failed to resolve", "Failed to establish a new connection", "Unable to connect to proxy")) return Cause.Offline;
        if (Has("No space left on device")) return Cause.DiskFull;
        if (Has("cookies database", "cookie database", "failed to load cookies")) return Cause.SignIn;
        if (Has("Couldn't start ")) return Cause.MissingProgram;
        return Cause.TheVideo;
    }

    /// <param name="signedIn">Whether the sign-in from Firefox is in use: it decides what there is left to try.</param>
    public static string Friendly(Exception ex, bool signedIn = false)
    {
        ArgumentNullException.ThrowIfNull(ex);
        return IsDiskFull(ex) ? DiskFull : Friendly(ex.Message, signedIn);
    }

    const string DiskFull = "The disk is full. Make some room on it, then try again.";

    /// <param name="signedIn">Whether the sign-in from Firefox is in use: it decides what there is left to try.</param>
    public static string Friendly(string message, bool signedIn = false)
    {
        ArgumentNullException.ThrowIfNull(message);
        var text = message.Trim();
        bool Has(string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);

        // YouTube asking for a sign-in. yt-dlp's text for these mentions cookies too, so they come first.
        if (Has("confirm your age") || Has("age-restricted"))
            return "This video is age-restricted" + (signedIn ? ", and YouTube didn't accept the sign-in from Firefox. Check that you're signed in to YouTube there." : $". To download it, {TurnOn}");
        var cause = Find(text);
        if (cause == Cause.BotCheck)
            return "YouTube is checking for bots. Wait a while, " + (signedIn ? "then try again." : $"or {TurnOn}");
        if (Has("private video"))
            return "This video is private" + (signedIn ? ", and the account in Firefox can't see it." : $". If your account can see it, {TurnOn}");
        if (Has("members-only") || Has("join this channel"))
            return "This video is only for members of the channel" + (signedIn ? ", and the account in Firefox isn't one." : $". If you are one, {TurnOn}");

        if (cause == Cause.RateLimit) return "YouTube has had too many requests from you for now. Wait an hour, then try again.";
        if (cause == Cause.Offline) return "There's no connection to YouTube. Check your internet connection, then try again.";
        if (cause == Cause.DiskFull) return DiskFull;
        if (cause == Cause.SignIn) return "Couldn't read the sign-in from Firefox. Check that you're signed in to YouTube there, or turn off Firefox sign-in in the menu at the top right.";

        if (Has("Encoder not found")) return "The ffmpeg installed on this PC can't make this kind of file. Install the full version of ffmpeg, then try again.";

        // Anything else: drop yt-dlp's prefixes and command-line advice.
        if (text.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase)) text = text[6..].Trim();
        if (text.StartsWith('[') && text.IndexOf("] ", StringComparison.Ordinal) is var i and > 0) text = text[(i + 2)..];
        int colon = text.IndexOf(": ", StringComparison.Ordinal);
        if (colon is > 0 and <= 12 && !text[..colon].Contains(' ')) text = text[(colon + 2)..];
        int advice = text.IndexOf("Use --", StringComparison.Ordinal);
        if (advice > 0) text = text[..advice].Trim();
        const int Longest = 220;
        // Not through the middle of an emoji, which takes two characters.
        return text.Length > Longest ? text[..(char.IsHighSurrogate(text[Longest - 1]) ? Longest - 1 : Longest)] + "…" : text;
    }
}
