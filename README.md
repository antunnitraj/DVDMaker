# DVDMaker

Turn a **video + (optional) subtitles** into a **DVD-Video `.iso`** you can burn to a disc and
play on old set-top DVD players and TVs. One small app, one external dependency (FFmpeg),
Windows **and** Linux.

- **Fast** — single-pass MPEG-2 encode using all CPU cores; everything after the encode
  (subtitles, DVD authoring, ISO mastering) happens **in-process, in pure C#**.
- **Maximum old-hardware compatibility** — DVD-spec MPEG-2, AC-3 448 kbps @ 48 kHz, correct
  anamorphic 4:3/16:9 geometry, real `VIDEO_TS` structure with NAV packets, UDF 1.02 bridge ISO.
- **Selectable subtitles, DVD Flick style** — rendered like DVD Flick (Verdana 26 bold, white
  with black outline, bottom-centered) and muxed as a real, toggle-on/off DVD subpicture stream.
- **Simple** — pick a video, pick where to save, press one button. Chapter marks every 5 minutes.
  A sound plays when the ISO is done.

## Download

Grab the latest from **[Releases](../../releases)**:

| OS | File |
|----|------|
| Windows 10/11 x64 | `DVDMaker-win-x64.exe` — single file, nothing to install |
| Linux x86_64 (glibc, ~2018+) | `DVDMaker-x86_64.AppImage` — `chmod +x`, run |

**FFmpeg is the only requirement.**
- Windows: the app offers a one-click *Install FFmpeg* (winget), or get it from
  [gyan.dev](https://www.gyan.dev/ffmpeg/builds/).
- Linux: `sudo apt install ffmpeg` / `sudo dnf install ffmpeg` / `sudo pacman -S ffmpeg`.

## How it works

```
video ──ffmpeg──▶ DVD-compliant MPEG-2 PS ──┐
subs ──render──▶ SPU subpicture stream ──mux┴─▶ VIDEO_TS (VOB+NAV+IFO) ──▶ UDF/ISO9660 .iso
        (in-process C# ports of spumux, dvdauthor and mkisofs -dvd-video -udf)
```

FFmpeg encodes to a DVD-compliant MPEG-2 program stream (720×576 PAL / 720×480 NTSC, AC-3).
Everything downstream is implemented in this repo:

- `Core/Spu` — subtitle SPU encoding + program-stream muxing (port of dvdauthor's *spumux*),
- `Core/DvdAuthor` — VOBU/NAV-packet generation and IFO/BUP authoring (port of *dvdauthor*),
- `Core/Iso` — ISO9660 + UDF 1.02 bridge mastering (clone of `mkisofs -dvd-video -udf`),
- `Core/Text` — DVD Flick-faithful subtitle rendering (GDI on Windows, Skia on Linux).

The bitrate is computed to fill a single-layer DVD-5 (with a 9 Mbps ceiling), and legacy
Central-European subtitle files (Windows-1250) are auto-detected alongside UTF-8.

## Building from source

Requires the .NET 8 SDK.

```powershell
# Windows single-file EXE  ->  dist\DVDMaker.exe
.\build.ps1
```

```bash
# Linux AppImage
dotnet publish DVDMaker.csproj -c Release -r linux-x64 -o out/linux \
    -p:PublishSingleFile=false -p:IncludeNativeLibrariesForSelfExtract=false
PUBLISH_DIR=out/linux VERSION=2.0.0 packaging/linux/build-appimage.sh
```

### Releases (maintainers)

Push a tag and CI does the rest — builds both binaries and attaches them to a GitHub Release:

```bash
git tag v2.0.0 && git push origin v2.0.0
```

### Tests

`tests/Verify` is a local parity harness that compares this codebase's output against the
original reference tools (dvdauthor/spumux/mkisofs binaries placed in `tests/reference-tools/`,
golden fixtures generated into `tests/fixtures/`). Those folders are intentionally not in the
repo; see `tests/Verify/Program.cs` for the commands.

## Tips for old players

- Prefer **DVD-R** media and burn at a low speed (4×) for the best compatibility.
- 4:3 is the safest aspect for very old TVs; widescreen content gets letterboxed correctly.
- Windows: right-click the ISO → *Burn disc image*. Linux: `growisofs`, Brasero, K3b…

## License & credits

**GPL-2.0-or-later** — see [LICENSE](LICENSE). This project ports/derives from:

- [dvdauthor](https://dvdauthor.sourceforge.net/) (GPL-2+) — DVD authoring + spumux logic,
- [DVD Flick](https://www.dvdflick.net/) by Dennis Meuwissen (GPL-2+) — subtitle rendering style,
- `mkisofs -dvd-video -udf` behavior (cloned from observed output for compatibility).

FFmpeg is a separate install and is not distributed with this app.
