using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using YtDownloader.Core;

namespace YtDownloader.App;

public partial class MainWindow : Window
{
    static readonly HttpClient Http = new();
    YtDlpClient? _client;
    Downloader? _downloader;
    LiveRecorder? _recorder;
    bool _recording;
    bool _closeWhenStopped;
    readonly ObservableCollection<QualityRow> _qualities = [];
    readonly ObservableCollection<PlaylistRow> _rows = [];

    MediaInfo? _video;
    PlaylistInfo? _playlist;
    CancellationTokenSource? _cts;
    string _folder;
    string? _lastFile;
    double _duration;
    bool _syncing;
    bool _busy;

    public MainWindow()
    {
        InitializeComponent();
        _folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "YT Downloader");
        FolderText.Text = _folder;
        QualityList.ItemsSource = _qualities;
        PlaylistList.ItemsSource = _rows;

        (string Name, QualityPreference Pref)[] prefs =
        [
            ("Best available", QualityPreference.Best),
            ("Up to 2160p", new(QualityKind.MaxHeight, 2160)),
            ("Up to 1440p", new(QualityKind.MaxHeight, 1440)),
            ("Up to 1080p", new(QualityKind.MaxHeight, 1080)),
            ("Up to 720p", new(QualityKind.MaxHeight, 720)),
            ("Plays everywhere (H.264)", new(QualityKind.Compatible)),
            ("Audio only", new(QualityKind.AudioOnly)),
        ];
        foreach (var (name, pref) in prefs) PlaylistQuality.Items.Add(new ComboBoxItem { Content = name, Tag = pref });
        PlaylistQuality.SelectedIndex = 0;
        foreach (var (name, pref) in prefs.Where(x => x.Pref.Kind is QualityKind.Best or QualityKind.MaxHeight))
            LiveQuality.Items.Add(new ComboBoxItem { Content = name, Tag = pref });
        LiveQuality.SelectedIndex = 0;
        Loaded += async (_, _) => await PrepareToolsAsync();
    }

    // ---- First-run setup ----

    async Task PrepareToolsAsync()
    {
        SetBusy(true);
        Progress.IsIndeterminate = true;
        try
        {
            var status = new Progress<string>(text => ShowMessage(text));
            var tools = await new ToolSetup(Http).PrepareAsync(status, _cts!.Token);
            _client = new YtDlpClient(tools);
            _downloader = new Downloader(tools);
            _recorder = new LiveRecorder(tools);
            ShowMessage("Paste a video or playlist link to start.");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is ToolException or IOException or UnauthorizedAccessException)
        {
            ShowMessage(ex.Message, error: true);
        }
        finally
        {
            Progress.IsIndeterminate = false;
            SetBusy(false);
            if (_client is null) LoadButton.IsEnabled = PasteButton.IsEnabled = false;
        }
    }

    // ---- Loading a link ----

    void Paste_Click(object sender, RoutedEventArgs e)
    {
        if (!Clipboard.ContainsText()) return;
        UrlBox.Text = Clipboard.GetText().Trim();
        _ = LoadAsync(false);
    }

    void Load_Click(object sender, RoutedEventArgs e) => _ = LoadAsync(false);

    void WholePlaylist_Click(object sender, RoutedEventArgs e) => _ = LoadAsync(true);

    void UrlBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _ = LoadAsync(false);
    }

    async Task LoadAsync(bool wholePlaylist)
    {
        var url = UrlBox.Text.Trim();
        if (_busy || _client is null) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
        {
            ShowMessage("Enter a full link, starting with https://", error: true);
            return;
        }

        SetBusy(true, canCancel: true);
        ShowMessage("Reading the link…");
        Progress.IsIndeterminate = true;
        WholePlaylistButton.Visibility = Visibility.Collapsed;
        ShowButton.Visibility = Visibility.Collapsed;
        StatusText.Text = "";
        try
        {
            var result = await _client.ProbeAsync(url, wholePlaylist, _cts!.Token);
            if (result.Playlist is { } playlist) ShowPlaylist(playlist);
            else ShowVideo(result.Video!, offerPlaylist: !wholePlaylist && url.Contains("list=", StringComparison.Ordinal));
        }
        catch (OperationCanceledException)
        {
            ShowMessage("Cancelled.");
        }
        catch (Exception ex) when (ex is ToolException or System.Text.Json.JsonException)
        {
            ShowMessage(Friendly(ex.Message), error: true);
        }
        finally
        {
            Progress.IsIndeterminate = false;
            SetBusy(false);
        }
    }

    void ShowVideo(MediaInfo info, bool offerPlaylist)
    {
        _video = info;
        _playlist = null;
        PlaylistPanel.Visibility = Visibility.Collapsed;
        VideoPanel.Visibility = Visibility.Visible;
        WholePlaylistButton.Visibility = offerPlaylist ? Visibility.Visible : Visibility.Collapsed;

        TitleText.Text = info.Title;
        _duration = info.Duration ?? 0;
        var options = QualityCatalog.Build(info);
        var top = options.FirstOrDefault(o => !o.IsAudioOnly)?.Video;
        SubText.Text = string.Join(" · ", new[]
        {
            info.Channel,
            _duration > 0 ? Timecode.Format(_duration) : null,
            top is null ? null : $"up to {top.Height}p",
        }.Where(s => !string.IsNullOrEmpty(s)));
        try { Thumb.Source = new BitmapImage(new Uri($"https://i.ytimg.com/vi/{info.Id}/mqdefault.jpg")); }
        catch (UriFormatException) { Thumb.Source = null; }

        _syncing = true;
        StartSlider.Maximum = EndSlider.Maximum = Math.Max(_duration, 1);
        StartSlider.Value = 0;
        EndSlider.Value = _duration;
        _syncing = false;
        RangeGrid.IsEnabled = _duration > 1;

        ChapterPanel.Children.Clear();
        if (_duration > 1)
        {
            AddChapterButton("Whole video", 0, _duration);
            foreach (var c in info.Chapters) AddChapterButton(c.Title, c.Start, c.End);
        }

        _qualities.Clear();
        foreach (var o in options) _qualities.Add(new QualityRow(o));
        QualityList.SelectedIndex = _qualities.Count > 0 ? 0 : -1;
        RangeChanged();

        bool live = info.Live == LiveState.IsLive;
        VodPanel.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        LivePanel.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        if (live)
        {
            SubText.Text = string.Join(" · ", new[] { info.Channel, "Live now" }.Where(x => !string.IsNullOrEmpty(x)));
            ShowMessage("This stream is live. You can record it.");
        }
        else if (info.Live == LiveState.Upcoming)
            ShowMessage("This stream hasn't started yet. Load the link again once it's live.", error: true);
        else if (_qualities.Count == 0)
            ShowMessage("No downloadable streams were found for this video.", error: true);
        else
            ShowMessage(offerPlaylist ? "This link is also part of a playlist." : "");
        UpdateDownloadButton();
    }

    void AddChapterButton(string title, double start, double end)
    {
        var button = new Button
        {
            Content = title.Length > 28 ? title[..28] + "…" : title,
            ToolTip = $"{title} ({Timecode.Format(start)} to {Timecode.Format(end)})",
            Margin = new Thickness(0, 0, 6, 6),
            Padding = new Thickness(8, 3, 8, 3),
            FontSize = 12,
        };
        button.Click += (_, _) => SetRange(start, end);
        ChapterPanel.Children.Add(button);
    }

    void ShowPlaylist(PlaylistInfo playlist)
    {
        _playlist = playlist;
        _video = null;
        VideoPanel.Visibility = Visibility.Collapsed;
        PlaylistPanel.Visibility = Visibility.Visible;
        PlaylistTitle.Text = $"{playlist.Title} ({playlist.Entries.Count} videos)";
        foreach (var old in _rows) old.PropertyChanged -= Row_PropertyChanged;
        _rows.Clear();
        foreach (var entry in playlist.Entries)
        {
            var row = new PlaylistRow(entry);
            row.PropertyChanged += Row_PropertyChanged;
            _rows.Add(row);
        }
        ShowMessage(_rows.Count == 0
            ? "This playlist has no videos."
            : "Tick the videos you want. Add a start and end to a row to download only that section.");
        UpdateSelectedCount();
    }

    // ---- Range ----

    void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncing) return;
        double start = StartSlider.Value, end = EndSlider.Value;
        double gap = Math.Min(1, _duration);
        if (end - start < gap)
        {
            if (ReferenceEquals(sender, StartSlider)) start = Math.Max(0, end - gap);
            else end = Math.Min(_duration, start + gap);
        }
        SetRange(Math.Round(start), ReferenceEquals(sender, EndSlider) || end < _duration ? Math.Round(end) : end);
    }

    void RangeBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) ApplyRangeBoxes();
    }

    void RangeBox_LostFocus(object sender, RoutedEventArgs e) => ApplyRangeBoxes();

    void ApplyRangeBoxes()
    {
        if (_video is null) return;
        bool ok = Timecode.TryParse(StartBox.Text, out var start) & Timecode.TryParse(EndBox.Text, out var end);
        if (!ok || end - start < 0.1 || start >= _duration)
        {
            ShowMessage("Enter times like 1:23:45 or 12:30, with the end after the start.", error: true);
            RangeChanged();
            return;
        }
        if (MessageText.Tag is true) ShowMessage("");
        SetRange(start, Math.Min(end, _duration));
    }

    void SetRange(double start, double end)
    {
        _syncing = true;
        StartSlider.Value = start;
        EndSlider.Value = end;
        _syncing = false;
        RangeChanged();
    }

    bool IsWholeVideo => StartSlider.Value <= 0.01 && EndSlider.Value >= _duration - 0.01;

    void RangeChanged()
    {
        double start = StartSlider.Value, end = EndSlider.Value;
        StartBox.Text = Timecode.Format(start);
        EndBox.Text = Timecode.Format(end);
        double length = Math.Max(0, end - start);
        LengthText.Text = _duration > 0 ? (IsWholeVideo ? "Whole video" : $"Selected {Timecode.Format(length)}") : "";
        foreach (var row in _qualities)
            row.Size = length > 0 ? "~" + SizeText(row.Option.EstimateBytes(length)) : "";
        CutPanel.IsEnabled = !IsWholeVideo;
        UpdateDownloadButton();
    }

    // ---- Playlist ----

    void SelectAll_Click(object sender, RoutedEventArgs e) { foreach (var r in _rows) r.Selected = true; }

    void SelectNone_Click(object sender, RoutedEventArgs e) { foreach (var r in _rows) r.Selected = false; }

    void Row_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlaylistRow.Selected)) UpdateSelectedCount();
    }

    void UpdateSelectedCount()
    {
        int n = _rows.Count(r => r.Selected);
        SelectedCountText.Text = $"{n} selected";
        UpdateDownloadButton();
    }

    // ---- Downloading ----

    void UpdateDownloadButton()
    {
        if (_playlist is not null)
        {
            int n = _rows.Count(r => r.Selected);
            DownloadButton.Content = n == 1 ? "Download 1 video" : $"Download {n} videos";
            DownloadButton.IsEnabled = !_busy && n > 0;
        }
        else
        {
            if (_video?.Live == LiveState.IsLive)
            {
                DownloadButton.Content = "Record";
                DownloadButton.IsEnabled = !_busy && _recorder is not null;
                return;
            }
            DownloadButton.Content = _video is null || IsWholeVideo ? "Download video" : "Download section";
            DownloadButton.IsEnabled = !_busy && _video is not null && _video.Live != LiveState.Upcoming && QualityList.SelectedItem is not null;
        }
    }

    void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_playlist is not null) _ = DownloadPlaylistAsync();
        else if (_video?.Live == LiveState.IsLive) _ = RecordAsync();
        else _ = DownloadVideoAsync();
    }

    async Task RecordAsync()
    {
        if (_video is null || _recorder is null) return;
        var pref = (QualityPreference)((ComboBoxItem)LiveQuality.SelectedItem).Tag;
        var start = LiveStartRadio.IsChecked == true ? LiveStart.Beginning : LiveStart.Now;

        SetBusy(true, canCancel: true);
        _recording = true;
        CancelButton.Content = "Stop and save";
        ShowButton.Visibility = Visibility.Collapsed;
        Progress.IsIndeterminate = true;
        StatusText.Text = "Starting the recording…";
        var progress = new Progress<LiveProgress>(p =>
        {
            if (!_recording) return;
            StatusText.Text = _cts!.IsCancellationRequested
                ? "Stopping and saving…"
                : $"Recording {Timecode.Format(p.Elapsed.TotalSeconds)} · {SizeText(p.Bytes)}";
        });
        try
        {
            _lastFile = await _recorder.RunAsync(_video, pref, start, _folder, progress, _cts!.Token);
            _recording = false;
            StatusText.Text = $"Saved {Path.GetFileName(_lastFile)}";
            ShowButton.Visibility = Visibility.Visible;
        }
        catch (Exception ex) when (ex is ToolException or IOException or UnauthorizedAccessException)
        {
            _recording = false;
            StatusText.Text = "";
            ShowMessage(Friendly(ex.Message), error: true);
        }
        finally
        {
            _recording = false;
            CancelButton.Content = "Cancel";
            Progress.IsIndeterminate = false;
            Progress.Value = 0;
            SetBusy(false);
            if (_closeWhenStopped) Close();
        }
    }

    async Task DownloadVideoAsync()
    {
        if (_video is null || _downloader is null || QualityList.SelectedItem is not QualityRow quality) return;
        TimeRange? range = IsWholeVideo ? null : new TimeRange(StartSlider.Value, EndSlider.Value);
        var mode = ExactRadio.IsChecked == true ? CutMode.Exact : CutMode.Lossless;
        var request = new DownloadRequest(_video, quality.Option, range, mode, _folder);

        SetBusy(true, canCancel: true);
        ShowButton.Visibility = Visibility.Collapsed;
        var progress = new Progress<DownloadProgress>(p =>
        {
            ShowProgress(p.Fraction);
            StatusText.Text = Describe(p);
        });
        try
        {
            _lastFile = await _downloader.RunAsync(request, progress, _cts!.Token);
            Progress.Value = 1;
            StatusText.Text = $"Saved {Path.GetFileName(_lastFile)}";
            ShowButton.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
            Progress.Value = 0;
            StatusText.Text = "Cancelled.";
        }
        catch (Exception ex) when (ex is ToolException or IOException or UnauthorizedAccessException)
        {
            Progress.Value = 0;
            StatusText.Text = "";
            ShowMessage(Friendly(ex.Message), error: true);
        }
        finally
        {
            Progress.IsIndeterminate = false;
            SetBusy(false);
        }
    }

    async Task DownloadPlaylistAsync()
    {
        var chosen = _rows.Where(r => r.Selected).ToList();
        if (chosen.Count == 0 || _client is null || _downloader is null) return;
        var pref = (QualityPreference)((ComboBoxItem)PlaylistQuality.SelectedItem).Tag;

        var items = new List<BatchItem>();
        PlaylistRow? bad = null;
        foreach (var row in chosen)
        {
            if (!row.TryGetRange(out var range))
            {
                row.SetStatus("Check the start and end", failed: true);
                bad ??= row;
                continue;
            }
            row.SetStatus("Waiting");
            items.Add(new BatchItem(row.Entry.Url, row.Entry.Title, pref, range));
        }
        if (bad is not null)
        {
            PlaylistList.ScrollIntoView(bad);
            ShowMessage("Some rows have times that can't be read. Use 1:23:45 or 12:30, with the end after the start.", error: true);
            return;
        }

        SetBusy(true, canCancel: true);
        ShowButton.Visibility = Visibility.Collapsed;
        ShowMessage("");
        int finished = 0;
        var progress = new Progress<BatchUpdate>(u =>
        {
            var row = chosen[u.Index];
            switch (u.State)
            {
                case BatchItemState.Reading:
                    row.SetStatus("Reading…");
                    StatusText.Text = $"Video {u.Index + 1} of {chosen.Count}: {row.Title}";
                    break;
                case BatchItemState.Downloading:
                    row.SetStatus(Describe(u.Progress!));
                    ShowProgress((u.Index + (u.Progress!.Fraction ?? 0)) / chosen.Count);
                    break;
                case BatchItemState.Done:
                    finished++;
                    row.SetStatus("Done");
                    _lastFile = u.OutputPath;
                    ShowProgress((u.Index + 1.0) / chosen.Count);
                    break;
                case BatchItemState.Failed:
                    row.SetStatus(Friendly(u.Error ?? "Failed"), failed: true);
                    ShowProgress((u.Index + 1.0) / chosen.Count);
                    break;
            }
        });
        try
        {
            var results = await new BatchDownloader(_client, _downloader).RunAsync(items, _folder, progress, _cts!.Token);
            int done = results.Count(r => r.State == BatchItemState.Done);
            int failed = results.Count - done;
            Progress.Value = 1;
            StatusText.Text = failed == 0 ? $"Saved {done} of {results.Count} videos." : $"Saved {done} of {results.Count} videos. {failed} failed; see the list.";
            if (done > 0) ShowButton.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
            Progress.Value = 0;
            StatusText.Text = "Cancelled.";
            foreach (var row in chosen.Where(r => r.Status != "Done" && r.StatusBrush != PlaylistRow.ErrorBrush))
                row.SetStatus("Cancelled");
        }
        finally
        {
            Progress.IsIndeterminate = false;
            SetBusy(false);
        }

    }

    void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        if (_recording)
        {
            CancelButton.IsEnabled = false;
            StatusText.Text = "Stopping and saving…";
        }
    }

    void Folder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose where to save downloads" };
        if (Directory.Exists(_folder)) dialog.InitialDirectory = _folder;
        if (dialog.ShowDialog(this) == true)
        {
            _folder = dialog.FolderName;
            FolderText.Text = _folder;
        }
    }

    void Show_Click(object sender, RoutedEventArgs e)
    {
        if (_lastFile is not null && File.Exists(_lastFile))
            Process.Start("explorer.exe", $"/select,\"{_lastFile}\"");
        else if (Directory.Exists(_folder))
            Process.Start("explorer.exe", $"\"{_folder}\"");
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Closing during a recording stops and saves it first, then closes.
        if (_recording)
        {
            e.Cancel = true;
            _closeWhenStopped = true;
            Cancel_Click(this, new RoutedEventArgs());
            return;
        }
        _cts?.Cancel();
        base.OnClosing(e);
    }

    // ---- Helpers ----

    void SetBusy(bool busy, bool canCancel = false)
    {
        _busy = busy;
        if (busy)
        {
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
        }
        LoadButton.IsEnabled = PasteButton.IsEnabled = FolderButton.IsEnabled = !busy;
        VideoPanel.IsEnabled = PlaylistPanel.IsEnabled = !busy;
        CancelButton.IsEnabled = busy && canCancel;
        UpdateDownloadButton();
    }

    void ShowProgress(double? fraction)
    {
        Progress.IsIndeterminate = fraction is null;
        if (fraction is double f) Progress.Value = f;
    }

    void ShowMessage(string text, bool error = false)
    {
        MessageText.Text = text;
        MessageText.Tag = error;
        MessageText.Foreground = error ? System.Windows.Media.Brushes.Firebrick : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x66, 0x66, 0x66));
    }

    static string Describe(DownloadProgress p) => p.Stage switch
    {
        DownloadStage.Starting => "Starting…",
        DownloadStage.Cutting => "Cutting…",
        DownloadStage.Done => "Done",
        _ => "Downloading"
            + (p.Fraction is double f ? $" {f * 100:0}%" : "…")
            + (p.BytesPerSecond is double s ? $" · {s / 1e6:0.0} MB/s" : "")
            + (p.Eta is { } eta && eta.TotalSeconds >= 1 ? $" · {Timecode.Format(eta.TotalSeconds)} left" : ""),
    };

    static string SizeText(long bytes) =>
        bytes >= 1_000_000_000 ? $"{bytes / 1e9:0.0} GB" : $"{Math.Max(1, bytes / 1e6):0} MB";

    /// <summary>Strips yt-dlp's prefixes so the message reads as a sentence.</summary>
    static string Friendly(string message)
    {
        var text = message.Trim();
        if (text.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase)) text = text[6..].Trim();
        if (text.StartsWith('[') && text.IndexOf("] ", StringComparison.Ordinal) is var i and > 0) text = text[(i + 2)..];
        int colon = text.IndexOf(": ", StringComparison.Ordinal);
        if (colon is > 0 and <= 12 && !text[..colon].Contains(' ')) text = text[(colon + 2)..];
        return text.Length > 220 ? text[..220] + "…" : text;
    }
}
