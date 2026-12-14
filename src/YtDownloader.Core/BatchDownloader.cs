namespace YtDownloader.Core;

/// <summary>One chosen video from a playlist (or a queue): what to fetch and which section, if any.</summary>
public sealed record BatchItem(string Url, string Title, QualityPreference Quality, TimeRange? Range = null, CutMode Cut = CutMode.Lossless);

public enum BatchItemState { Waiting, Reading, Downloading, Done, Failed }

public sealed record BatchUpdate(int Index, BatchItemState State, DownloadProgress? Progress = null, string? OutputPath = null, string? Error = null);

/// <summary>Downloads a list of videos one after another. A failed video doesn't stop the rest.</summary>
public sealed class BatchDownloader(YtDlpClient client, Downloader downloader)
{
    /// <summary>Returns the final state of every item, in order. Cancelling stops the whole batch.</summary>
    public async Task<IReadOnlyList<BatchUpdate>> RunAsync(
        IReadOnlyList<BatchItem> items, string outputDirectory, IProgress<BatchUpdate>? progress = null, CancellationToken ct = default)
    {
        var results = new BatchUpdate[items.Count];
        for (int i = 0; i < items.Count; i++) results[i] = new BatchUpdate(i, BatchItemState.Waiting);

        for (int i = 0; i < items.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = items[i];
            int index = i;
            try
            {
                progress?.Report(new BatchUpdate(index, BatchItemState.Reading));
                var probe = await client.ProbeAsync(item.Url, wholePlaylist: false, ct);
                var info = probe.Video ?? throw new ToolException("This link isn't a single video.");
                var quality = QualityCatalog.Resolve(QualityCatalog.Build(info), item.Quality);
                var range = item.Range is null ? null : TimeRange.Create(item.Range.Start, item.Range.End, info.Duration);

                var inner = new Progress<DownloadProgress>(p => progress?.Report(new BatchUpdate(index, BatchItemState.Downloading, p)));
                var path = await downloader.RunAsync(new DownloadRequest(info, quality, range, item.Cut, outputDirectory), inner, ct);
                results[i] = new BatchUpdate(index, BatchItemState.Done, OutputPath: path);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is ToolException or ArgumentException or IOException)
            {
                results[i] = new BatchUpdate(index, BatchItemState.Failed, Error: ex.Message);
            }
            progress?.Report(results[i]);
        }
        return results;
    }
}
