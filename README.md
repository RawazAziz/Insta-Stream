<p align="center">
  <img src="src/InstaStream.UI/Assets/instastream-logo.png" width="120" alt="Insta Stream Logo" />
</p>

<h1 align="center">Insta Stream  </h1>

<p align="center">
  An <strong>InstaPlayout alternative</strong> — Windows WPF broadcast playout, live input switching, SkiaSharp CG graphics, and LAN remote control console built on .NET 8.
</p>

<p align="center">
  <a href="https://github.com/RawazAziz/Insta-Stream/releases">
    <img src="https://img.shields.io/github/downloads/RawazAziz/Insta-Stream/total?label=Downloads&style=for-the-badge&color=2b7fd4" alt="Total Downloads" />
  </a>
  <a href="https://github.com/RawazAziz/Insta-Stream/releases/latest">
    <img src="https://img.shields.io/github/v/release/RawazAziz/Insta-Stream?label=Version&style=for-the-badge&color=1e6b42" alt="Latest Release" />
  </a>
  <a href="https://github.com/RawazAziz/Insta-Stream/stargazers">
    <img src="https://img.shields.io/github/stars/RawazAziz/Insta-Stream?style=for-the-badge&color=d98218" alt="GitHub Stars" />
  </a>
</p>

<p align="center">
  <a href="https://github.com/RawazAziz/Insta-Stream/blob/master/promo/InstaStream_Promo_16x9_60s.mp4">
    <img src="promo/InstaStream_Promo_Preview.gif" width="800" alt="Insta Stream 60s Promo Video Preview" />
  </a>
  <br />
  <sub>
    <a href="https://github.com/RawazAziz/Insta-Stream/blob/master/promo/InstaStream_Promo_16x9_60s.mp4">▶ Watch Full 60s Promo Video (1080p60 with Audio)</a>
  </sub>
</p>

---

## Features

- **Dual-Monitor Playout Console (Preview & Program):** Cue, preview, trim (`In`/`Out`), split-on-trim, drag-and-drop reorder, and instant `TAKE` transitions to air.
- **Broad Media & Live Input Support:**
  - Local video/audio playback via Windows Media Foundation
  - Images and generated SMPTE color-bar test patterns (`test://`)
  - Live webcam and capture cards (`cam://`)
  - Network streams (`rtmp://`, `rtmps://`, `srt://`, `rtsp://`, `http(s)://`, `udp://`, `tcp://`, `mms://`) via FFmpeg
  - Live NDI sources (`ndi://`) and LAN NDI output via NewTek/Vizrt NDI Runtime
- **Blackmagic DeckLink SDI/HDMI Output:** Native playback to DeckLink hardware through the Desktop Video driver — automatic free-port selection, `Tools → Send via DeckLink` on/off, a `DeckLink Output Port` picker with in-use indicators, and SD/HD/1080i/1080p/4K UHD modes with embedded 48 kHz stereo audio.
- **Real-Time Character Generator (CG):** SkiaSharp overlay engine supporting layered graphics, news tickers, `.srt` subtitles, and QuickTime RGBA `.mov` overlays.
- **Broadcast Scheduling & Automation:** Time-triggered schedule entries, recurring day rules, ad-break markers, watch-folder auto-ingest, CSV/PDF play logs, and crash recovery checkpoints.
- **Embedded Web Remote:** Local ASP.NET Core remote control host protected by an `X-Api-Key` header.
- **Persistence & Security:** EF Core 8 SQLite storage (`InstaStreamDbContext`), XML rundown import/export, operator PIN lock, and Windows DPAPI encryption for stream keys.

## Repository Structure

```text
├── installer/               # Inno Setup 6 script (InstaStream.iss) & installer build script
└── src/
    ├── InstaStream.Core/    # Domain models, interfaces, schedule helpers, DPAPI protection
    ├── InstaStream.Data/    # EF Core 8 SQLite DbContext, migrations, XML rundown serializer
    ├── InstaStream.Engine/  # Playback engine, decoders, SkiaSharp CG, NDI/DeckLink/NAudio output, scheduler
    ├── InstaStream.Web/     # ASP.NET Core remote control host & endpoints
    └── InstaStream.UI/      # WPF broadcast studio application (.NET 8)
```

## Prerequisites

- **OS:** Windows 10 / 11 (x64)
- **SDK:** [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (`net8.0-windows10.0.17763.0`)
- **Optional Runtime Tools:**
  - `ffmpeg.exe` on `PATH` (or alongside the app executable) for network stream decoding and RGBA `.mov` CG overlays
  - *(Optional if NDI DLL is not bundled)* [NDI Tools / Runtime](https://ndi.video/tools/) for LAN NDI input/output (`NDI®` is a registered trademark of Vizrt NDI AB — https://ndi.video)
  - [Blackmagic Desktop Video](https://www.blackmagicdesign.com/support/family/desktop-video) driver for DeckLink SDI/HDMI output
  - [Inno Setup 6](https://jrsoftware.org/isinfo.php) (only required to compile the Windows installer)

## Build & Run

```powershell
# Restore and build the full solution
dotnet build InstaStream.slnx -c Release

# Launch the desktop playout console
dotnet run --project src/InstaStream.UI
```

### Build the Windows Setup Installer

```powershell
.\installer\build-installer.ps1
```

Outputs a self-contained x64 Windows installer to `installer/output/InstaStreamSetup-1.0.10-x64.exe` (bundling `.NET 8`, `ffmpeg.exe` when present, and Microsoft VC++ Redistributable verification).

## License

Copyright © 2026 **Rawaz** ([rawazaziz8@gmail.com](mailto:rawazaziz8@gmail.com)). All rights reserved.

- **Permitted Use:** Licensed strictly for **individual, personal, non-commercial use**.
- **Prohibited Without Commercial License:** Corporations, companies, broadcast stations, studios, and commercial/organizational deployments are **not** covered and require a separate written license from **Rawaz**.

See [LICENSE.txt](LICENSE.txt) for full terms and third-party notices (`.NET 8`, `SkiaSharp`, `NAudio`, `FFmpeg`, `NDI`).

## Author & Support

**Rawaz** — [rawazaziz8@gmail.com](mailto:rawazaziz8@gmail.com)

I'm from the **Kurdistan Region, Iraq**, which is why you can't support me or buy me a coffee through standard online donation platforms :) — if this project helps you, giving the repo a star or reaching out with feedback means a lot!
