using YtDownloader.Core;

namespace YtDownloader.Core.Tests;

/// <summary>A server that never answers.</summary>
sealed class SilentServer : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        throw new InvalidOperationException("Never gets here.");
    }
}

/// <summary>Reports at once, on the thread that reports, so a test sees every report by the time the work is done.</summary>
sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
{
    readonly Lock _lock = new();

    public void Report(T value)
    {
        lock (_lock) report(value);
    }
}
