# LiteCapture — Desktop Video & Audio Recorder

A lightweight, native Windows desktop video and audio recorder built with **C# / .NET 9 (WPF)**, designed specifically for **AMD Ryzen AI 9 laptops with Radeon integrated graphics** (and any Windows 10/11 PC) where OBS Studio encounters black screens or AMF hardware encoder crashes.

## Why It Works Reliably on Ryzen AI 9 Laptops

- **No DXGI / AMF Shared-Texture Crashes:** Uses a zero-allocation Win32 GDI `DIBSection` DWM surface pipeline paired with multi-core **CPU `libx264` (`veryfast` / `ultrafast`, `zerolatency`)** by default—avoiding hybrid GPU routing black screens and AMD AMF driver resets while keeping CPU usage very low on Zen 5 cores.
- **Automatic Hardware Fallback:** Optional hardware encoders (`Windows MediaFoundation H.264`, `AMD AMF H.264`, and `CPU H.265`) automatically fall back to CPU `libx264` if the graphics driver declines initialization.
- **Per-Monitor V2 High-DPI Aware:** Captures crisp, exact pixel bounds on 125% / 150% / 200% scaled laptop displays and mixed-DPI multi-monitor setups.
- **100% Self-Contained Standalone `.exe`:** Bundles FFmpeg (`libavcodec`/`libavformat`) and `NAudio` WASAPI directly inside the executable—no external `ffmpeg.exe`, Virtual Audio Cable, or .NET runtime installation needed on your laptop.

## Features

- **Three Recording Output Modes:**
  - **Video + Audio (`.mkv`)** — Crash-resilient Matroska container with H.264/HEVC video + 48 kHz Stereo AAC audio
  - **Audio Only (`.mp3`)** — 48 kHz Stereo LAME MP3 (`320 / 192 / 128 kbps`) with zero screen-capture overhead
  - **Both Simultaneously (`.mkv` + `.mp3`)** — Saves the `.mkv` video and a separate `.mp3` audio track in a single pass
- **Flexible Screen Capture:**
  - Single display (multi-monitor selector)
  - All screens combined (virtual desktop)
  - Specific application window (handles live movement and resizing)
  - Interactive drag-to-select custom screen region (`Esc` or Right-Click to cancel)
- **Desktop Audio & Microphone Mixer:**
  - Native Windows **WASAPI Loopback** captures system speakers/headphones with zero third-party audio drivers
  - Simultaneous microphone mixing with independent `0%–200%` live gain sliders, live VU level meters, 7.1-to-stereo downmixing, and silence-safe A/V sync
- **Background System Tray & Global Hotkeys:**
  - Minimizes quietly to the Windows System Tray (`0%` CPU when idle)
  - Global hotkeys work from any application:
    - **Start / Stop Recording:** `F9` *(configurable: `F9`, `F8`, `Ctrl+Alt+R`, `Ctrl+Shift+R`)*
    - **Pause / Resume Recording:** `F10` *(configurable: `F10`, `F7`, `Ctrl+Alt+P`, `Ctrl+Shift+P`)*

## Running & Building the Standalone `.exe`

### Run Portable Executable
Copy `publish\DesktopRecorder.exe` to your Ryzen AI 9 laptop and launch it directly. Recordings save by default to `Videos\DesktopRecorder`.

### Build From Source
Requires the [.NET 9+ SDK](https://dotnet.microsoft.com/download) on Windows x64:

```powershell
# Run tests
dotnet test

# Run in development
dotnet run --project src/DesktopRecorder

# Build standalone single-file executable into .\publish\DesktopRecorder.exe
.\build-standalone.ps1
```
