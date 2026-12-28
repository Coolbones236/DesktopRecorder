# LiteCapture — Desktop Video & Audio Recorder

A lightweight, native Windows desktop video and audio recorder built with **C# / .NET 9 (WPF)**, designed specifically for **AMD Ryzen AI 9 laptops with Radeon integrated graphics** (and any Windows 10/11 PC) where OBS Studio encounters black screens or AMF hardware encoder crashes.

## Why It Works Reliably on Ryzen AI 9 Laptops

- **No DXGI / AMF Shared-Texture Crashes:** Uses a zero-allocation Win32 GDI `DIBSection` DWM surface pipeline paired with multi-core **CPU `libx264` (`veryfast` / `ultrafast`, `zerolatency`)** by default—avoiding hybrid GPU routing black screens and AMD AMF driver resets while keeping CPU usage very low on Zen 5 cores.
- **Parallel 3-Frame Capture/Encode Ring Buffer:** Decouples `BitBlt` screen capture timing from video encoding and disk I/O so high-DPI 2.8K/3K 60 FPS laptop displays record smoothly without micro-stutter.
- **On-the-Fly Resolution Downscaling:** Record at **Native (100%)**, **1080p Max**, or **720p Max** via `swscale` to keep CPU usage and file sizes small on high-resolution OLED displays.
- **Automatic Hardware Fallback:** Optional encoders (`Windows MediaFoundation H.264`, `AMD AMF H.264`, and `CPU H.265`) automatically fall back to CPU `libx264` if the graphics driver declines initialization.
- **Per-Monitor V2 High-DPI Aware:** Captures crisp, exact pixel bounds on 125% / 150% / 200% scaled laptop displays and mixed-DPI multi-monitor setups.
- **100% Self-Contained Slim Standalone `.exe`:** Bundles only the required FFmpeg (`avcodec`, `avformat`, `avutil`, `swscale`, `swresample`) and `NAudio` WASAPI libraries directly inside a single portable executable—no external `ffmpeg.exe`, Virtual Audio Cable, or .NET runtime installation needed.

## Features

- **Three Recording Output Modes:**
  - **Video + Audio (`.mkv`)** — Crash-resilient Matroska container with H.264/HEVC video + 48 kHz Stereo AAC audio
  - **Audio Only (`.mp3`)** — 48 kHz Stereo LAME MP3 (`320 / 192 / 128 kbps`) with zero screen-capture overhead
  - **Both Simultaneously (`.mkv` + `.mp3`)** — Saves the `.mkv` video and a separate `.mp3` audio track in a single pass
- **Multi-Track MKV Audio Option:**
  - Optional 3-track recording mode writes **Track 1 (Mixed)**, **Track 2 (Desktop Only)**, and **Track 3 (Microphone Only)** into the `.mkv` container for post-production editing.
- **Flexible Screen Capture & Overlays:**
  - Single display, combined multi-monitor virtual desktop, specific application window (with live resize letterboxing), or interactive drag-to-select custom screen region
  - **Hide LiteCapture From Video:** Uses Windows `WDA_EXCLUDEFROMCAPTURE` display affinity so the recorder UI stays invisible in your video even when open on screen
  - **Click-Through Region Guide:** Optional non-intrusive outline around active Custom Area captures (also invisible in the recorded video)
  - **Mouse Click Highlights:** Optional smooth anti-aliased colored click rings (sky-blue left-click, amber right-click) for tutorials and demos
- **Resilient Desktop Audio & Microphone Mixer:**
  - Native Windows **WASAPI Loopback** + Microphone mixing with `0%–200%` live gain sliders, soft-knee clipping protection, 7.1 surround downmixing, and silence-safe A/V sync
  - **Pre-Recording Audio Check:** Test live Desktop and Microphone VU levels before hitting Record (auto-paused when tucked in the system tray)
  - **Hot-Plug Audio Recovery:** Automatically switches to newly connected/disconnected headphones, Bluetooth earbuds, or microphones mid-recording via `IMMNotificationClient`
- **Background System Tray, Safety & Custom Hotkeys:**
  - Minimizes quietly to the Windows System Tray (`0%` CPU when idle)
  - **Press-Any-Key Shortcut Recorder:** Bind any function key or `Ctrl`/`Alt`/`Shift` combination globally (defaults: `F9` Start/Stop, `F10` Pause/Resume)
  - **Optional 3-Second Countdown** before recording begins
  - **Low-Disk-Space Safe Stop:** Warns below `1 GB` and automatically finalizes and saves your recording safely before the drive hits `200 MB`

## Running & Building the Standalone `.exe`

### Run Portable Executable
Copy `publish\DesktopRecorder.exe` to your Ryzen AI 9 laptop and launch it directly. Recordings save by default to `Videos\DesktopRecorder`.

### Build From Source
Requires the [.NET 9+ SDK](https://dotnet.microsoft.com/download) on Windows x64:

```powershell
# Run all tests (including live display/audio hardware tests on interactive Windows)
dotnet test

# Run headless CI test suite only (no display or audio devices required)
dotnet test --filter "Category!=HardwareRequired"

# Run in development
dotnet run --project src/DesktopRecorder

# Build standalone single-file executable into .\publish\DesktopRecorder.exe
.\build-standalone.ps1
```

## License & Redistribution Notice

This project is licensed under the **GNU General Public License v3.0 (`GPL-3.0-or-later`)** — see [LICENSE](./LICENSE).

- **Third-Party Codec Terms:** The self-contained `DesktopRecorder.exe` bundles FFmpeg native libraries (`Sdcb.FFmpeg.runtime.windows-x64`) compiled with GPL encoders including **`libx264`** and **`libx265`**, alongside **`libmp3lame`** (LGPL) and **`NAudio`** (MIT).
- If you distribute `DesktopRecorder.exe` binaries to third parties, you must include the `LICENSE` notice and provide access to the corresponding source code under GPLv3 terms.
