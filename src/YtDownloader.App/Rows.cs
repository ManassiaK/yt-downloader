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
