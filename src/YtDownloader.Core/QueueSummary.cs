namespace YtDownloader.Core;

/// <summary>Sums up what the queue did while nobody was looking, for a notification.</summary>
public sealed class QueueSummary
{
    readonly List<string> _saved = [];
    readonly List<(string Title, string Reason)> _failed = [];

    public void Saved(string title) => _saved.Add(title);

    public void Failed(string title, string reason) => _failed.Add((title, reason));

    /// <summary>The notification's heading and text, or null when nothing was saved and nothing failed.</summary>
    public (string Heading, string Text)? Describe() => (_saved.Count, _failed.Count) switch
    {
        (0, 0) => null,
        (1, 0) => ("Download finished", _saved[0]),
        (0, 1) => ("Download failed", $"{_failed[0].Title}: {_failed[0].Reason}"),
        (var saved, 0) => ("Downloads finished", $"{saved} saved"),
        (0, var failed) => ("Downloads failed", $"None of the {failed} could be saved"),
        (var saved, var failed) => ("Downloads finished", $"{saved} saved, {failed} failed"),
    };
}
