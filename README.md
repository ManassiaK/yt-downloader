# YT Downloader

**[Download for Windows](https://github.com/ManassiaK/yt-downloader/releases/latest/download/YtDownloader-Setup.exe)** or see [what it does](https://manassiak.github.io/yt-downloader/) first.

<picture>
  <source srcset="docs/pictures/video-dark.webp" media="(prefers-color-scheme: dark)">
  <img src="docs/pictures/video-light.webp" width="480" alt="The app with a film loaded and a part of it chosen">
</picture>

A Windows program that downloads all of a YouTube video or livestream, or only a section of it, in the best quality YouTube serves and without re-encoding. It also downloads chosen videos from a playlist or channel and records streams that are live or saves a part that already aired. The sound can also be saved alone, as it is or as an MP3. Subtitles can be saved alongside, and unfinished downloads continue the next time the app opens.

- Streams are fetched over many connections at once, and of a section only the part of the video that holds it. That also goes for a live stream that has just ended, which YouTube serves in thousands of small fragments for some hours.
- Recording a live stream from its start fetches what already aired the same way, many times faster than it aired, and then goes on with what airs.
- Downloads go into a queue that can be paused and resumed, also after closing the app. A failed download can be retried in the same way, and continues from what it already has.
- Up to five videos are downloaded at once. YouTube is asked about the videos of a long playlist with short waits in between, so that it doesn't block them. If it does, or the connection drops or the disk is full, the queue pauses itself instead of failing every video.
- Saved files carry the video's title, channel, date, link, chapters and cover image.
- A Windows notification says when the queue is finished, unless the window is in use.
- The window is light or dark, as Windows is, or the other one if you choose it with the button at the top.
- Copies that YouTube made itself, such as AI-enlarged video and volume-levelled sound, are left out.

It is a window on top of [yt-dlp](https://github.com/yt-dlp/yt-dlp) and [ffmpeg](https://ffmpeg.org/).

## Layout

- `src/YtDownloader.Core` - the engine: reads a link, lists streams, builds and runs downloads. No window code.
- `src/YtDownloader.App` - the WPF window. Its colours, icons, controls and light or dark are in `Look`.
- `tests/YtDownloader.Core.Tests` - engine tests. They use stand-ins for YouTube and the helper programs, and never go online. The ones that cut a real video need ffmpeg and are skipped without it.
- `installer` - the installation wizard, made with [Inno Setup](https://jrsoftware.org/isinfo.php).
- `docs` - the landing page, which GitHub Pages serves.
- `tools/` - yt-dlp.exe for local development. Not committed.

## Install

Needs Windows 10 (1809 or later) or 11, 64-bit. Download [YtDownloader-Setup.exe](https://github.com/ManassiaK/yt-downloader/releases/latest/download/YtDownloader-Setup.exe) and open it. It installs for your Windows account only, so it needs no administrator rights. The app isn't signed, so Windows may say "Windows protected your PC": press "More info", then "Run anyway".

To use it without installing, download the zip from the latest [release](../../releases/latest), unzip it and run `YtDownloader.App.exe`.

When there is a new version, the app offers it. "Update now" downloads it, checks it against its checksum on GitHub, and closes and reopens the app. Unfinished downloads go on afterwards, and it won't do this while a stream is being recorded.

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

The installer also needs Inno Setup 6. This leaves it and the zip in `artifacts`:

```powershell
./installer/build.ps1 -Version 0.9.0
```

## Release

Push a tag such as `v0.1.0`. The release workflow runs the tests, builds a single self-contained exe, installs and uninstalls it once, and attaches the installer and a zip to a GitHub Release. Started by hand under Actions, it does all of that without making a release.

## Look

The window follows the rules Google publishes for its own apps, [Material 3](https://m3.material.io). The app has nothing to do with Google and isn't endorsed by it.

- Font: [Google Sans](https://fonts.google.com/specimen/Google+Sans), under the SIL Open Font License. The licence is in `src/YtDownloader.App/Fonts/OFL.txt`, and inside the app beside the font.
- Icons: [Material Symbols](https://fonts.google.com/icons), under the Apache License 2.0.
- Films in the pictures: [Big Buck Bunny](https://peach.blender.org/) and other open movies, © Blender Foundation, under Creative Commons Attribution.

## Licence

The code is under the [MIT License](LICENSE). The font, the icons and the films in the pictures have their own licences, named under Look.
