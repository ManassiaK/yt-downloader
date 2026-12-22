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
                            var probe = await _client.ProbeAsync(job.Url, ct: token);
                            (request, note) = DownloadRequest.From(job, probe.Video ?? throw new ToolException("This link isn't a single video."));
                        }
                        var result = await _downloader.RunAsync(request, progress, item.Partial, token);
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
