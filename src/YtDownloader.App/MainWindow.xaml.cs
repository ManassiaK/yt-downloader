using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using YtDownloader.Core;

namespace YtDownloader.App;

/// <summary>
/// The app's one window. Its parts are in MainWindow.*.cs: loading a link, choosing a range, the queue,
/// live streams, and settings.
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "A window is finished with when it closes, and OnClosed releases them.")]
public partial class MainWindow : Window
{
    /// <summary>One client for the whole app, so that connections to YouTube are reused.</summary>
    static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        // Renewed now and then, so that a server YouTube has stopped using isn't kept for hours.
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        ConnectTimeout = TimeSpan.FromSeconds(20),
    });
    YtDlpClient? _client;
    Downloader? _downloader;
    LiveRecorder? _recorder;
    bool _recording;
    bool _closeWhenStopped;
    readonly ObservableCollection<QualityRow> _qualities = [];
    readonly ObservableCollection<PlaylistRow> _rows = [];
    readonly ObservableCollection<QueueItem> _queue = [];
    /// <summary>How many of the queue's items are being downloaded.</summary>
    int _running;
    /// <summary>The one among them that waits until YouTube may be asked about its video.</summary>
    QueueItem? _waitsForTurn;
    QueueSummary _summary = new();
    /// <summary>True from Pause until Resume. Nothing in the queue starts meanwhile.</summary>
    bool _paused;
    /// <summary>True while the message at the top says that the queue is paused, so that it goes when the pause ends.</summary>
    bool _saysPaused;
    readonly Notifier _notifier;
    /// <summary>Without this YouTube can block a long playlist partway.</summary>
    readonly LookUpPace _lookUps = LookUpPace.ForYouTube();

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
    readonly Dictionary<string, Task<BitmapSource?>> _sheets = [];
    int _previewVersion;
    readonly List<TimeRange> _sections = [];
    /// <summary>True while a video is shown whose link is also part of a playlist.</summary>
    bool _offersPlaylist;
    /// <summary>True while the chapters are brought in line with the range, which isn't a choice.</summary>
    bool _markingChapter;
    /// <summary>True while the start or end box holds something that isn't a usable time.</summary>
    bool _badRange;
    QueueSlot? _slot;

    public MainWindow()
    {
        InitializeComponent();
        _notifier = new Notifier(this);
        // On a small or strongly scaled screen the buttons at the bottom would be out of reach.
        Height = Math.Max(MinHeight, Math.Min(Height, SystemParameters.WorkArea.Height));
        _folder = string.IsNullOrWhiteSpace(_settings.Folder)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "YT Downloader")
            : _settings.Folder;
        ShowFolder();
        ShowTheme();
        MoreMenu.CustomPopupPlacementCallback = PlaceMoreMenu;
        Theme.Changed += ShowTheme;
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
            ("Audio only (MP3)", new(QualityKind.Mp3)),
        ];
        foreach (var (name, pref) in prefs) PlaylistQuality.Items.Add(new ComboBoxItem { Content = name, Tag = pref });
        PlaylistQuality.SelectedIndex = 0;
        foreach (var (name, pref) in prefs.Where(x => x.Pref.Kind is QualityKind.Best or QualityKind.MaxHeight))
            LiveQuality.Items.Add(new ComboBoxItem { Content = name, Tag = pref });
        LiveQuality.SelectedIndex = 0;
        UpdateLinkButton();
        UpdateDownloadButton();
        SourceInitialized += (_, _) => Theme.ColorTitleBar(this);
        Root.SizeChanged += (_, _) => ArrangeQueue();
        Loaded += async (_, _) =>
        {
            UrlBox.Focus();
            _ = CheckForUpdateAsync();
            await PrepareToolsAsync();
            if (_client is not null) RestoreQueue();
            ShowUpdateResult();
        };
    }

    // ---- First-run setup ----

    async Task PrepareToolsAsync()
    {
        SetBusy(true);
        ShowWork("Starting…");
        try
        {
            // The last report can arrive after the work has ended.
            var status = new Progress<string>(text => { if (Progress.IsIndeterminate) ShowWork(text); });
            _tools = await new ToolSetup(Http).PrepareAsync(status, _cts!.Token);
            ApplyTools();
        }
        catch (OperationCanceledException) when (_cts!.IsCancellationRequested)
        {
            // The window was closed.
        }
        catch (Exception ex)
        {
            // Without the helper programs nothing works, so whatever went wrong is shown and not lost.
            ShowMessage(Explain(ex), error: true);
        }
        finally
        {
            EndWork();
            SetBusy(false);
            if (_client is null) LinkButton.IsEnabled = false;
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
            ShowFolder();
            _settings = _settings with { Folder = _folder };
            _settings.Save();
        }
    }

    void ShowFolder()
    {
        // The last two names say enough. The whole path can be long, and is in the tip.
        var names = _folder.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        FolderText.Text = "Save to " + (names.Length > 2 ? Path.Combine(names[^2], names[^1]) : _folder);
        FolderButton.ToolTip = $"Downloads are saved in {_folder}. Press to choose another folder.";
    }

    void Show_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_lastFile is not null && File.Exists(_lastFile))
                Process.Start("explorer.exe", $"/select,\"{_lastFile}\"")?.Dispose();
            else if (Directory.Exists(_folder))
                Process.Start("explorer.exe", $"\"{_folder}\"")?.Dispose();
        }
        catch (Win32Exception)
        {
            ShowMessage($"Couldn't open File Explorer. The files are in {_folder}", error: true);
        }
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
        if (_running > 0 && _closeWhenStopped)
        {
            e.Cancel = true;
            return;
        }
        if (_running > 0)
        {
            bool close = new ConfirmWindow("Close while downloading?", "Downloads are still running. They continue the next time you open the app.", "Close anyway", "Keep open") { Owner = this }.ShowDialog() == true;
            // The queue may have finished while the question was open.
            if (!close || _running > 0)
            {
                e.Cancel = true;
                if (!close) return;
                // Close once the running downloads have stopped, keeping what they have for next time.
                _closeWhenStopped = true;
                StopRunning(keep: true);
                return;
            }
        }
        _cts?.Cancel();
        _updateCts?.Cancel();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _notifier.Dispose();
        _cts?.Dispose();
        _slot?.Dispose();
        base.OnClosed(e);
    }

    /// <summary>Shows a problem at the top of the window. The app uses it for what nothing else caught.</summary>
    internal void ShowError(string text) => ShowMessage(text, error: true);

    // ---- Helpers ----

    void SetBusy(bool busy, bool canCancel = false)
    {
        _busy = busy;
        if (busy)
        {
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
        }
        LinkButton.IsEnabled = WholePlaylistButton.IsEnabled = FolderButton.IsEnabled = !busy;
        VideoPanel.IsEnabled = PlaylistPanel.IsEnabled = !busy;
        CancelButton.IsEnabled = busy && canCancel;
        UpdateLinkButton();
        UpdateDownloadButton();
    }

    void ShowMessage(string text, bool error = false, bool saysPaused = false)
    {
        _saysPaused = saysPaused;
        // The offer to load the whole playlist stands until the next link, so it comes back when there is nothing else to say.
        if (text.Length == 0 && _offersPlaylist) text = "This link is also part of a playlist.";
        MessageRoom.IsOpen = text.Length > 0;
        // One that goes away keeps its words until it is gone.
        if (text.Length == 0) return;
        MessageText.Text = text;
        Ui.SetIsWrong(MessageBar, error);
        WholePlaylistButton.Visibility = _offersPlaylist && !error ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Says what the app is busy with: below the big shape while nothing is loaded yet, otherwise at the top.</summary>
    void ShowWork(string text)
    {
        bool empty = EmptyPanel.Visibility == Visibility.Visible;
        ShowMessage(empty ? "" : text);
        if (empty) ShowEmpty(text, EmptyHint.Visibility == Visibility.Visible, Visibility.Hidden);
        Progress.IsIndeterminate = true;
    }

    void EndWork()
    {
        Progress.IsIndeterminate = false;
        ShowEmpty("What do you want to download?", fade: true, Visibility.Visible);
    }

    void ShowEmpty(string title, bool fade, Visibility hint)
    {
        EmptyTitle.Text = title;
        EmptyHint.Visibility = hint;
        if (!fade) return;
        Motion.Go(EmptyTitle, OpacityProperty, 1, Spring.SlowEffects, from: 0);
        Motion.Go(EmptyHint, OpacityProperty, 1, Spring.SlowEffects, from: 0);
    }

    /// <summary>Lets a part of the window rise into place when it comes up.</summary>
    static void Appear(UIElement element)
    {
        if (element.RenderTransform is not TranslateTransform { IsFrozen: false } rise) element.RenderTransform = rise = new TranslateTransform();
        Motion.Go(rise, TranslateTransform.YProperty, 0, Spring.DefaultSpatial, from: 30);
        Motion.Go(element, OpacityProperty, 1, Spring.SlowEffects, from: 0);
    }

    /// <summary>Darkens the window while a question about it is open.</summary>
    internal void Darken(bool dark) => Motion.Go(Shade, OpacityProperty, dark ? 1 : 0, Spring.SlowEffects);

    static string Describe(DownloadProgress p) => p.Stage switch
    {
        DownloadStage.Starting => "Starting…",
        DownloadStage.Cutting => "Cutting…",
        DownloadStage.Converting => "Converting to MP3…",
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
        ToolException or ArgumentException or IOException or UnauthorizedAccessException => ErrorText.Friendly(ex, _tools?.FirefoxSignIn == true),
        _ => Unexpected(ex),
    };

    static string Unexpected(Exception ex)
    {
        ErrorLog.Write(ex);
        return $"Something unexpected went wrong: {ex.Message}";
    }
}
