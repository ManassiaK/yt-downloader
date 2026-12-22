using System.IO;
using System.Windows;
using System.Windows.Controls;
using YtDownloader.Core;

namespace YtDownloader.App;

/// <summary>Live streams: recording one, or queueing a part of it that already aired.</summary>
public partial class MainWindow
{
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
                : $"Recording {Timecode.Format(p.Elapsed.TotalSeconds)} · {SizeText(p.Bytes)}" + (p.Behind is { TotalSeconds: > 60 } behind
                    ? $" · catching up, {Timecode.Format(Math.Round(behind.TotalSeconds))} behind live" : "");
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
}
