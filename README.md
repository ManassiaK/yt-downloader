# YT Downloader

A Windows program that downloads all of a YouTube video or livestream, or only a section of it, in the best quality YouTube serves and without re-encoding. It also downloads chosen videos from a playlist and records streams that are live.

It is a window on top of [yt-dlp](https://github.com/yt-dlp/yt-dlp) and [ffmpeg](https://ffmpeg.org/).

## Layout

- `src/YtDownloader.Core` - the engine: reads a link, lists streams, builds and runs downloads. No window code.
- `src/YtDownloader.App` - the WPF window.
- `tests/YtDownloader.Core.Tests` - engine tests. They use saved yt-dlp output and never call YouTube.
- `tools/` - yt-dlp.exe for local development. Not committed.

## Install

Download the zip from the latest [release](../../releases), unzip it and run `YtDownloader.App.exe`.

You also need ffmpeg and Node.js 22 or later:

```powershell
winget install Gyan.FFmpeg
winget install OpenJS.NodeJS.LTS
```

On first run the app downloads yt-dlp from its official releases, checks it against the published checksum, and keeps it in `%LOCALAPPDATA%\YtDownloader\tools`. It checks for a yt-dlp update once a day.

## Build

Needs the .NET 10 SDK.

```powershell
dotnet build YtDownloader.slnx
dotnet test YtDownloader.slnx
dotnet run --project src/YtDownloader.App
```

## Release

Push a tag such as `v0.1.0`. The release workflow runs the tests, builds a single self-contained exe and attaches it to a GitHub Release.
