using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using YtDownloader.Core;

namespace YtDownloader.App;

/// <summary>Loading a link, and putting what was chosen of it in the queue.</summary>
public partial class MainWindow
{
    // ---- Loading a link ----

    void Paste_Click(object sender, RoutedEventArgs e)
    {
        string text;
        try
        {
            text = Clipboard.ContainsText() ? Clipboard.GetText().Trim() : "";
        }
        catch (ExternalException)
        {
            // Another program has the clipboard open.
            ShowMessage("The clipboard is in use by another program. Try again.", error: true);
            return;
        }
        if (text.Length == 0) return;
        UrlBox.Text = text;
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
            var result = await _client.ProbeAsync(url, wholePlaylist, ct: _cts!.Token);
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

    void ShowAdded(string text, string tip = "") => ShowMessage(text + (_paused ? " The queue is paused, so press Resume to start." : tip), saysPaused: _paused);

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
}
