<p align="center">
  <img src="assets/logo.png" width="88" alt="MicroBeat Logo" />
</p>

<h1 align="center">MicroBeat</h1>

<p align="center">
  <a href="https://dotnet.microsoft.com/"><img src="https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet" alt=".NET 8" /></a>
  <a href="https://www.microsoft.com/windows"><img src="https://img.shields.io/badge/Windows-10%20%2F%2011-0078D6?logo=windows" alt="Windows 10 / 11" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-green.svg" alt="License: MIT" /></a>
</p>

Lightweight native taskbar media player widget for Windows 10/11 styled with **Fluent Design**.  
Works with any player that supports Windows SMTC (Spotify, Yandex Music, Chrome, Edge, Firefox, Telegram, VLC, AIMP, Apple Music, and more).

---

## Features

- **Compact taskbar widget** — track cover art with an animated mini equalizer badge, title & artist (with hover marquee scrolling), playback controls, and an interactive draggable progress bar.
- **Fluent flyout window** — translucent **Acrylic / Mica** or **Solid** backdrop, large album artwork with a soft shadow and dynamic cover-colored ambient glow, hover time preview on the progress bar, plus **Shuffle** and **Repeat** controls.
- **Fluent Appearance & Settings window** — dedicated Windows 11 styled settings window with instant live preview for layout, monitor, width, vertical margin, theme, backdrop, volume step, language, toggles, and Windows autostart.
- **Custom Fluent tray & right-click menu** — dark/light theme support, Windows 11 rounded corners, Segoe Fluent Icons, live track status in the header, quick playback actions, and source switching.
- **Live FFT audio spectrum visualizer with peak-hold** — powered by `WasapiLoopbackCapture` fully off the UI thread, runs only while the flyout is open and audio is playing (can be toggled off in Settings).
- **Multi-session support** — instant switching between multiple active audio sources (e.g., Spotify, Chrome, Telegram) right from the flyout header or context menu.
- **Smart per-app volume & audio device hot-swap (Core Audio / WASAPI)** — controls the volume of the active media app with system `Mute` support (falling back to system master volume), and automatically rebinds both volume and visualizer when switching headphones or speakers.
- **Taskbar scroll-wheel volume** — adjust volume directly over the widget with a built-in inline OSD indicator and configurable step (`2% / 5% / 10%`).
- **Multi-monitor, auto-hide & localization** — choose the primary or any secondary monitor (`Shell_TrayWnd` / `Shell_SecondaryTrayWnd`), auto-hide along with auto-hiding taskbars and fullscreen apps/games, smart Windows 11 centered taskbar & Widgets alignment, free **`Ctrl + Left Click` drag** positioning, width (`280 / 360 / 440 px`) and vertical margin (`0 / 3 / 5 / 8 px`) presets, System / Dark / Light themes, and System / English / Russian UI language.

---

## Quick Start

A ready-to-run build [`MicroBeat.exe`](MicroBeat.exe) is included in the repository root:

1. Ensure [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) is installed.
2. Download and run `MicroBeat.exe`.
3. Right-click the taskbar widget or tray icon and open **Appearance & Settings…** to customize placement, theme, backdrop, and language.

---

## Controls & Keyboard Shortcuts

### Taskbar Widget
| Action | Result |
|---|---|
| **Left-click cover / text** | Open or close the flyout window |
| **Middle-click** | Play / Pause |
| **Mouse wheel** | Adjust active player volume (+ inline OSD) |
| **Left-click / drag progress bar** | Seek within track |
| **Ctrl + drag** | Reposition the widget along the taskbar |
| **Right-click widget or tray icon** | Fluent context menu (quick controls, sources, Appearance & Settings, exit) |

### Flyout Window
| Shortcut | Action |
|---|---|
| `Space` / `K` | Play / Pause |
| `←` / `→` | Seek −5 / +5 seconds |
| `Ctrl + ←` / `Ctrl + →` or `J` / `L` | Previous / next track |
| `↑` / `↓` or mouse wheel | Adjust volume (configurable step: `2% / 5% / 10%`) |
| `M` | Mute / unmute |
| `S` | Toggle Shuffle |
| `R` | Cycle Repeat (Off → List → Track) |
| `Esc` | Close flyout |
| **Click cover art or `↗` button** | Focus the playing application window |

---

## Requirements

- **Windows 10 (19041+)** or **Windows 11** (x64)
- For the lightweight build (`MicroBeat.exe`) — [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)  
  *(or build the standalone version with `-SelfContained`, which requires no .NET installation)*

---

## Building from Source

Requires [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) (or newer).

### Quick Build via Script (Recommended)
```powershell
# Lightweight single-file exe (requires .NET 8 Desktop Runtime)
.\build.ps1

# Fully standalone exe (runs without .NET installed)
.\build.ps1 -SelfContained
```
The built executable will appear directly in the project root: `MicroBeat.exe` (or `MicroBeat-standalone.exe` when using `-SelfContained`).

### Directly via dotnet CLI
```powershell
dotnet publish -c Release
```
Output: `MicroBeat.exe` in the project root folder.

---

## Settings

All settings are saved automatically (atomically) to:
```text
%AppData%\MicroBeat\settings.json
```

---

## Project Structure

```text
├── Program.cs              # Entry point, single-instance mutex, crash logging
├── PlayerBar.cs            # Taskbar widget, inline volume OSD, tray & context menu
├── FlyoutForm.cs           # Flyout window (cover art, FFT spectrum, sessions, controls)
├── SettingsForm.cs         # Fluent appearance & settings window with live preview
├── FluentMenu.cs           # Custom Windows 11 Fluent context menu renderer
├── MediaController.cs      # Windows SMTC, async covers & session cache, window focus
├── VolumeController.cs     # Thread-safe WASAPI per-app volume & audio device monitor
├── AudioVisualizer.cs      # Background real-time WASAPI loopback FFT analyzer
├── ThemeAndGraphics.cs     # Themes, accent extraction, shadows, alpha-safe text, tray icon
├── NativeMethods.cs        # WinAPI, DWM corners/dark mode, Acrylic/Mica, multi-monitor taskbar
├── Settings.cs             # Atomic JSON settings persistence
├── Strings.cs              # System-language & selectable UI localization (EN / RU)
├── TaskbarPlayer.csproj    # .NET 8 project configuration (builds MicroBeat.exe)
├── build.ps1               # Release executable build script
└── MicroBeat.exe           # Prebuilt single-file release executable (x64)
```

---

## License

This project is licensed under the [MIT](LICENSE) License.
