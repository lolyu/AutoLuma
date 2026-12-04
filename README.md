# AutoLuma

A lightweight, native Windows 11 system-tray brightness controller with **dynamic display hot-plug detection**, **manual per-monitor sliders**, **Smart Hybrid Mode**, **per-monitor Adaptive Learning**, and a **4K High-DPI Fluent UI**.

## Download & Run (Windows 10 / 11 x64)

Download the latest ready-to-run build from **[GitHub Releases](https://github.com/lolyu/AutoLuma/releases/latest)**:

- **`AutoLuma-v1.1.0-win-x64-standalone.exe`** *(Recommended)* — Single self-contained executable with the .NET 8 runtime bundled. Just download and double-click — no installation or prerequisites needed.
- **`AutoLuma-v1.1.0-win-x64-portable.zip`** — Lightweight portable package for machines that already have the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) installed.
- **`SHA256SUMS.txt`** — Checksums to verify downloads.

> **Windows SmartScreen note:** Because releases are currently unsigned open-source builds, Windows may display *"Windows protected your PC"* on first launch. Click **More info → Run anyway** to start AutoLuma. You can also enable **Launch AutoLuma automatically when Windows starts** in **Settings → General**.

## Features

1. **Smart Hybrid Mode *(Recommended)***
   - Uses smooth **Daylight & Weather** predictions as the jitter-free backbone, paired with periodic & wake/unlock-triggered **indoor Camera calibration** (detecting indoor lamps at night or closed blinds during sunny afternoons).
   - Automatically pauses camera checks whenever another app is using your webcam or microphone (Teams, Zoom, Meet, Discord) so your camera LED never flashes during calls.

2. **Adaptive Learning Curves (Per-Monitor)**
   - Dragging a monitor's slider in **Smart**, **Daylight**, or **Camera** mode teaches AutoLuma your preferred brightness at that light level instead of fighting you or turning Auto off.
   - Fits a smooth, monotonic personal curve per monitor (accounting for different panel nit ranges across laptop screens and external monitors), visible and resettable in **Settings → Monitors & Curves**.

3. **Dynamic Display Detection & Multi-Monitor Control**
   - Automatically detects built-in laptop panels (**WMI `WmiMonitorBrightness`**) and external monitors (**DDC/CI via `dxva2.dll`** with low-level VCP `0x10` fallback).
   - Listens to Windows display hot-plug (`WM_DEVICECHANGE` / `GUID_DEVINTERFACE_MONITOR`), topology (`WM_DISPLAYCHANGE`), and wake-from-sleep (`WM_POWERBROADCAST`) events so plugging/unplugging monitors updates the tray flyout automatically.
   - Smooth, hardware-paced brightness transitions and coalesced DDC/CI writes so external monitors stay responsive.
   - Per-monitor brightness offsets (`-50%` to `+50%`) and **Exclude from Auto** toggles.

4. **Manual Mode & 4K High-DPI Fluent UI**
   - True `PerMonitorV2` DPI awareness, native Windows 11 DWM rounded corners & dark/light chrome, pure vector icons, and cursor-monitor-aware flyout positioning across mixed-DPI 4K/ultrawide displays.
   - Per-monitor sliders with mouse-wheel adjustment and a linked **All Displays** slider when multiple monitors are connected.

5. **Daylight & Weather Mode**
   - Combines an offline **NOAA solar elevation calculator** with live weather data from **Open-Meteo** (cloud cover, shortwave solar irradiance, WMO weather conditions — no API key required).
   - Boosts brightness naturally on bright sunny afternoons and moderates brightness on overcast, rainy, or stormy days; falls back to solar position if offline.
   - Supports automatic location detection (Windows Location + reverse geocoding, with IP geolocation fallback) as well as manual city search or coordinates in Settings.

6. **Camera Ambient Mode**
   - Discovers RGB color cameras via WinRT `MediaCapture` while automatically skipping Windows Hello IR cameras.
   - Uses **background-weighted regional metering** (prioritizing room walls/ceiling over your monitor-lit face), **screen-glow compensation**, and **Weber–Fechner logarithmic Exposure EV photometer math**.
   - Privacy-first: skips active calls/mic sessions, immediately releases the webcam after sampling, and never saves frames to disk.

## Build & Run

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) on Windows 10 (19041+) or Windows 11.

```powershell
# Run unit tests
dotnet test AutoLuma.sln

# Build and launch the tray application
dotnet run --project src\AutoLuma\AutoLuma.csproj

# Run a one-shot hardware & auto-mode diagnostic report (displays, cameras, daylight)
dotnet run --project src\AutoLuma\AutoLuma.csproj -- --diagnose
```

## Notes & Troubleshooting

- **External monitor shows "Unsupported"**: Ensure **DDC/CI** is enabled in your monitor's on-screen menu (OSD), and avoid passive adapters that strip I²C/DDC signals.
- **Camera Mode reports access denied**: Enable **Settings → Privacy & security → Camera → Let desktop apps access your camera** in Windows Settings.
- **Settings file**: Stored at `%APPDATA%\AutoLuma\settings.json`.
