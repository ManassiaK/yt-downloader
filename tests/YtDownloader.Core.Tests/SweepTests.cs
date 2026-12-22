using System.Net;
using System.Net.Sockets;
using System.Text;
using YtDownloader.Core;

namespace YtDownloader.Core.Tests;

/// <summary>One test for each mistake found in the second sweep: mostly what happens when a disk or connection lets the app down.</summary>
public sealed class SweepTests : IDisposable
{
    readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ytd-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task A_recording_that_cannot_be_finished_is_never_deleted()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Stands in for yt-dlp: records something, and leaves a folder where the labels should be written, like a disk that can't be.
        var recorder = Path.Combine(_dir, "yt-dlp.cmd");
        File.WriteAllText(recorder, """
            @echo off
            :next
            if "%~1"=="" exit /b 1
            if "%~1"=="-P" goto found
            shift
            goto next
            :found
            echo recorded> "%~2\rec.mp4"
            mkdir "%~2\labels.txt"
            exit /b 0
            """.ReplaceLineEndings("\r\n"));
        var output = Path.Combine(_dir, "saved");
        var info = new MediaInfo("x", "Stream", null, null, LiveState.IsLive, "https://x/live", null, [], []);

        using var http = new HttpClient();
        var error = await Record.ExceptionAsync(() => new LiveRecorder(new ToolPaths(recorder, "ffmpeg", "ffprobe"), http)
            .RunAsync(info, QualityPreference.Best, LiveStart.Now, output));

        var kept = Assert.Single(Directory.GetFiles(output, "rec.mp4", SearchOption.AllDirectories));
        Assert.Contains(Path.GetDirectoryName(kept)!, Assert.IsType<ToolException>(error).Message);
    }

    [Fact]
    public async Task A_slow_disk_is_not_taken_for_a_broken_connection()
    {
        int asked = 0;
        using var http = new HttpClient(new Answers(() => { asked++; return new ByteArrayContent(new byte[10]); }));
        var patience = TimeSpan.FromMilliseconds(200);
        var got = await VideoServer.AskAsync<int>(http, (_, _) => Task.FromResult(new StreamAddress("https://x/", new Dictionary<string, string>())), TimeSpan.Zero,
            a => StreamSources.Request(a.Url, a.Headers),
            async (_, read) =>
            {
                int total = 0, n;
                while ((n = await read(new byte[5])) > 0)
                {
                    total += n;
                    await Task.Delay(patience * 3); // Writing it down.
                }
                return total;
            }, null, CancellationToken.None, patience);
        Assert.Equal(10, got);
        Assert.Equal(1, asked);
    }

    sealed class Answers(Func<HttpContent> content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content() });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_first_run_download_that_breaks_off_partway_says_so(bool reset)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var done = new CancellationTokenSource();
        var server = Task.Run(async () =>
        {
            for (bool file = false; ; file = true)
            {
                using var client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                _ = await stream.ReadAsync(new byte[4096]);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(file
                    ? "HTTP/1.1 200 OK\r\nContent-Length: 1000\r\n\r\nhalf"
                    : "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\n00"));
                if (!file) continue;
                await Task.Delay(200);
                // Either the connection is cut, or it stays open and nothing more ever comes.
                if (reset) client.LingerState = new LingerOption(true, 0);
                else await Task.Delay(Timeout.Infinite, done.Token).ContinueWith(_ => { }, TaskScheduler.Default);
                return;
            }
        });
        using var http = new HttpClient();
        var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
        var destination = Path.Combine(_dir, "tools", "x.exe");
        try
        {
            var error = await Record.ExceptionAsync(() => new ToolSetup(http, _dir) { Patience = TimeSpan.FromSeconds(1) }
                .DownloadCheckedAsync("X", url + "x.exe", url + "sums", _ => "00", destination, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(8)));
            Assert.Contains("Couldn't download X", Assert.IsType<ToolException>(error).Message);
        }
        finally
        {
            await done.CancelAsync();
            await server;
        }
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "tools")));
    }

    [Fact]
    public void Another_windows_queue_is_only_deleted_once_it_is_saved_here()
    {
        // A folder in its place stands in for a file that can't be written.
        Directory.CreateDirectory(Path.Combine(_dir, "queue.json"));
        var other = Path.Combine(_dir, "queue-2.json");
        QueueStore.Save([new SavedDownload("T", "D", _dir, "https://x/1", QualityPreference.Best)], other);

        var (slot, unfinished) = QueueSlot.Open(_dir, "ytd-test-" + Guid.NewGuid().ToString("N"));
        slot?.Dispose();

        Assert.Single(unfinished);
        Assert.Single(QueueStore.Load(other));
    }
}
