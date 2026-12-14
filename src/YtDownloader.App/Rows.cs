using System.ComponentModel;
using System.Runtime.CompilerServices;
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
    static readonly Brush Normal = new SolidColorBrush(Color.FromRgb(0x66, 0x66, 0x66));
    public static readonly Brush ErrorBrush = new SolidColorBrush(Color.FromRgb(0xB3, 0x26, 0x1E));

    bool _selected;
    string _start = "", _end = "", _status = "";
    bool _failed;

    public PlaylistEntry Entry { get; } = entry;
    public string Title => Entry.Title;
    public string Length => Entry.Duration is double d ? Timecode.Format(d) : "";
    public bool Selected { get => _selected; set => Set(ref _selected, value); }
    public string Start { get => _start; set => Set(ref _start, value); }
    public string End { get => _end; set => Set(ref _end, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public Brush StatusBrush => _failed ? ErrorBrush : Normal;

    public void SetStatus(string text, bool failed = false)
    {
        _failed = failed;
        Status = text;
        Raise(nameof(StatusBrush));
    }

    /// <summary>
    /// Reads the row's section. Empty boxes mean the whole video; one empty box means
    /// "from the beginning" or "to the end". Returns false when a box can't be read.
    /// </summary>
    public bool TryGetRange(out TimeRange? range)
    {
        range = null;
        bool hasStart = !string.IsNullOrWhiteSpace(Start), hasEnd = !string.IsNullOrWhiteSpace(End);
        if (!hasStart && !hasEnd) return true;
        double start = 0, end = Entry.Duration ?? 360000;
        if (hasStart && !Timecode.TryParse(Start, out start)) return false;
        if (hasEnd && !Timecode.TryParse(End, out end)) return false;
        if (end - start < 0.1) return false;
        range = new TimeRange(start, end);
        return true;
    }
}

public enum QueueState { Waiting, Running, Done, Failed, Cancelled }

/// <summary>One download waiting in, running in, or finished by the queue.</summary>
public sealed class QueueItem : Observable
{
    static readonly Brush Normal = new SolidColorBrush(Color.FromRgb(0x66, 0x66, 0x66));

    QueueState _state = QueueState.Waiting;
    string _status = "Waiting";

    public required string Title { get; init; }
    public required string Detail { get; init; }
    public required string Folder { get; init; }

    /// <summary>Set for a single video whose details are already loaded.</summary>
    public DownloadRequest? Request { get; init; }

    /// <summary>Set for a playlist video: its details are read when its turn comes.</summary>
    public string? Url { get; init; }
    public QualityPreference? Preference { get; init; }
    public TimeRange? Range { get; init; }

    /// <summary>The playlist row this came from, kept in step with the queue's status.</summary>
    public PlaylistRow? Mirror { get; init; }

    public CancellationTokenSource? Cts { get; set; }
    public string? OutputPath { get; set; }

    public QueueState State => _state;
    public string Status => _status;
    public Brush StatusBrush => _state == QueueState.Failed ? PlaylistRow.ErrorBrush : Normal;
    public string ButtonText => _state == QueueState.Running ? "Cancel" : "Remove";
    public bool IsFinished => _state is QueueState.Done or QueueState.Failed or QueueState.Cancelled;

    public void Set(QueueState state, string status)
    {
        _state = state;
        _status = status;
        Raise(nameof(State));
        Raise(nameof(Status));
        Raise(nameof(StatusBrush));
        Raise(nameof(ButtonText));
        Mirror?.SetStatus(status, state == QueueState.Failed);
    }
}
