<p align="center">
  <img src="assets/logo.png" width="88" alt="MicroBeat Logo" />
</p>

<h1 align="center">MicroBeat</h1>

<p align="center">
  <a href="https://github.com/Zfex/MicroBeat/releases/latest"><img src="https://img.shields.io/badge/Version-2.0.0-0078D6" alt="Version 2.0.0" /></a>
  <a href="https://dotnet.microsoft.com/"><img src="https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet" alt=".NET 8" /></a>
  <a href="https://www.microsoft.com/windows"><img src="https://img.shields.io/badge/Windows-10%20%2F%2011-0078D6?logo=windows" alt="Windows 10 / 11" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-green.svg" alt="License: MIT" /></a>
</p>

Lightweight, ultra-responsive native taskbar media player for Windows 10/11 styled with **Windows 11 Fluent Glassmorphism**.  
Works with any player that supports Windows SMTC (Spotify, Yandex Music, Chrome, Edge, Firefox, Telegram, VLC, AIMP, Apple Music, and more).

---

## Features

- **Compact taskbar widget** — rounded album art with 200 ms crossfade and animated mini equalizer badge, smooth 60 FPS hover animations, adaptive narrow mode (`280 px` hides Prev/Next at rest), hover edge-fade marquee, optional **Taskbar Karaoke Lyrics**, draggable seekbar, and inline scroll-wheel volume OSD.
- **Fluent Glass / Acrylic / Mica / Solid flyout** — 4 native backdrop styles including ultra-clear **Crystal Glass** with diagonal reflection sheen and double-beveled rim, crisp native Win32 `DrawThemeTextEx` typography on translucent surfaces, optional **Blurred Cover Backdrop**, dual-color radial ambient glow, **Full** and **Compact horizontal** (`C`) layouts, and **Pin on top + drag** (`P`) for second monitors.
- **In-place synced Lyrics (`T`)** — powered by LRCLIB (no API key required) with persistent disk caching, auto-scroll, click-to-seek, wheel scrolling, and persisted **`−0.5s / +0.5s`** timing offset controls.
- **3 Live FFT visualizer styles** — **Bars** (with peak-hold), **Mirror Wave**, and **Ambient Pulse** (bass-reactive rim glow). Runs completely off the UI thread via lock-free `Span<float>` WASAPI loopback FFT.
- **Instant audio output device switcher & event-driven per-app volume** — switch between headphones, speakers, or monitors right from the flyout (`0 ms` cached device list updated via Core Audio notifications), with event-driven per-application volume & mute and automatic hot-swap rebinding.
- **Customizable global hotkeys & per-app player volume** — control **only the music player's volume** (`Win + Alt + ↑ / ↓`) right inside fullscreen games or Discord calls, toggle the mini-player (`Win + Alt + M`), or jump straight into Lyrics (`Win + Alt + L`). All hotkeys can be rebound in Settings.
- **Now Playing & Volume corner toasts** — click-through, non-activating glass notifications in the screen corner on track changes (2.6 s) and global player volume adjustments (1.5 s).
- **3-tab Fluent Glass Settings window** — **Widget / Appearance / Controls** tabs with animated switches, **1-click design presets** (*Crystal Glass*, *Minimal 280*, *Karaoke*), live preview, EN/RU localization, Windows Search integration, and **built-in GitHub Releases updater**.

---

## Installation (Recommended)

Download the latest **`MicroBeat-Setup.exe`** from [GitHub Releases](https://github.com/Zfex/MicroBeat/releases/latest):

1. Run **`MicroBeat-Setup.exe`** *(installs for the current user without admin rights; choose `MicroBeat-Setup-standalone.exe` if you don't have [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) installed)*.
2. MicroBeat is registered in **Windows Search / Start Menu**, `Win + R` (`microbeat`), and **Settings → Installed Apps**.
3. Open **Settings** from the flyout gear icon (`⚙`) or right-click menu to pick a preset, customize hotkeys, and check for future updates in one click.

---

## Controls & Keyboard Shortcuts

### Global Hotkeys *(customizable in Settings → Controls)*
| Default Shortcut | Action |
|---|---|
| `Win + Alt + M` | Toggle mini-player flyout from any app |
| `Win + Alt + L` | Open / toggle synced Lyrics overlay |
| `Win + Alt + ↑` / `↓` | Adjust **music player volume only** (+ corner glass OSD) |

### Taskbar Widget
| Action | Result |
|---|---|
| **Left-click cover / text** | Open or close the flyout window |
| **Middle-click** | Play / Pause |
| **Mouse wheel** | Adjust active player volume (+ inline OSD) |
| **Left-click / drag progress bar** | Seek within track |
| **Ctrl + drag** | Reposition the widget along the taskbar |
| **Right-click widget or tray icon** | Fluent context menu (quick controls, sources, Settings, exit) |

### Flyout Window
| Shortcut / Action | Result |
|---|---|
| `Space` / `K` | Play / Pause |
| `←` / `→` | Seek −5 / +5 seconds |
| `Ctrl + ←` / `Ctrl + →` or `J` / `L` | Previous / next track |
| `↑` / `↓` or mouse wheel | Adjust volume (configurable step: `2% / 5% / 10%`) |
| `M` | Mute / unmute |
| `S` / `R` | Toggle Shuffle / Cycle Repeat (`Off → List → Track`) |
| `T` | Toggle in-place synced Lyrics overlay |
| `C` | Toggle Compact horizontal / Full vertical layout |
| `P` | Pin / unpin window on top (drag empty header to move) |
| `Esc` | Close Lyrics overlay or flyout |
| **Left-click / Right-click title** | Copy `Artist — Title` to clipboard / search track in browser |
| **Click source chip (top-left)** | Switch active media session or focus the playing app |
| **Click output device chip (bottom)** | Switch Windows audio output device (headphones / speakers) |

---

## Requirements

- **Windows 10 (19041+)** or **Windows 11** (x64)
- For the lightweight build (`MicroBeat-Setup.exe` / `MicroBeat.exe`) — [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)  
  *(or use `MicroBeat-Setup-standalone.exe`, which bundles .NET 8 and requires no runtime installation)*

---

## Building from Source

Requires [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) (or newer), and optionally [Inno Setup 6](https://jrsoftware.org/isinfo.php) for building the installer.

```powershell
# Lightweight ReadyToRun single-file exe
.\build.ps1

# Lightweight exe + Inno Setup installer (MicroBeat-Setup.exe)
.\build.ps1 -Installer

# Fully standalone exe + installer (no .NET installation required)
.\build.ps1 -SelfContained -Installer
```

---

## Data & Settings

Settings, lyrics disk cache, and per-track lyrics timing offsets are stored in:
```text
%AppData%\MicroBeat\
```

---

## Project Structure

```text
├── Program.cs                  # Single-instance IPC (Search activation, --settings, --quit)
├── PlayerBar.cs                # Taskbar widget, karaoke lyrics, global hotkeys, volume OSD
├── FlyoutForm.cs               # Full & compact Glass flyout, cached layers, lyrics, device menu
├── TrackToastForm.cs           # Click-through corner Now Playing & player volume glass toast
├── SettingsForm.cs             # 3-tab Glass settings window, 1-click presets, hotkey recorder
├── LyricsService.cs            # LRCLIB synced (LRC) lyrics, [GeneratedRegex], disk & offset cache
├── UpdateService.cs            # GitHub Releases auto-updater with streaming progress & install
├── MediaController.cs          # Off-UI-thread WinRT SMTC, two-stage covers, optimistic controls
├── VolumeController.cs         # Event-driven WASAPI per-app volume, device monitor & switcher
├── AudioVisualizer.cs          # Lock-free background Span<float> WASAPI loopback FFT analyzer
├── ThemeAndGraphics.cs         # DrawThemeTextEx crisp text, Crystal Glass, blur & faded text cache
├── FluentMenu.cs               # Custom Windows 11 Fluent context menu renderer
├── NativeMethods.cs            # WinAPI, DWM Glass/Acrylic/Mica, RegisterHotKey, multi-monitor
├── Settings.cs                 # Async debounced atomic JSON settings & hotkey bindings
├── Strings.cs                  # Dynamic version & EN / RU UI localization
├── TaskbarPlayer.csproj        # .NET 8 project configuration (TieredPGO + PublishReadyToRun)
├── build.ps1                   # Release executable & Inno Setup build script
├── installer/MicroBeat.iss     # Inno Setup 6 installer (Windows Search, App Paths, graceful upgrade)
└── .github/workflows/release.yml # Automated CI/CD builds & GitHub Releases on v* tags
```

---

## License

This project is licensed under the [MIT](LICENSE) License.
