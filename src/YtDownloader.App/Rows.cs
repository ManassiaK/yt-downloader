using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using YtDownloader.Core;

namespace YtDownloader.App;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Raise(name);
    }

    protected void Raise(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>The text colours set from code, taken from the app's theme so that they stay readable on its background.</summary>
static class ThemeBrushes
{
    public static Brush Quiet => Find("TextFillColorSecondaryBrush");
    public static Brush Error => Find("SystemFillColorCriticalBrush");

    static Brush Find(string key) => (Brush)Application.Current.FindResource(key);
}

/// <summary>One row of the quality list.</summary>
public sealed class QualityRow(QualityOption option) : Observable
{
    string _size = "";
    public QualityOption Option { get; } = option;
    public string Label => Option.Label;
    public string Detail => Option.Detail;
    public string Size { get => _size; set => Set(ref _size, value); }
}

/// <summary>One video of a playlist, with its own optional section.</summary>
public sealed class PlaylistRow(PlaylistEntry entry) : Observable
{
    bool _selected;
    string _start = "", _end = "";
    // A stream can have ended by the time the queue reaches it, so these can still be ticked.
    string _status = entry.Live switch { LiveState.IsLive => "Live now", LiveState.Upcoming => "Not started yet", _ => "" };
    bool _failed;

    public PlaylistEntry Entry { get; } = entry;
    public string Title => Entry.Title;
    public string Length => Entry.Duration is double d ? Timecode.Format(d) : "";
    public bool Selected { get => _selected; set => Set(ref _selected, value); }
    public string Start { get => _start; set => Set(ref _start, value); }
    public string End { get => _end; set => Set(ref _end, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public Brush StatusBrush => _failed ? ThemeBrushes.Error : ThemeBrushes.Quiet;

    public void SetStatus(string text, bool failed = false)
    {
        _failed = failed;
        Status = text;
        Raise(nameof(StatusBrush));
    }

    /// <summary>Reads the row's section. No range and no problem means the whole video.</summary>
    public (TimeRange? Range, string? Problem) ReadRange() => TimeRange.Read(Start, End, Entry.Duration);
}

public enum QueueState { Waiting, Running, Paused, Done, Failed, Cancelled }

/// <summary>One download waiting in, running in, or finished by the queue.</summary>
public sealed class QueueItem : Observable
{
    QueueState _state = QueueState.Waiting;
    string _status = "Waiting";

    /// <summary>What to download. This is also what is kept when the app closes.</summary>
    public required SavedDownload Job { get; init; }

    /// <summary>What was fetched before the download was paused or failed, if anything.</summary>
    public PartialDownload Partial { get; init; } = new();

    /// <summary>How far the download got, from 0 to 1, when that is known.</summary>
    public double? Fraction { get; set; }
    public string Title => Job.Title;
    public string Detail => Job.Detail;

    /// <summary>Set when the video's details are already loaded; otherwise they are read when its turn comes.</summary>
    public DownloadRequest? Request { get; set; }

    /// <summary>The playlist row this came from, kept in step with the queue's status.</summary>
    public PlaylistRow? Mirror { get; init; }

    public CancellationTokenSource? Cts { get; set; }
    public string? OutputPath { get; set; }

    public QueueState State => _state;
    public string Status => _status;
    public Brush StatusBrush => _state == QueueState.Failed ? ThemeBrushes.Error : ThemeBrushes.Quiet;
    public string ButtonText => _state == QueueState.Running ? "Cancel" : "Remove";
    public Visibility RetryVisibility => CanRetry ? Visibility.Visible : Visibility.Collapsed;
    public bool CanRetry => _state is QueueState.Failed or QueueState.Cancelled;
    public bool IsFinished => _state is QueueState.Done or QueueState.Failed or QueueState.Cancelled;

    public void Set(QueueState state, string status)
    {
        _state = state;
        _status = status;
        Raise(nameof(State));
        Raise(nameof(Status));
        Raise(nameof(StatusBrush));
        Raise(nameof(ButtonText));
        Raise(nameof(RetryVisibility));
        Mirror?.SetStatus(status, state == QueueState.Failed);
    }

    /// <summary>Puts the download back in line. The video is read again, because its details may be why it failed.</summary>
    public void Retry()
    {
        Request = null;
        Set(QueueState.Waiting, "Waiting");
    }

    /// <summary>Deletes what was fetched so far, for a download that won't be continued.</summary>
    public void DiscardPartial()
    {
        if (Partial.Folder is not { } folder) return;
        Partial.Folder = null;
        _ = Task.Run(() => WorkFolder.Discard(Job.Folder, folder));
    }
}
