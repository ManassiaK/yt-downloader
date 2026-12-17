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
    readonly ObservableCollection<QueueItem> _queue = [];
    bool _queueRunning;
    /// <summary>True from Pause until Resume. Nothing in the queue starts meanwhile.</summary>
    bool _paused;
    /// <summary>True while the message at the top says that the queue is paused, so that it goes when the pause ends.</summary>
    bool _saysPaused;
    readonly Notifier _notifier;
    /// <summary>The pause before each playlist video. Without it YouTube can block a long playlist partway.</summary>
    static readonly TimeSpan Gap = TimeSpan.FromSeconds(8);
    /// <summary>When the queue's last download ended, or null before the first.</summary>
    DateTime? _lastEnded;

    MediaInfo? _video;
    PlaylistInfo? _playlist;
    CancellationTokenSource? _cts;
    string _folder;
    string? _lastFile;
    double _duration;
    bool _syncing;
    bool _busy;
    AppSettings _settings = AppSettings.Load();
    ToolPaths? _tools;
    bool _selectingSignIn;
    readonly Dictionary<string, Task<BitmapSource?>> _sheets = [];
    int _previewVersion;
    readonly List<TimeRange> _sections = [];
    /// <summary>True while the start or end box holds something that isn't a usable time.</summary>
    bool _badRange;
    QueueSlot? _slot;

    public MainWindow()
    {
        InitializeComponent();
        _notifier = new Notifier(this);
        Closed += (_, _) => _notifier.Dispose();
        // On a small or strongly scaled screen the buttons at the bottom would be out of reach.
        Height = Math.Max(MinHeight, Math.Min(Height, SystemParameters.WorkArea.Height));
        _folder = string.IsNullOrWhiteSpace(_settings.Folder)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "YT Downloader")
            : _settings.Folder;
        FolderText.Text = _folder;
        SignInBox.Items.Add(new ComboBoxItem { Content = "Not signed in", Tag = "" });
        foreach (var browser in SignIn.Browsers)
            SignInBox.Items.Add(new ComboBoxItem { Content = $"Use my {SignIn.BrowserName(browser)} sign-in", Tag = browser });
        SignInBox.Items.Add(new ComboBoxItem { Content = "Cookies file…", Tag = "file" });
        SelectSignIn(_settings.SignIn);
        QualityList.ItemsSource = _qualities;
        PlaylistList.ItemsSource = _rows;
        QueueList.ItemsSource = _queue;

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
        Loaded += async (_, _) =>
        {
            _ = CheckForUpdateAsync();
            await PrepareToolsAsync();
            if (_client is not null) RestoreQueue();
        };
    }

    // ---- First-run setup ----

    async Task PrepareToolsAsync()
    {
        SetBusy(true);
        Progress.IsIndeterminate = true;
        try
        {
            var status = new Progress<string>(text => ShowMessage(text));
            _tools = await new ToolSetup(Http).PrepareAsync(status, _cts!.Token);
            ApplyTools();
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
        catch (OperationCanceledException) when (_cts!.IsCancellationRequested)
        {
            ShowMessage("Cancelled.");
        }
        catch (Exception ex)
        {
            ShowMessage(Explain(ex), error: true);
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
        _sheets.Clear();
        StartPreview.Source = EndPreview.Source = null;
        _sections.Clear();
        ShowSections();
        SubtitleBox.Items.Clear();
        SubtitleBox.Items.Add(new ComboBoxItem { Content = "None" });
        foreach (var track in info.Subtitles ?? []) SubtitleBox.Items.Add(new ComboBoxItem { Content = track.Label, Tag = track });
        SubtitleBox.SelectedIndex = 0;
        SubtitlePanel.Visibility = SubtitleBox.Items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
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
            top is null ? null : $"up to {top.Lines}p",
        }.Where(s => !string.IsNullOrEmpty(s)));
        try { Thumb.Source = new BitmapImage(new Uri($"https://i.ytimg.com/vi/{info.Id}/mqdefault.jpg")); }
        catch (UriFormatException) { Thumb.Source = null; }

        _syncing = true;
        StartSlider.Maximum = EndSlider.Maximum = Math.Max(_duration, 1);
        StartSlider.LargeChange = EndSlider.LargeChange = Math.Max(1, Math.Round(_duration / 50));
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
            ShowMessage("This stream is live. You can record it or save a part that already aired.");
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
            ? playlist.ListsPlaylists ? "This page lists playlists, not videos. Open one of them and paste its link." : "This playlist has no videos."
            : "Tick the videos you want. Add a start and end to a row to download only that section.");
        UpdateSelectedCount();
    }

    // ---- Range ----

    void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncing) return;
        double start = StartSlider.Value, end = EndSlider.Value;
        bool startMoved = ReferenceEquals(sender, StartSlider);
        double gap = Math.Min(1, _duration);
        // Only the slider that moved is rounded; the other can hold a precise time, such as a chapter's.
        if (startMoved) start = Math.Min(RangeEdit.Snap(start, _duration), Math.Max(0, end - gap));
        else end = Math.Max(RangeEdit.Snap(end, _duration), Math.Min(_duration, start + gap));
        SetRange(start, end);
    }

    void RangeBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) ApplyRangeBoxes(ReferenceEquals(sender, StartBox));
    }

    void RangeBox_LostFocus(object sender, RoutedEventArgs e) => ApplyRangeBoxes(ReferenceEquals(sender, StartBox));

    void ApplyRangeBoxes(bool startEdited)
    {
        if (_video is null) return;
        bool startOk = Timecode.TryParse(StartBox.Text, out var start), endOk = Timecode.TryParse(EndBox.Text, out var end);
        // The boxes show whole seconds; a box nobody changed keeps its precise value.
        if (StartBox.Text == Timecode.Format(StartSlider.Value)) start = StartSlider.Value;
        if (EndBox.Text == Timecode.Format(EndSlider.Value)) end = EndSlider.Value;
        var range = startOk && endOk ? RangeEdit.Apply(start, end, EndSlider.Value - StartSlider.Value, _duration, startEdited) : null;
        if (range is null)
        {
            // What was typed stays, and Download waits: otherwise it would quietly use the previous times.
            _badRange = true;
            MarkBox(StartBox, !startOk || (endOk && startEdited));
            MarkBox(EndBox, !endOk || (startOk && !startEdited));
            ShowMessage($"Enter times like 1:23:45 or 12:30, within the video's length of {Timecode.Format(_duration)}.", error: true);
            AddSectionButton.IsEnabled = false;
            UpdateDownloadButton();
            return;
        }
        if (MessageText.Tag is true) ShowMessage("");
        SetRange(range.Value.Start, range.Value.End);
    }

    static void MarkBox(TextBox box, bool wrong)
    {
        if (wrong) box.Foreground = box.BorderBrush = PlaylistRow.ErrorBrush;
        else { box.ClearValue(ForegroundProperty); box.ClearValue(BorderBrushProperty); }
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
        if (_badRange)
        {
            _badRange = false;
            MarkBox(StartBox, false);
            MarkBox(EndBox, false);
            ShowMessage("");
        }
        StartBox.Text = Timecode.Format(start);
        EndBox.Text = Timecode.Format(end);
        double length = Math.Max(0, end - start);
        LengthText.Text = _duration > 0 ? (IsWholeVideo ? "Whole video" : $"Selected {Timecode.Format(length)}") : "";
        UpdateSizes();
        CutPanel.IsEnabled = !IsWholeVideo || _sections.Count > 0;
        AddSectionButton.IsEnabled = !IsWholeVideo;
        UpdatePreviews();
        UpdateDownloadButton();
    }

    /// <summary>Shows what a download would come to: all the collected sections, or else the selected range.</summary>
    void UpdateSizes()
    {
        double length = _sections.Count > 0 ? _sections.Sum(s => s.Length) : Math.Max(0, EndSlider.Value - StartSlider.Value);
        foreach (var row in _qualities)
            row.Size = length > 0 ? "~" + SizeText(row.Option.EstimateBytes(length)) : "";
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
                UpdateLiveHint();
                if (LiveSectionRadio.IsChecked == true)
                {
                    DownloadButton.Content = "Download section";
                    DownloadButton.IsEnabled = !_busy && _tools is not null;
                    return;
                }
                DownloadButton.Content = "Record";
                // A recording and the queue don't run at the same time.
                DownloadButton.IsEnabled = !_busy && !_queueRunning && _recorder is not null;
                return;
            }
            DownloadButton.Content = _sections.Count switch
            {
                0 => _video is null || IsWholeVideo ? "Download video" : "Download section",
                1 => "Download 1 section",
                var n => $"Download {n} sections",
            };
            DownloadButton.IsEnabled = !_busy && _video is not null && _video.Live != LiveState.Upcoming && QualityList.SelectedItem is not null
                && (!_badRange || _sections.Count > 0);
        }
    }

    void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_playlist is not null) EnqueuePlaylist();
        else if (_video?.Live == LiveState.IsLive && LiveSectionRadio.IsChecked == true) EnqueueLiveSection();
        else if (_video?.Live == LiveState.IsLive) _ = RecordAsync();
        else EnqueueVideo();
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
            var result = await _recorder.RunAsync(_video, pref, start, _folder, progress, _cts!.Token);
            _recording = false;
            _lastFile = result.Path;
            StatusText.Text = $"Saved {Path.GetFileName(_lastFile)}";
            ShowButton.Visibility = Visibility.Visible;
            if (result.Note is { } note)
                ShowMessage($"The recording broke off early, so only the part until then is saved. The reason: {note}", error: true);
            _notifier.Show(result.Note is null ? "Recording saved" : "The recording broke off early", _video.Title);
        }
        catch (Exception ex)
        {
            _recording = false;
            StatusText.Text = "";
            ShowMessage(Explain(ex), error: true);
            _notifier.Show("Recording failed", Explain(ex));
        }
        finally
        {
            _recording = false;
            CancelButton.Content = "Cancel";
            Progress.IsIndeterminate = false;
            Progress.Value = 0;
            SetBusy(false);
            if (_closeWhenStopped) Close();
            else _ = RunQueueAsync(); // Anything resumed or retried during the recording was waiting for this.
        }
    }

    // ---- Queue ----

    static string RangeText(TimeRange? range) =>
        range is null ? "Whole video" : $"{Timecode.Format(range.Start)} to {(range.End >= TimeRange.OpenEnd ? "the end" : Timecode.Format(range.End))}";

    void EnqueueVideo()
    {
        if (_video is null || QualityList.SelectedItem is not QualityRow quality) return;
        var ranges = _sections.Count > 0 ? _sections.Cast<TimeRange?>().ToList()
            : [IsWholeVideo ? null : new TimeRange(StartSlider.Value, EndSlider.Value)];
        var mode = ExactRadio.IsChecked == true ? CutMode.Exact : CutMode.Lossless;
        var subtitles = (SubtitleBox.SelectedItem as ComboBoxItem)?.Tag as SubtitleTrack;
        string qualityText = quality.Option.Label == "Best available" ? quality.Option.Detail : quality.Option.Label;
        Enqueue(ranges.Select(range => new QueueItem
        {
            Job = new SavedDownload(_video.Title, $"{RangeText(range)} · {qualityText}", _folder, _video.Url,
                QualityCatalog.PreferenceFor(quality.Option), range, mode, subtitles?.Key),
            Request = new DownloadRequest(_video, quality.Option, range, mode, _folder, subtitles),
        }).ToList());
        _sections.Clear();
        ShowSections();
        ShowAdded(ranges.Count > 1 ? $"Added {ranges.Count} sections to the queue." : "Added to the queue.", " You can load another link while it downloads.");
    }

    void EnqueueLiveSection()
    {
        if (_video is null) return;
        var (aired, problem) = AiredRange.Read(LiveFromBox.Text, LiveToBox.Text, DateTimeOffset.Now);
        if (aired is null)
        {
            ShowMessage(problem!, error: true);
            return;
        }
        var choice = (ComboBoxItem)LiveQuality.SelectedItem;
        Enqueue([new QueueItem
        {
            Job = new SavedDownload(_video.Title, $"Aired {aired.From.LocalDateTime:H:mm:ss} to {aired.To.LocalDateTime:H:mm:ss} · {choice.Content}",
                _folder, _video.Url, (QualityPreference)choice.Tag, Aired: aired),
        }]);
        ShowAdded("Added to the queue.");
    }

    void ShowAdded(string text, string tip = "") => ShowMessage(text + (_paused ? " The queue is paused, so press Resume to start." : tip), saysPaused: _paused);

    // ---- Several sections of one video ----

    void AddSection_Click(object sender, RoutedEventArgs e)
    {
        var range = new TimeRange(StartSlider.Value, EndSlider.Value);
        if (!IsWholeVideo && !_sections.Contains(range)) _sections.Add(range);
        ShowSections();
    }

    void ShowSections()
    {
        SectionsPanel.Children.Clear();
        foreach (var section in _sections)
        {
            var button = new Button
            {
                Content = RangeText(section) + "  ✕",
                ToolTip = "Remove this section",
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0, 0, 6, 6),
                FontSize = 12,
            };
            button.Click += (_, _) => { _sections.Remove(section); ShowSections(); };
            SectionsPanel.Children.Add(button);
        }
        SectionsHint.Text = _sections.Count > 0 ? "Only the sections listed here are downloaded." : "";
        CutPanel.IsEnabled = !IsWholeVideo || _sections.Count > 0;
        UpdateSizes();
        UpdateDownloadButton();
    }

    // ---- Live choices ----

    void LiveChoice_Checked(object sender, RoutedEventArgs e)
    {
        if (IsInitialized) UpdateDownloadButton();
    }

    void UpdateLiveHint() => LiveHint.Text = LiveSectionRadio.IsChecked == true
        ? "The part goes into the queue like any other download. It may start and end a few seconds wide, and nothing is re-encoded."
        : _queueRunning
            ? "Recording has to wait until the queue is finished. To record now, press Pause in the queue first."
            : "Recording runs until you press Stop and save, or until the stream ends. It is saved as an MKV file without re-encoding.";

    void LiveBox_GotFocus(object sender, RoutedEventArgs e) => LiveSectionRadio.IsChecked = true;

    // ---- Queue kept between runs ----

    void SaveQueue()
    {
        _slot?.Save(_queue.Where(i => !i.IsFinished || i.State == QueueState.Failed).Select(i => i.Job with
        {
            Partial = i.Partial.Folder, Paused = _paused, Failed = i.State == QueueState.Failed ? i.Status : null,
        }));
    }

    void RestoreQueue()
    {
        if (_slot is not null) return;
        (_slot, var saved) = QueueSlot.Open();
        if (saved.Count == 0) return;
        _paused = saved.Any(job => job.Paused);
        var items = saved.Select(job => new QueueItem { Job = job, Partial = new PartialDownload { Folder = job.Partial } }).ToList();
        foreach (var item in items)
        {
            if (item.Job.Failed is { } why) item.Set(QueueState.Failed, why);
            else if (_paused && item.Partial.Folder is not null) item.Set(QueueState.Paused, "Paused");
        }
        int failed = items.Count(i => i.State == QueueState.Failed);
        Enqueue(items);
        ShowMessage(QueueSummary.DescribeRestored(items.Count - failed, failed, _paused), saysPaused: _paused);
    }

    // ---- New versions ----

    async Task CheckForUpdateAsync()
    {
        var current = typeof(MainWindow).Assembly.GetName().Version;
        if (current is null || await UpdateCheck.FindAsync(Http, current) is not { } update) return;
        UpdateButton.Content = $"Get version {update.Version}";
        UpdateButton.Tag = update.Page;
        UpdateButton.Visibility = Visibility.Visible;
    }

    void Update_Click(object sender, RoutedEventArgs e)
    {
        if (UpdateButton.Tag is string page) Process.Start(new ProcessStartInfo(page) { UseShellExecute = true });
    }

    void EnqueuePlaylist()
    {
        var chosen = _rows.Where(r => r.Selected).ToList();
        if (chosen.Count == 0) return;
        var choice = (ComboBoxItem)PlaylistQuality.SelectedItem;
        var pref = (QualityPreference)choice.Tag;

        var items = new List<QueueItem>();
        PlaylistRow? bad = null;
        foreach (var row in chosen)
        {
            var (range, problem) = row.ReadRange();
            if (problem is not null)
            {
                row.SetStatus(problem, failed: true);
                bad ??= row;
                continue;
            }
            items.Add(new QueueItem
            {
                Job = new SavedDownload(row.Entry.Title, $"{RangeText(range)} · {choice.Content}", _folder, row.Entry.Url, pref, range,
                    PlaylistExact.IsChecked == true ? CutMode.Exact : CutMode.Lossless,
                    PlaylistSubtitles.IsChecked == true ? SubtitleTrack.AutoPick : null),
                Mirror = row,
            });
        }
        if (bad is not null)
        {
            PlaylistList.ScrollIntoView(bad);
            ShowMessage("Some rows have times that can't be used. The Status column says what to correct.", error: true);
            return;
        }
        foreach (var item in items) item.Mirror!.SetStatus("Waiting");
        foreach (var row in chosen) row.Selected = false;
        Enqueue(items);
        ShowAdded(items.Count == 1 ? "Added 1 video to the queue." : $"Added {items.Count} videos to the queue.");
    }

    void Enqueue(IEnumerable<QueueItem> items)
    {
        foreach (var item in items) _queue.Add(item);
        UpdateQueueHeader();
        _ = RunQueueAsync();
    }

    /// <summary>Works through waiting items one at a time until none are left.</summary>
    async Task RunQueueAsync()
    {
        if (_queueRunning || _recording || _client is null || _downloader is null) return;
        _queueRunning = true;
        UpdateDownloadButton();
        var summary = new QueueSummary();
        try
        {
            while (!_paused && !_closeWhenStopped && _queue.FirstOrDefault(i => i.State == QueueState.Waiting) is { } item)
            {
                item.Cts = new CancellationTokenSource();
                var token = item.Cts.Token;
                item.Set(QueueState.Running, "Starting…");
                UpdateQueueHeader();
                QueueList.ScrollIntoView(item);
                var progress = new Progress<DownloadProgress>(p =>
                {
                    if (item.State != QueueState.Running || token.IsCancellationRequested) return;
                    item.Fraction = p.Fraction ?? item.Fraction; // It isn't known yet while a download starts or continues.
                    item.Set(QueueState.Running, Describe(p));
                    if (!_busy) ShowProgress(p.Fraction);
                });
                try
                {
                    var job = item.Job;
                    string? note = null;
                    // A video that was loaded in the window has been read already, so it can start at once.
                    if (item.Request is null && job.Aired is null && _lastEnded + Gap - DateTime.UtcNow is { } wait && wait > TimeSpan.Zero)
                    {
                        item.Set(QueueState.Running, "Starting in a few seconds…");
                        await Task.Delay(wait < Gap ? wait : Gap, token);
                    }
                    if (job.Aired is { } aired)
                    {
                        var result = await new LiveSectionDownloader(ToolsWithSignIn!, Http)
                            .RunAsync(job.Url, job.Title, job.Quality, aired, job.Folder, progress, token);
                        item.OutputPath = result.Path;
                        note = result.Note;
                    }
                    else
                    {
                        var request = item.Request;
                        if (request is null)
                        {
                            item.Set(QueueState.Running, "Reading…");
                            var probe = await _client.ProbeAsync(job.Url, wholePlaylist: false, token);
                            (request, note) = DownloadRequest.From(job, probe.Video ?? throw new ToolException("This link isn't a single video."));
                        }
                        var result = await _downloader.RunAsync(request, progress, token, item.Partial);
                        item.OutputPath = result.Path;
                        note ??= result.Note;
                    }
                    item.Set(QueueState.Done, note is null ? "Done" : $"Done, but {note}");
                    summary.Saved(item.Title);
                    _lastFile = item.OutputPath;
                    StatusText.Text = $"Saved {Path.GetFileName(item.OutputPath)}";
                    ShowButton.Visibility = Visibility.Visible;
                }
                catch (Exception) when (token.IsCancellationRequested && item.Partial.KeepWhenStopped)
                {
                    // Resume may have been pressed while the download was still stopping.
                    if (!_paused) item.Set(QueueState.Waiting, "Waiting");
                    else item.Set(QueueState.Paused, item.Partial.Folder is not null && item.Fraction is double f ? $"Paused at {f * 100:0}%" : "Paused");
                }
                catch (Exception) when (token.IsCancellationRequested)
                {
                    item.DiscardPartial(); // There is one when Cancel was pressed while it was still pausing.
                    item.Set(QueueState.Cancelled, "Cancelled");
                }
                catch (Exception ex) when (ErrorText.HitsEveryVideo(ex) && _queue.Any(i => i.State == QueueState.Waiting))
                {
                    // The rest would fail the same way, so all of it waits until the cause is gone.
                    var why = Explain(ex);
                    _paused = true;
                    item.Set(QueueState.Paused, why);
                    ShowMessage($"The queue is paused. {why.Replace("try again", "press Resume")}", error: true, saysPaused: true);
                    _notifier.Show("Downloads paused", why);
                }
                catch (Exception ex)
                {
                    // Whatever went wrong, only this download fails; the rest of the queue goes on.
                    item.Set(QueueState.Failed, Explain(ex));
                    summary.Failed(item.Title, item.Status);
                }
                finally
                {
                    item.Cts.Dispose();
                    item.Cts = null;
                    item.Partial.KeepWhenStopped = false;
                    _lastEnded = DateTime.UtcNow;
                    UpdateQueueHeader();
                }
            }
            if (!_paused && !_closeWhenStopped && summary.Describe() is { } done) _notifier.Show(done.Heading, done.Text);
        }
        finally
        {
            _queueRunning = false;
            if (!_busy)
            {
                Progress.IsIndeterminate = false;
                Progress.Value = 0;
            }
            UpdateQueueHeader();
            UpdateDownloadButton();
            if (_closeWhenStopped) Close();
        }
    }

    /// <summary>Stops the running download, either for good or to continue it later.</summary>
    void StopRunning(bool keep)
    {
        if (_queue.FirstOrDefault(i => i.State == QueueState.Running) is not { Cts: { } cts } item) return;
        item.Partial.KeepWhenStopped = keep;
        item.Set(QueueState.Running, keep ? "Pausing…" : "Cancelling…");
        cts.Cancel();
    }

    void Pause_Click(object sender, RoutedEventArgs e)
    {
        _paused = !_paused;
        if (_paused)
        {
            StopRunning(keep: true);
        }
        else
        {
            foreach (var item in _queue.Where(i => i.State == QueueState.Paused).ToList()) item.Set(QueueState.Waiting, "Waiting");
            StartQueue();
        }
        UpdateQueueHeader();
    }

    void StartQueue()
    {
        if (_recording) ShowMessage("The queue continues when the recording is finished.");
        _ = RunQueueAsync();
    }

    void QueueRetry_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is not QueueItem { CanRetry: true } item) return;
        item.Retry();
        UpdateQueueHeader();
        StartQueue();
    }

    void RetryFailed_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _queue.Where(i => i.State == QueueState.Failed).ToList()) item.Retry();
        UpdateQueueHeader();
        StartQueue();
    }

    void UpdateQueueHeader()
    {
        QueuePanel.Visibility = _queue.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        int waiting = _queue.Count(i => i.State == QueueState.Waiting);
        int running = _queue.Count(i => i.State == QueueState.Running);
        int done = _queue.Count(i => i.State == QueueState.Done);
        int failed = _queue.Count(i => i.State == QueueState.Failed);
        int paused = _queue.Count(i => i.State == QueueState.Paused);
        // With nothing left to resume, the next download should start by itself again.
        if (waiting + running + paused == 0) _paused = false;
        if (!_paused && _saysPaused) ShowMessage("");
        var parts = new List<string>();
        if (_paused) parts.Add($"paused, {waiting + running + paused} left");
        else
        {
            if (running > 0) parts.Add($"{running} downloading");
            if (waiting > 0) parts.Add($"{waiting} waiting");
        }
        if (done > 0) parts.Add($"{done} done");
        if (failed > 0) parts.Add($"{failed} failed");
        QueueTitle.Text = parts.Count == 0 ? "Queue" : "Queue · " + string.Join(", ", parts);
        ClearFinishedButton.IsEnabled = _queue.Any(i => i.IsFinished);
        PauseButton.Content = _paused ? "Resume" : "Pause";
        PauseButton.IsEnabled = CancelAllButton.IsEnabled = waiting + running + paused > 0;
        RetryFailedButton.Visibility = failed > 0 ? Visibility.Visible : Visibility.Collapsed;
        SaveQueue();
    }

    void QueueRemove_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is not QueueItem item) return;
        if (item.State == QueueState.Running)
        {
            StopRunning(keep: false);
            return;
        }
        if (item.State is QueueState.Waiting or QueueState.Paused) item.Mirror?.SetStatus("");
        item.DiscardPartial();
        _queue.Remove(item);
        UpdateQueueHeader();
    }

    void ClearFinished_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _queue.Where(i => i.IsFinished).ToList())
        {
            item.DiscardPartial();
            _queue.Remove(item);
        }
        UpdateQueueHeader();
    }

    void CancelAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _queue.Where(i => i.State is QueueState.Waiting or QueueState.Paused).ToList())
        {
            item.DiscardPartial();
            item.Set(QueueState.Cancelled, "Cancelled");
        }
        StopRunning(keep: false);
        UpdateQueueHeader();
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
            _settings = _settings with { Folder = _folder };
            _settings.Save();
        }
    }

    // ---- Sign-in ----

    ToolPaths? ToolsWithSignIn => _tools is null ? null : _tools with { SignInChoice = _settings.SignIn };

    void ApplyTools()
    {
        if (ToolsWithSignIn is not { } tools) return;
        _client = new YtDlpClient(tools);
        _downloader = new Downloader(tools);
        _recorder = new LiveRecorder(tools);
    }

    /// <summary>Shows the saved choice in the list without treating it as a new choice.</summary>
    void SelectSignIn(string? choice)
    {
        _selectingSignIn = true;
        var items = SignInBox.Items.Cast<ComboBoxItem>().ToList();
        var fileItem = items[^1];
        fileItem.Content = "Cookies file…";
        if (string.IsNullOrWhiteSpace(choice))
        {
            SignInBox.SelectedItem = items[0];
            SignInHint.Text = "Only needed for Premium quality, members-only or age-restricted videos.";
        }
        else if (items.FirstOrDefault(i => string.Equals((string)i.Tag, choice, StringComparison.OrdinalIgnoreCase)) is { } browser && browser != fileItem)
        {
            SignInBox.SelectedItem = browser;
            string name = SignIn.BrowserName(choice);
            SignInHint.Text = SignIn.IsChromium(choice)
                ? $"Windows often blocks reading {name}'s sign-in. If it doesn't work, use Firefox or a cookies file."
                : $"Uses the YouTube account you're signed in to in {name}. No password is asked for or stored.";
        }
        else
        {
            fileItem.Content = "Cookies file: " + Path.GetFileName(choice);
            SignInBox.SelectedItem = fileItem;
            SignInHint.Text = File.Exists(choice) ? "Uses the sign-in saved in that file." : "That cookies file is missing. Pick it again.";
        }
        _selectingSignIn = false;
    }

    void SignIn_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_selectingSignIn || SignInBox.SelectedItem is not ComboBoxItem item) return;
        string? choice = item.Tag as string;
        if (choice == "file")
        {
            var dialog = new OpenFileDialog
            {
                Title = "Choose a cookies file exported from your browser",
                Filter = "Cookies file (*.txt)|*.txt|All files|*.*",
            };
            if (dialog.ShowDialog(this) != true)
            {
                SelectSignIn(_settings.SignIn);
                return;
            }
            choice = dialog.FileName;
        }
        _settings = _settings with { SignIn = string.IsNullOrEmpty(choice) ? null : choice };
        _settings.Save();
        SelectSignIn(_settings.SignIn);
        ApplyTools();
    }

    // ---- Frame previews ----

    void UpdatePreviews()
    {
        var board = _video?.Storyboard;
        bool show = board is not null && _duration > 1 && _video?.Live != LiveState.IsLive;
        PreviewPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;
        int version = ++_previewVersion;
        _ = ShowPreviewAsync(StartPreview, board!, StartSlider.Value, version);
        _ = ShowPreviewAsync(EndPreview, board!, Math.Max(0, EndSlider.Value - 0.5), version);
    }

    async Task ShowPreviewAsync(Image target, YtDownloader.Core.Storyboard board, double seconds, int version)
    {
        if (board.Locate(seconds) is not { } tile) return;
        if (!_sheets.TryGetValue(tile.SheetUrl, out var loading)) _sheets[tile.SheetUrl] = loading = LoadSheetAsync(tile.SheetUrl);
        var sheet = await loading;
        if (version != _previewVersion) return;
        int x = tile.Column * board.TileWidth, y = tile.Row * board.TileHeight;
        target.Source = sheet is null || x + board.TileWidth > sheet.PixelWidth || y + board.TileHeight > sheet.PixelHeight
            ? null
            : new CroppedBitmap(sheet, new Int32Rect(x, y, board.TileWidth, board.TileHeight));
    }

    static async Task<BitmapSource?> LoadSheetAsync(string url)
    {
        try
        {
            var bytes = await Http.GetByteArrayAsync(url);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(bytes);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or NotSupportedException or IOException or ArgumentException)
        {
            return null;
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
        if (_queueRunning && _closeWhenStopped)
        {
            e.Cancel = true;
            return;
        }
        if (_queueRunning)
        {
            var answer = MessageBox.Show(this, "Downloads are still running. Close anyway? They continue the next time you open the app.", "YT Downloader",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            // The queue may have finished while the question was open.
            if (answer != MessageBoxResult.Yes || _queueRunning)
            {
                e.Cancel = true;
                if (answer != MessageBoxResult.Yes) return;
                // Close once the running download has stopped, keeping what it has for next time.
                _closeWhenStopped = true;
                StopRunning(keep: true);
                return;
            }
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

    void ShowMessage(string text, bool error = false, bool saysPaused = false)
    {
        _saysPaused = saysPaused;
        MessageText.Text = text;
        MessageText.Tag = error;
        MessageText.Foreground = error ? System.Windows.Media.Brushes.Firebrick : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x66, 0x66, 0x66));
    }

    static string Describe(DownloadProgress p) => p.Stage switch
    {
        DownloadStage.Starting => "Starting…",
        DownloadStage.Cutting => "Cutting…",
        DownloadStage.Finishing => "Finishing…",
        DownloadStage.Done => "Done",
        _ => "Downloading"
            + (p.Fraction is double f ? $" {f * 100:0}%" : "…")
            + (p.BytesPerSecond is double s ? $" · {s / 1e6:0.0} MB/s" : "")
            + (p.Eta is { } eta && eta.TotalSeconds >= 1 ? $" · {Timecode.Format(eta.TotalSeconds)} left" : ""),
    };

    static string SizeText(long bytes) =>
        bytes >= 1_000_000_000 ? $"{bytes / 1e9:0.0} GB" : $"{Math.Max(1, bytes / 1e6):0} MB";

    /// <summary>Says what went wrong in terms of what the user can do about it.</summary>
    string Explain(Exception ex) => ex switch
    {
        DirectoryNotFoundException => "Can't reach the save folder. Check that its drive is connected, then try again.",
        OperationCanceledException => "There was no answer in time. Check your connection and try again.",
        System.Text.Json.JsonException => "YouTube's answer couldn't be read. Try again.",
        ToolException or ArgumentException or IOException or UnauthorizedAccessException => ErrorText.Friendly(ex, _settings.SignIn),
        _ => $"Something unexpected went wrong: {ex.Message}",
    };
}
