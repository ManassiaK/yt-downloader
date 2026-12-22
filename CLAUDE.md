# YT Downloader: notes for Claude

What the app does, how it is built and how it is released is in [README.md](README.md). This is what the code doesn't say at a glance.

## Commands

```powershell
dotnet build YtDownloader.slnx -c Release
dotnet test YtDownloader.slnx -c Release --no-build
dotnet test tests/YtDownloader.Core.Tests -c Release --filter "FullyQualifiedName~DownloaderTests"
dotnet test tests/YtDownloader.Core.Tests -c Release --collect:"XPlat Code Coverage" --results-directory <folder outside the repo>
```

- Build Release before committing. Only there do warnings count as errors, as they do on GitHub.
- Every push to `main` is built and tested on GitHub. A `v*` tag publishes a release, so only push one when asked. `git log <latest tag>..main` shows what users don't have yet.

## Where things are

In `src/YtDownloader.Core`:

- `Downloader` runs a download: addresses, fetching, cutting, labels, saving. When YouTube refuses a stream before anything worth keeping came in, yt-dlp gets to try.
- `PieceFile` fetches a stream that is one file. `FragmentStream` fetches one that comes in numbered fragments (live, or ended some hours ago). Both ask through `VideoServer`, which handles retries, refusals and new addresses.
- `LiveRecorder` records: from now on with yt-dlp, from the start with `LiveCatchUp`. `LiveSectionDownloader` (`LiveSection.cs`) saves a part that aired.
- `CutPlanner` builds the ffmpeg and ffprobe commands for cuts, `Finisher` (`Labels.cs`) the one that joins and labels.
- `ErrorText.HitsEveryVideo` decides whether an error pauses the whole queue. Such an error must never lead to another try.
- `WorkFolder` holds unfinished files in `.partial-*` inside the save folder. An unfinished recording is never deleted.

`src/YtDownloader.App` is one window, `MainWindow`, split by area into partial files. It has no tests, so say so when a change there is only built and not tried.

## Rules that are easy to break

- Never call YouTube from a test. Real runs by hand must be few: they can get this PC's connection blocked.
- The connection counts, pace and waits in `FragmentStream` and `VideoServer` were measured against YouTube, and the comments there say how. Don't raise them without measuring again.
- New stream addresses are refused for some seconds, until yt-dlp's `available_at`. `StreamSources.Renewing` waits for that.
- WebM fragments don't say how long they are, so their times are read from their packets.
- Files have CRLF line endings. Scripted edits have to keep them.
- Comments and messages are plain sentences. An error the user sees is a `ToolException` that says what to do.

## Tests

- Names are sentences with underscores.
- `FakeTools.cs` makes the tests' own exe play yt-dlp, ffmpeg and ffprobe. `Scenario` sets what yt-dlp answers and records what it was asked. Use these for anything that starts a program.
- `RealFfmpegTests` cut a real video. They are skipped without ffmpeg, which includes GitHub, so run them here after changing cuts or labels.
- `ToolSetupTests` change PATH for the whole process and so run alone.
- Pass a pause of zero to code that retries. Where a test depends on order, wait for the thing itself (`SpinWait.SpinUntil`) and not for a time: timed tests failed at random on a busy PC.
- `RegressionTests`, `ReviewTests`, `SweepTests` and `SpeedTests` are named after past rounds of work. Put new tests in the file of their area.
- `tools/yt-dlp.exe` (not committed) is the development copy, and it wins over the installed one.
