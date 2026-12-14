# YT Downloader

A Windows program that downloads all of a YouTube video or livestream, or only a section of it, in the best quality YouTube serves and without re-encoding.

It is a window on top of [yt-dlp](https://github.com/yt-dlp/yt-dlp) and [ffmpeg](https://ffmpeg.org/).

## Layout

- `src/YtDownloader.Core` - the engine: reads a link, lists streams, builds and runs downloads. No window code.
- `src/YtDownloader.App` - the WPF window.
- `tests/YtDownloader.Core.Tests` - engine tests. They use saved yt-dlp output and never call YouTube.
- `tools/` - yt-dlp.exe for local development. Not committed.

## Build

Needs the .NET 10 SDK, ffmpeg on PATH, and Node 22 or later (yt-dlp uses it for YouTube).

```powershell
dotnet build YtDownloader.slnx
dotnet test YtDownloader.slnx
```
