namespace YtDownloader.Core;

/// <summary>
/// Spaces out the times that YouTube is asked about a video. That is what it counts and blocks, not
/// the downloading: yt-dlp's notes say some 300 videos an hour are allowed without a sign-in. A few
/// can follow each other at once, and in the long run there is one every so often.
/// </summary>
/// <param name="atOnce">How many can go without waiting after a quiet time.</param>
/// <param name="every">How long it takes until one more can go.</param>
public sealed class LookUpPace(int atOnce, TimeSpan every, TimeProvider? clock = null)
{
    /// <summary>
    /// Room for a playlist and five of its videos: five in the same instant went well. One every 14
    /// seconds after that is as often as when videos were downloaded one after the other, 8 seconds apart.
    /// </summary>
    public static LookUpPace ForYouTube() => new(6, TimeSpan.FromSeconds(14));

    readonly TimeProvider _clock = clock ?? TimeProvider.System;
    readonly Lock _lock = new();
    /// <summary>When the next one is due. It lies in the past while some can go at once.</summary>
    DateTimeOffset _next = DateTimeOffset.MinValue;

    /// <summary>The next one that is due, but not from so long ago that more than a few could go at once.</summary>
    DateTimeOffset Due(DateTimeOffset now) => _next > now - every * (atOnce - 1) ? _next : now - every * (atOnce - 1);

    /// <summary>Takes a turn, and returns how long to wait for it.</summary>
    public TimeSpan Take()
    {
        lock (_lock)
        {
            var now = _clock.GetUtcNow();
            var due = Due(now);
            _next = due + every;
            return due > now ? due - now : TimeSpan.Zero;
        }
    }

    /// <summary>Gives a turn back that was waited for in vain.</summary>
    public void GiveBack()
    {
        lock (_lock) _next -= every;
    }

    /// <summary>Counts something that doesn't wait for a turn. It leaves less that can go at once, but makes nothing wait longer than usual.</summary>
    public void Count()
    {
        lock (_lock)
        {
            var now = _clock.GetUtcNow();
            var due = Due(now);
            if (due < now) _next = due + every < now ? due + every : now;
        }
    }
}
