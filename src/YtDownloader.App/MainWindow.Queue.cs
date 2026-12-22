using System.IO;
using System.Windows;
using System.Windows.Controls;
using YtDownloader.Core;

namespace YtDownloader.App;

/// <summary>The download queue: running it, pausing and retrying, and keeping it between runs.</summary>
public partial class MainWindow
{
    void Enqueue(IEnumerable<QueueItem> items)
    {
        foreach (var item in items) _queue.Add(item);
        UpdateQueueHeader();
        RunQueue();
    }

    /// <summary>
    /// How many videos are downloaded at once. Measured with five: 13 seconds together, and 31 one after
    /// the other without any pauses. Mostly that is because the others go on while one is looked up.
    /// </summary>
    const int AtOnce = 5;

    /// <summary>True for a video that YouTube has to be asked about before it can be downloaded.</summary>
    static bool NeedsLookUp(QueueItem item) => item.Request is null && item.Job.Aired is null;

    /// <summary>Starts waiting items until enough of them are running or none are left.</summary>
    void RunQueue()
    {
        if (_recording || _client is null || _downloader is null) return;
        // While one waits for its turn to be looked up, others that need that too stay in line behind it.
        while (_running < AtOnce && !_paused && !_closeWhenStopped
            && _queue.FirstOrDefault(i => i.State == QueueState.Waiting && (_waitsForTurn is null || !NeedsLookUp(i))) is { } item)
        {
            if (_running++ == 0)
            {
                _summary = new();
                UpdateDownloadButton();
            }
            _ = RunAsync(item);
        }
    }

    /// <summary>Downloads one item. Whatever happens to it, the next one starts after it.</summary>
    async Task RunAsync(QueueItem item)
    {
        item.Cts = new CancellationTokenSource();
        var token = item.Cts.Token;
        item.Set(QueueState.Running, "Starting…");
        UpdateQueueHeader();
        QueueList.ScrollIntoView(item);
        // Where there isn't room for all that are running, the first of them matters most.
        QueueList.ScrollIntoView(_queue.First(i => i.State == QueueState.Running));
        var progress = new Progress<DownloadProgress>(p =>
        {
            if (item.State != QueueState.Running || token.IsCancellationRequested) return;
            // How far these are isn't known, so their fraction would stand still.
            item.Report(p.Stage is DownloadStage.Cutting or DownloadStage.Converting ? null : p.Fraction, Describe(p));
        });
        try
        {
            var job = item.Job;
            string? note = null;
            // A video that was loaded in the window has been read already, so it can start at once.
            if (NeedsLookUp(item)) await TakeTurnAsync(item, token);
            if (job.Subtitles is not null) _lookUps.Count(); // These are asked for apart from the video.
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
                    var probe = await _client!.ProbeAsync(job.Url, ct: token);
                    (request, note) = DownloadRequest.From(job, probe.Video ?? throw new ToolException("This link isn't a single video."));
                    // After a pause it needn't be looked up again, unless there was something to say about it.
                    if (note is null) item.Request = request;
                }
                var result = await _downloader!.RunAsync(request, progress, item.Partial, token);
                item.OutputPath = result.Path;
                note ??= result.Note;
            }
            item.Set(QueueState.Done, note is null ? "Done" : $"Done, but {note}");
            _summary.Saved(item.Title);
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
        catch (Exception ex) when (ErrorText.HitsEveryVideo(ex) && _queue.Any(i => i != item && i.State is QueueState.Waiting or QueueState.Running or QueueState.Paused))
        {
            PauseBecause(item, Explain(ex));
        }
        catch (Exception ex)
        {
            // Whatever went wrong, only this download fails; the rest of the queue goes on.
            item.Set(QueueState.Failed, Explain(ex));
            _summary.Failed(item.Title, item.Status);
        }
        finally
        {
            item.Cts.Dispose();
            item.Cts = null;
            item.Partial.KeepWhenStopped = false;
            if (item.IsFinished) item.Request = null;
            _running--;
            UpdateQueueHeader();
        }
        RunQueue();
        if (_running > 0) return;
        if (!_paused && !_closeWhenStopped && _summary.Describe() is { } done) _notifier.Show(done.Heading, done.Text);
        UpdateDownloadButton();
        if (_closeWhenStopped) Close();
    }

    /// <summary>Waits until YouTube may be asked about an item's video.</summary>
    async Task TakeTurnAsync(QueueItem item, CancellationToken ct)
    {
        var wait = _lookUps.Take();
        if (wait == TimeSpan.Zero) return;
        _waitsForTurn = item;
        item.Set(QueueState.Running, "Starting in a few seconds…");
        try { await Task.Delay(wait, ct); }
        catch (OperationCanceledException)
        {
            _lookUps.GiveBack();
            throw;
        }
        finally { _waitsForTurn = null; }
        RunQueue(); // The next one can get in line for its turn.
    }

    /// <summary>Pauses the queue because the rest of it would fail the same way, until the cause is gone.</summary>
    void PauseBecause(QueueItem item, string why)
    {
        item.Set(QueueState.Paused, why);
        if (_paused) return;
        _paused = true;
        // Those that are downloading may still make it, and if not they end up here too. No other video is looked up, though.
        if (_waitsForTurn is { } next) Stop(next, keep: true);
        ShowMessage($"The queue is paused. {why.Replace("try again", "press Resume")}", error: true, saysPaused: true);
        _notifier.Show("Downloads paused", why);
    }

    /// <summary>Stops a running download, either for good or to continue it later.</summary>
    static void Stop(QueueItem item, bool keep)
    {
        // One that is being cancelled already stays cancelled when the queue is paused.
        if (item.Cts is not { } cts || (keep && cts.IsCancellationRequested)) return;
        item.Partial.KeepWhenStopped = keep;
        item.Set(QueueState.Running, keep ? "Pausing…" : "Cancelling…");
        cts.Cancel();
    }

    /// <summary>Stops all running downloads, either for good or to continue them later.</summary>
    void StopRunning(bool keep)
    {
        foreach (var item in _queue.Where(i => i.State == QueueState.Running).ToList()) Stop(item, keep);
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
        RunQueue();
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
        if (_queue.Count > 0 && QueuePanel.Visibility != Visibility.Visible) Appear(QueuePanel);
        QueuePanel.Visibility = _queue.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ArrangeQueue();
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
        QueueTitle.Text = string.Join(", ", parts);
        QueueTitle.ToolTip = parts.Count > 0 ? QueueTitle.Text : null;
        ClearFinishedButton.IsEnabled = _queue.Any(i => i.IsFinished);
        PauseButton.Content = _paused ? "Resume" : "Pause";
        Ui.SetIcon(PauseButton, Ui.Icon(_paused ? "PlayArrow" : "Pause"));
        PauseButton.IsEnabled = CancelAllButton.IsEnabled = waiting + running + paused > 0;
        RetryFailedButton.Visibility = failed > 0 ? Visibility.Visible : Visibility.Collapsed;
        SaveQueue();
    }

    /// <summary>Puts the queue beside the video when the window is wide enough for both, and below it otherwise.</summary>
    void ArrangeQueue()
    {
        const double Wide = 1160, Side = 420;
        bool beside = _queue.Count > 0 && Root.ActualWidth >= Wide;
        SideColumn.Width = beside ? new GridLength(Side) : GridLength.Auto;
        Grid.SetRow(QueuePanel, beside ? 1 : 4);
        Grid.SetRowSpan(QueuePanel, beside ? 5 : 1);
        Grid.SetColumn(QueuePanel, beside ? 1 : 0);
        QueuePanel.Margin = beside ? new Thickness(8, 14, 16, 16) : new Thickness(16, 8, 16, 0);
        Grid.SetColumnSpan(BottomBar, beside ? 1 : 2);
        // Beside the video there is only room for these buttons below the title.
        Grid.SetRow(QueueButtons, beside ? 1 : 0);
        Grid.SetColumn(QueueButtons, beside ? 0 : 1);
        Grid.SetColumnSpan(QueueButtons, beside ? 3 : 1);
        QueueButtons.Margin = beside ? new Thickness(-14, 6, 0, 0) : default;
        // Below the video it gets less than half of what the rest of the window leaves for the two of them.
        const double Rest = 320;
        QueueList.MaxHeight = beside ? double.PositiveInfinity : Math.Max(100, (Root.ActualHeight - Rest) * 0.44);
    }

    void QueueRemove_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is not QueueItem item) return;
        if (item.State == QueueState.Running)
        {
            Stop(item, keep: false);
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
}
