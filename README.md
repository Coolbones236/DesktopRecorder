<div align="center">

<img src="./assets/banner.svg" alt="Obinyx Labs — LiteCapture Desktop Video & Audio Recorder" width="100%" />

<br />

[![Studio](https://img.shields.io/badge/OBINYX%20LABS-STUDIO-744FC6?style=flat-square&labelColor=141115)](https://obinyxlabs.com)
[![CI](https://img.shields.io/github/actions/workflow/status/Coolbones236/DesktopRecorder/ci.yml?branch=main&style=flat-square&label=CI&labelColor=141115&color=4ADE80)](https://github.com/Coolbones236/DesktopRecorder/actions/workflows/ci.yml)
![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%7C%2011%20(x64)-25283D?style=flat-square&labelColor=141115&logo=windows)
![Framework](https://img.shields.io/badge/.NET-9.0%20WPF-744FC6?style=flat-square&labelColor=141115&logo=dotnet)
![Hardware](https://img.shields.io/badge/Ryzen%20AI%209-Radeon%20iGPU%20Safe-8A68D8?style=flat-square&labelColor=141115&logo=amd)
![Formats](https://img.shields.io/badge/Export-.mkv%20%7C%20.mp3-4ADE80?style=flat-square&labelColor=141115)
[![License: GPL v3](https://img.shields.io/badge/License-GPLv3-7D98A1?style=flat-square&labelColor=141115)](./LICENSE)

**A lightweight, background-ready Windows desktop video and audio recorder by [Obinyx Labs](https://obinyxlabs.com), engineered for AMD Ryzen AI 9 + integrated Radeon laptops where OBS Studio encounters black screens or AMF hardware encoder crashes.**

[Why LiteCapture?](#-01--why-litecapture-ryzen-ai-9--igpu-architecture) •
[Features](#-02--core-capabilities) •
[Pipeline](#-03--media-pipeline-architecture) •
[Controls](#%EF%B8%8F-04--controls--shortcuts) •
[Build & Test](#-05--quick-start--building) •
[License](#-06--license--redistribution) •
[Obinyx Labs](#-about-obinyx-labs)

</div>

---

## ⚡ `01 //` Why LiteCapture? (Ryzen AI 9 & iGPU Architecture)

On modern hybrid laptops such as **AMD Ryzen AI 9 (Radeon 880M / 890M integrated graphics)**, heavyweight capture suites frequently collide with Windows hybrid GPU routing, D3D11 shared-texture blocks, and AMF hardware encoder resets. **Obinyx LiteCapture** eliminates those failure modes by design while styling the workspace in the **Obinyx Obsidian & Amethyst** dark theme:

| Common OBS / iGPU Pain Point | How Obinyx LiteCapture Solves It |
| :--- | :--- |
| **Black screen on Display / Window capture** | Uses a zero-allocation Win32 GDI `DIBSection` surface pipeline + isolated DWM `PrintWindow(PW_RENDERFULLCONTENT)` window rendering—zero DXGI/WGC shared GPU texture conflicts. |
| **AMF hardware encoder crashes / device resets** | Defaults to multi-core **CPU `libx264` (`veryfast`/`ultrafast`, `zerolatency`)**, utilizing Zen 5 cores at minimal CPU overhead, with automatic fallback if an optional hardware encoder (`MediaFoundation` / `AMF`) fails to open. |
| **Cropped recordings on 125%–200% laptop scaling** | Built with **`PerMonitorV2` DPI awareness**, physical pixel cursor geometry, and on-the-fly **`Native` / `1080p Max` / `720p Max`** `swscale` downscaling for 2.8K/3K OLED displays. |
| **Shifted / inaccurate HD colors** | Converts full-range RGB (`0–255`) to limited-range YUV (`16–235`) using **ITU-R BT.709** coefficients and tags `BT.709` color metadata directly on the codec, stream, and Matroska container. |
| **Heavy background footprint & extra drivers** | Runs quietly in the Windows System Tray at **`0%` idle CPU** and captures desktop audio natively via **WASAPI Loopback** inside one self-contained `.exe`. |

---

## ✨ `02 //` Core Capabilities

### 🎬 Flexible MKV & MP3 Output Modes
Select your output mode and bitrate (`High`, `Balanced`, or `Lightweight`) directly from the primary format card in every recording mode:

| Output Mode | Container & Codecs | Ideal Use Case |
| :--- | :--- | :--- |
| **Video + Audio (`.mkv`)** | H.264 (`libx264` / `MF` / `AMF`) or H.265 (`libx265`) + 48 kHz Stereo AAC (`256 / 192 / 128 kbps`) | Crash-resilient screen, lecture, gameplay, or tutorial capture |
| **Audio Only (`.mp3`)** | 48 kHz Stereo LAME MP3 (`320 / 192 / 128 kbps` with Xing duration header) | Meetings, voice notes, podcasts, or desktop audio capture with zero video overhead |
| **Both (`.mkv` + `.mp3`)** | Simultaneous `.mkv` video + standalone `.mp3` audio file encoded in a single pass | Recording video while immediately exporting a separate audio track for transcription or editing |

> [!TIP]
> **3-Track MKV Editing Mode:** Enable *"Save separate Desktop & Mic audio tracks inside .mkv"* to mux **Track 1 (Mixed Default)**, **Track 2 (Desktop Audio Only)**, and **Track 3 (Microphone Only)** into the same `.mkv` file for effortless rebalancing in DaVinci Resolve, Premiere, or Audacity.

### 🖥️ Screen, Window & Custom Area Capture
- **Display & Multi-Monitor:** Record any single monitor or the combined multi-monitor virtual desktop.
- **Isolated Window Capture:** Uses DWM `PrintWindow(PW_RENDERFULLCONTENT)` (cropping Windows 10/11's invisible shadow borders) so overlapping windows and popups stay out of your video, with automatic fallback + user warning if a target window declines isolated rendering.
- **Interactive Amethyst Region Picker:** Drag-to-select any custom area across mixed-DPI displays (`Esc` or Right-Click to cancel), automatically normalized to even `YUV420P` dimensions.
- **Invisible Recorder UI (`WDA_EXCLUDEFROMCAPTURE`):** Keeps the LiteCapture window hidden from your recorded video even when opened mid-recording—plus an optional click-through outline around active Custom Area captures.
- **Cursor & Amethyst/Amber Click Ripples:** Optional cursor hotspot compositing and smooth anti-aliased click highlights (Amethyst `#8A68D8` left-click, Amber `#F59E0B` right-click).

### 🎧 Drift-Free Desktop & Microphone Audio Mixer
- **Native WASAPI Loopback + Mic Mixing:** Capture speakers/headphones, microphone, or both with live `0%–200%` gain sliders (400 ms debounced disk persistence) and soft-knee saturation protection.
- **Pre-Recording Audio Check:** Toggle **Test Audio Levels** to inspect live Desktop and Microphone VU meters before recording (automatically stopped when hidden to the system tray).
- **Hardware Clock-Drift Compensation:** `DriftCompensatedStereoQueue` servos buffer fullness around a ~50 ms cushion (`±0.5%` fractional linear interpolation) so independent soundcard crystals never drift, overflow, or crackle over multi-hour sessions.
- **Full ITU-R Surround Downmixing & Consistent Default Mic:** Supports `WAVEFORMATEXTENSIBLE` speaker masks and `3.0`, `4.0` Quad, `5.0`, `5.1`, `6.1`, and `7.1` (including side channels), while consistently resolving Windows' `Multimedia` default microphone.
- **Hot-Plug Headset Recovery:** Seamlessly switches to newly connected or disconnected USB headsets or Bluetooth earbuds mid-recording via `MMDeviceNotificationClient` without lock-order deadlocks.

### 🛡️ Reliability & Data-Safety Engineering
- **Wall-Clock Video PTS Sync:** Every captured frame carries its true session-clock PTS index through the 3-slot native ring buffer—even heavy system stalls or dropped frames never shorten video or break A/V sync.
- **Honest Failure & Salvage Reporting:** Capture, encoder, audio-write, and file-finalization errors are never swallowed. Any fatal failure stops recording immediately, salvages partial packets, displays a dedicated red failure banner (never a false *"Recording Saved"* message), and triggers a system-tray error alert.
- **Safe Save, Exit Deduplication & OS Shutdown Hook:** Concurrent Stop / Tray Exit calls share and await the same in-flight finalization task, and `Application.SessionEnding` finalizes `.mkv`/`.mp3` trailers cleanly during Windows logoff or shutdown.
- **Low-Disk-Space Safe Stop:** Warns below `1 GB` free space and automatically stops and finalizes your recording safely before the target drive falls below `200 MB`.

---

## 🧩 `03 //` Media Pipeline Architecture

```mermaid
flowchart LR
    subgraph Capture["Parallel Capture Producers"]
        SCR["GDI DIBSection / PrintWindow\n(Wall-Clock PTS + Click Ripples)"]
        SYS["WASAPI Loopback\n(Desktop Audio)"]
        MIC["WASAPI Capture\n(Microphone)"]
    end

    subgraph Buffers["Decoupling & Clock Sync"]
        RING["3-Slot Native BGRA Ring Buffer\n(Drops Oldest, Keeps True PTS)"]
        DRIFT["48 kHz Stereo Normalizer\n(4.0/7.1 Downmix + ±0.5% Drift Servo)"]
    end

    subgraph Encoding["In-Process FFmpeg 7 Muxers"]
        SW["swscale (BT.709 + Optional 1080p/720p)"]
        MKV["MkvMediaWriter (.mkv)\nH.264/HEVC + 1 or 3 AAC Tracks"]
        MP3["Mp3AudioWriter (.mp3)\nLAME 320 / 192 / 128 kbps"]
    end

    SCR --> RING --> SW --> MKV
    SYS --> DRIFT
    MIC --> DRIFT
    DRIFT --> MKV
    DRIFT --> MP3
```

---

## ⌨️ `04 //` Controls & Shortcuts

| Action | Default Shortcut | Notes |
| :--- | :---: | :--- |
| **Start / Stop Recording** | `F9` | Click shortcut button in UI to bind any `F1`–`F24` key or `Ctrl`/`Alt`/`Shift` combo (`Esc` to cancel) |
| **Pause / Resume Recording** | `F10` | Works globally from any application or game while minimized to tray |
| **Minimize to System Tray** | Window Close (`✕`) or **Minimize to Tray** | Configurable via *"Minimize to Tray on close"* and *"Auto-hide on record"* |
| **Cancel Region Selection** | `Esc` or `Right-Click` | Restores main window without modifying saved coordinates |
| **Cancel 3s Countdown** | `F9` or **Cancel Countdown** | Aborts start cleanly when *"3s countdown"* is enabled |

---

## 🚀 `05 //` Quick Start & Building

### Portable Standalone Executable
Copy `publish\DesktopRecorder.exe` to any Windows 10/11 (64-bit) PC or laptop and launch it directly.
- **Zero external setup:** `.NET 9`, `NAudio`, and required FFmpeg libraries (`avcodec`, `avformat`, `avutil`, `swscale`, `swresample`—with unused `avfilter`/`avdevice`/`postproc` stripped to save ~31 MB uncompressed) are bundled inside the single `.exe`.
- **Default save location:** `Videos\DesktopRecorder` (settings persist in `%LOCALAPPDATA%\DesktopRecorder\settings.json`).

### Build & Test From Source
Requires the [.NET 9+ SDK](https://dotnet.microsoft.com/download) on Windows x64:

```powershell
# Launch in development
dotnet run --project src/DesktopRecorder

# Run headless CI test suite (no display session or physical audio hardware required)
dotnet test --filter "Category!=HardwareRequired"

# Run full test suite (includes live desktop/window capture & concurrent stop-deduplication tests)
dotnet test

# Package standalone single-file executable into .\publish\DesktopRecorder.exe
powershell -ExecutionPolicy Bypass -File .\build-standalone.ps1

# Optional flags: run tests first, close an idle tray instance, publish to a custom folder, or auto-launch
powershell -ExecutionPolicy Bypass -File .\build-standalone.ps1 -RunTests -CloseRunning -Launch
powershell -ExecutionPolicy Bypass -File .\build-standalone.ps1 -OutputDir .\publish\v1.2
```

> [!NOTE]
> `build-standalone.ps1` checks whether **Obinyx LiteCapture** (`DesktopRecorder.exe`) is currently running in the system tray so an active recording is never silently killed. In an interactive terminal it will ask for confirmation (`[y/N]`) before closing a running instance; in non-interactive shells it aborts safely unless `-CloseRunning` or an alternate `-OutputDir` is passed.

<details>
<summary><strong>📂 Repository Structure</strong> (click to expand)</summary>

```text
DesktopRecorder/
├── .github/workflows/ci.yml              # Windows GitHub Actions build & headless test pipeline
├── assets/banner.svg                     # Obinyx Obsidian & Amethyst hero banner + UI preview
├── src/DesktopRecorder/
│   ├── Audio/
│   │   ├── AudioCaptureMixer.cs          # WASAPI loopback + mic mixer, 4.0/7.1 downmix & hot-plug recovery
│   │   ├── AudioDeviceEnumerator.cs      # Consistent Multimedia-first endpoint discovery
│   │   └── DriftCompensatedStereoQueue.cs# Adaptive ±0.5% hardware clock-drift compensator
│   ├── Capture/
│   │   ├── CaptureTargetEnumerator.cs    # Per-Monitor DPI display & DWM visible window enumeration
│   │   ├── GdiScreenCapturer.cs          # Reusable DIBSection BitBlt, isolated PrintWindow & click ripples
│   │   └── VideoFrameRingBuffer.cs       # 3-slot native BGRA buffer preserving wall-clock PTS indices
│   ├── Encoding/
│   │   ├── AudioEncodingUtils.cs         # Planar/interleaved sample packing & stereo float FIFO
│   │   ├── MkvMediaWriter.cs             # BT.709 swscale, H.264/HEVC + 1/3-track AAC Matroska muxer
│   │   ├── Mp3AudioWriter.cs             # Streaming LAME MP3 writer with explicit finalize checks
│   │   └── RecordingSessionController.cs # Parallel threads, disk guard, stop deduplication & salvage
│   ├── Models/RecordingSettings.cs       # JSON-persisted settings & high-DPI even-dimension scaling
│   ├── Native/Win32Interop.cs            # GDI, DWM, PrintWindow, DisplayAffinity & HotKey P/Invoke
│   ├── Services/                         # System Tray icon, Global Hotkeys & SettingsSaveDebouncer
│   ├── ViewModels/MainViewModel.cs       # Session orchestration, audio test & state presentation
│   ├── Views/                            # RegionPickerWindow & click-through ActiveRegionBorderWindow
│   └── MainWindow.xaml(.cs)              # Obinyx Obsidian & Amethyst WPF UI + SessionEnding hook
├── tests/DesktopRecorder.Tests/
│   ├── CodecCapabilitiesTests.cs         # Verifies bundled FFmpeg encoders & muxers
│   ├── HeadlessMediaAndReliabilityTests.cs # CI tests: dropped-frame sync, BT.709, drift, 4.0/7.1, errors
│   └── InteractiveHardwareTests.cs       # Live screen/window capture & concurrent stop stress tests
├── build-standalone.ps1                  # Safe single-file self-contained win-x64 publisher
└── LICENSE                               # GNU General Public License v3.0
```

</details>

---

## 📜 `06 //` License & Redistribution

This project is licensed under the **GNU General Public License v3.0 (`GPL-3.0-or-later`)** — see [LICENSE](./LICENSE).

> [!IMPORTANT]
> **Third-Party Codec Terms:** The self-contained `DesktopRecorder.exe` bundles FFmpeg native libraries (`Sdcb.FFmpeg.runtime.windows-x64`) compiled with GPLv2+/GPLv3 encoders including **`libx264`** and **`libx265`**, alongside **`libmp3lame`** (LGPL) and **`NAudio`** (MIT). If you distribute prebuilt `DesktopRecorder.exe` binaries, include the [LICENSE](./LICENSE) notice and make the corresponding source code available in accordance with GPLv3 terms.

---

## 🐼 About Obinyx Labs

Developed and maintained by **[Obinyx Labs](https://obinyxlabs.com)** — an independent studio building purposeful software, intelligent automation tools, and interactive worlds.

*Make it purposeful. Make it exceptional.*
