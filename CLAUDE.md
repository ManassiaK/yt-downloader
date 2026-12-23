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
- The queue (`MainWindow.Queue.cs` in the app) runs up to five downloads at once, which share the connections in `PieceFile`. `LookUpPace` decides when the next video may be looked up.
- `LiveRecorder` records: from now on with yt-dlp, from the start with `LiveCatchUp`. `LiveSectionDownloader` (`LiveSection.cs`) saves a part that aired.
- `CutPlanner` builds the ffmpeg and ffprobe commands for cuts, `Finisher` (`Labels.cs`) the one that joins and labels, and that makes an MP3.
- `ErrorText.HitsEveryVideo` decides whether an error pauses the whole queue. Such an error must never lead to another try.
- `WorkFolder` holds unfinished files in `.partial-*` inside the save folder. An unfinished recording is never deleted.

`src/YtDownloader.App` is one window, `MainWindow`, split by area into partial files. It has no tests, so say so when a change there is only built and not tried.

What it looks like is in `src/YtDownloader.App/Look`:

- `Light.xaml`, `Dark.xaml` and `Contrast.xaml` (for high contrast in Windows) hold the same colours by the same names. `Theme` swaps them while the app runs, so they are always `DynamicResource`, also in code (`SetResourceReference`).
- `Controls.xaml` has the style of every control. WPF's own theme isn't used, so a kind of control that isn't in there yet looks like Windows 7.
- `Surface` draws what can be pressed, `Marks.cs` switches, ticks, dots and slider handles, `Drawings.cs` the icons, the progress line (flat on purpose: Google's wavy one wasn't liked), the range line and the shape that shows loading. `Opening.cs` has what unfolds (menus, tips, the offer of a new version) and what makes room for itself. `Ui` has the attached properties.
- Everything that moves goes through `Motion`, which has Google's own springs and curves and does nothing gradually when Windows' animations are off. The numbers are from Jetpack Compose and material-web, so look there before changing one. Buttons never swing past their shape, rows and switches do.
- Act on `Checked` and not on `Click` for something that is chosen: a screen reader chooses it without a click. The second line of a choice is its help text.
- While a button is held down the pointer counts as being on the button and not on what is in it, so `Surface` gets that from the button (`IsLit`). A popup stands where its outermost part is, so that part must not be the one that is scaled.
- One main button (`MainButton`) stands out at a time, text is in sentence case and only Regular or Medium, and lists are rows with 2 between them and round outer corners.

The installer is `installer/setup.iss`, built by `installer/build.ps1`:

- It refuses to go on while a window is open, which it knows from the names in `QueueSlot`, so that no recording is cut off. Keep the two in step.
- Its uninstaller can delete `%LOCALAPPDATA%\YtDownloader`. Test that only with a build that has `/DDataFolder=YtDownloader-test`, or this PC's own settings go.
- The app updates itself with it (`AppUpdate`, `MainWindow.Update.cs`): `/REOPEN=` is the app to wait for, replace and open again, also after a failure, and `/PORTABLE=yes` is for a copy from the zip. Versions that are out there start the newest installer with these, so they must keep working.
- To try an update without a release, build two versions from a copy of the project in which the address in `UpdateCheck`, the names in `QueueSlot`, `AppSettings.DataDirectory` and `AppId` are others, and serve the newer one with a small web server.
- `AppId` and the name `YtDownloader-Setup.exe` must stay: updates and the download buttons go by them.

The landing page is `docs/index.html`, in one file, and is live a minute after a push to `main`. Its colours are copies of the ones in `Look`, and its fonts are the app's, cut down to Latin letters. Pictures of the app only show Blender's open films, which may be shared.

## Rules that are easy to break

- Never call YouTube from a test. Real runs by hand must be few: they can get this PC's connection blocked.
- The connection counts, pace and waits in `PieceFile`, `FragmentStream`, `VideoServer` and `LookUpPace` were measured against YouTube, and the comments there say how. Don't raise them without measuring again.
- The only sign-in is the one from Firefox, in the menu at the top right, and it is meant to stay out of sight. Chrome and its relatives lock and encrypt their cookies, so offering those only led to downloads that failed.
- New stream addresses are refused for some seconds, until yt-dlp's `available_at`. `StreamSources.Renewing` waits for that.
- WebM fragments don't say how long they are, so their times are read from their packets.
- Files have CRLF line endings. Scripted edits have to keep them.
- Comments and messages are plain sentences. An error the user sees is a `ToolException` that says what to do.

- `WorkArea` on this PC is 898 wide, so the layout with the queue beside the video (`ArrangeQueue`, from 1160) only shows here when the content is scaled down.

## Tests

- Names are sentences with underscores.
- `FakeTools.cs` makes the tests' own exe play yt-dlp, ffmpeg and ffprobe. `Scenario` sets what yt-dlp answers and records what it was asked. Use these for anything that starts a program.
- `RealFfmpegTests` cut a real video. They are skipped without ffmpeg, which includes GitHub, so run them here after changing cuts or labels.
- `ToolSetupTests` change PATH for the whole process and so run alone.
- Pass a pause of zero to code that retries. Where a test depends on order, wait for the thing itself (`SpinWait.SpinUntil`) and not for a time: timed tests failed at random on a busy PC.
- `RegressionTests`, `ReviewTests`, `SweepTests` and `SpeedTests` are named after past rounds of work. Put new tests in the file of their area.
- `tools/yt-dlp.exe` (not committed) is the development copy, and it wins over the installed one.
