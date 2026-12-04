# AutoLuma

A lightweight, native Windows 11 system-tray brightness controller with **dynamic display hot-plug detection**, **manual per-monitor sliders**, and **two automatic brightness modes** (**Daylight & Weather** and **Camera Ambient**).

## Features

1. **Dynamic Display Detection & Multi-Monitor Control**
   - Automatically detects built-in laptop panels (**WMI `WmiMonitorBrightness`**) and external monitors (**DDC/CI via `dxva2.dll`** with low-level VCP `0x10` fallback).
   - Listens to Windows display hot-plug (`WM_DEVICECHANGE` / `GUID_DEVINTERFACE_MONITOR`), topology (`WM_DISPLAYCHANGE`), and wake-from-sleep (`WM_POWERBROADCAST`) events so plugging/unplugging monitors updates the tray flyout automatically.
   - Smooth, hardware-paced brightness transitions and coalesced DDC/CI writes so external monitors stay responsive.
   - Per-monitor brightness offsets (`-50%` to `+50%`) and **Exclude from Auto** toggles.

2. **Manual Mode**
   - Click the AutoLuma tray icon for a Windows 11 Quick-Settings-style flyout with per-monitor sliders, mouse-wheel adjustment, and a linked **All Displays** slider when multiple monitors are connected.

3. **Daylight & Weather Mode**
   - Combines an offline **NOAA solar elevation calculator** with live weather data from **Open-Meteo** (cloud cover, shortwave solar irradiance, WMO weather conditions — no API key required).
   - Boosts brightness naturally on bright sunny afternoons and moderates brightness on overcast, rainy, or stormy days; falls back to solar position if offline.
   - Supports automatic location detection (Windows Location / IP geolocation) as well as manual city search or coordinates in Settings.

4. **Camera Ambient Mode**
   - Discovers RGB color cameras via WinRT `MediaCapture` while automatically skipping Windows Hello IR cameras.
   - Periodically samples room brightness (default **every 5 minutes**, configurable 1–30 min, plus an instant **Sample Now** button), compensates for webcam UVC auto-exposure (`EV`), and immediately releases the camera so video call apps (Teams/Zoom/Meet) are never blocked.
   - Privacy-first: frames are analyzed strictly in memory and never saved to disk.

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
