# YT Downloader

A Windows program that downloads all of a YouTube video or livestream, or only a section of it, in the best quality YouTube serves and without re-encoding. It also downloads chosen videos from a playlist or channel and records streams that are live or saves a part that already aired. Subtitles can be saved alongside, and unfinished downloads continue the next time the app opens.

It is a window on top of [yt-dlp](https://github.com/yt-dlp/yt-dlp) and [ffmpeg](https://ffmpeg.org/).

## Layout

- `src/YtDownloader.Core` - the engine: reads a link, lists streams, builds and runs downloads. No window code.
- `src/YtDownloader.App` - the WPF window.
- `tests/YtDownloader.Core.Tests` - engine tests. They use saved yt-dlp output and never call YouTube.
- `tools/` - yt-dlp.exe for local development. Not committed.

## Install

Download the zip from the latest [release](../../releases), unzip it and run `YtDownloader.App.exe`.

Nothing else needs installing. On first run the app downloads its helper programs, checks each against its published checksum, and keeps them in `%LOCALAPPDATA%\YtDownloader\tools`:

- yt-dlp, from its official releases. The app checks for an update once a day.
- ffmpeg, from yt-dlp's builds, unless ffmpeg is already installed.
- Deno, which yt-dlp needs for YouTube, unless Node.js 22 or later or Deno 2 is already installed.

## Build

Needs the .NET 10 SDK.

```powershell
dotnet build YtDownloader.slnx
dotnet test YtDownloader.slnx
dotnet run --project src/YtDownloader.App
```

## Release

Push a tag such as `v0.1.0`. The release workflow runs the tests, builds a single self-contained exe and attaches it to a GitHub Release.
