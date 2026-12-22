using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using YtDownloader.Core;

namespace YtDownloader.App;

/// <summary>Choosing which part of a video to download: the sliders and boxes, extra sections, and frame previews.</summary>
public partial class MainWindow
{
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

    /// <summary>A press on the line brings the nearer handle there, and it can be dragged on from there.</summary>
    void RangeLine_MouseDown(object sender, MouseButtonEventArgs e)
    {
        double value = RangeLine.ValueAt(e.GetPosition(RangeLine).X);
        var nearer = Math.Abs(value - StartSlider.Value) <= Math.Abs(value - EndSlider.Value) ? StartSlider : EndSlider;
        nearer.Focus();
        nearer.Value = value;
        if (nearer.Template.FindName("PART_Track", nearer) is not Track { Thumb: { } thumb }) return;
        // The handle has to stand there before it is taken, or it would keep the distance it had to the pointer.
        nearer.UpdateLayout();
        thumb.RaiseEvent(new MouseButtonEventArgs(e.MouseDevice, e.Timestamp, MouseButton.Left) { RoutedEvent = MouseLeftButtonDownEvent });
    }

    /// <summary>In a narrow window the preview frames are smaller, so that the words between the boxes still fit.</summary>
    void RangeGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double width = RangeGrid.ActualWidth < 660 ? 88 : 144;
        StartFrame.Width = EndFrame.Width = width;
        StartFrame.Height = EndFrame.Height = width * 9 / 16;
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
            Ui.SetIsWrong(StartBox, !startOk || (endOk && startEdited));
            Ui.SetIsWrong(EndBox, !endOk || (startOk && !startEdited));
            ShowMessage($"Enter times like 1:23:45 or 12:30, within the video's length of {Timecode.Format(_duration)}.", error: true);
            AddSectionButton.IsEnabled = false;
            UpdateDownloadButton();
            return;
        }
        if (MessageRoom.IsOpen && Ui.GetIsWrong(MessageBar)) ShowMessage("");
        SetRange(range.Value.Start, range.Value.End);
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
            Ui.SetIsWrong(StartBox, false);
            Ui.SetIsWrong(EndBox, false);
            ShowMessage("");
        }
        StartBox.Text = Timecode.Format(start);
        EndBox.Text = Timecode.Format(end);
        double length = Math.Max(0, end - start);
        LengthText.Text = _duration > 0 ? (IsWholeVideo ? "Whole video" : $"Selected {Timecode.Format(length)}") : "";
        MarkChapter();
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

    static string RangeText(TimeRange? range) =>
        range is null ? "Whole video" : $"{Timecode.Format(range.Start)} to {(range.End >= TimeRange.OpenEnd ? "the end" : Timecode.Format(range.End))}";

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
                Style = (Style)FindResource("Chip"),
                Content = RangeText(section),
                ToolTip = "Remove this section",
            };
            Ui.SetIcon(button, Ui.Icon("Close"));
            button.SetResourceReference(BackgroundProperty, "Tone");
            button.SetResourceReference(BorderBrushProperty, "Tone");
            button.SetResourceReference(ForegroundProperty, "OnTone");
            button.Click += (_, _) => { _sections.Remove(section); ShowSections(); };
            SectionsPanel.Children.Add(button);
        }
        SectionsHint.Text = _sections.Count > 0 ? "Only the sections listed here are downloaded." : "";
        CutPanel.IsEnabled = !IsWholeVideo || _sections.Count > 0;
        UpdateSizes();
        UpdateDownloadButton();
    }

    // ---- Frame previews ----

    void UpdatePreviews()
    {
        var board = _video?.Storyboard;
        bool show = board is not null && _duration > 1 && _video?.Live != LiveState.IsLive;
        StartFrame.Visibility = EndFrame.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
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
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or NotSupportedException or IOException or ArgumentException)
        {
            return null;
        }
    }
}
