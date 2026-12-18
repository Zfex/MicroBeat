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

A small taskbar media widget and flyout for Windows 10/11. Works with any player that exposes Windows SMTC (Spotify, Yandex Music, Chrome, Edge, Firefox, Telegram, VLC, AIMP, Apple Music, etc.).

## What it does

- **Taskbar widget**: album art, track title/artist (or synced lyrics line), play/pause/skip controls, draggable progress bar, and scroll-wheel volume. Supports multiple monitors, auto-hide taskbars, and a narrow `280 px` layout.
- **Flyout player**: Glass, Acrylic, Mica, or Solid backdrop; full and compact horizontal modes (`C`); pin-on-top + drag (`P`); optional blurred cover background and 3 audio loopback visualizer modes (Bars, Mirror Wave, Ambient Pulse).
- **Synced lyrics (`T`)**: fetched from LRCLIB with local disk caching, click-to-seek, and saved `±0.5s` per-track offset adjustments.
- **Per-app volume & audio output switching**: controls only the active media player's WASAPI session volume (not system master), with a quick output device switcher in the flyout.
- **Global hotkeys & corner toasts**: customizable hotkeys for toggling the flyout (`Win+Alt+M`), lyrics (`Win+Alt+L`), and music-only volume (`Win+Alt+↑/↓`) while in games or calls, plus optional corner notifications on track change.
- **Settings & updates**: EN/RU UI, 1-click appearance presets, Windows Search / `Win+R` integration, and built-in update check via GitHub Releases.

## Install

Download **`MicroBeat-Setup.exe`** from [Releases](https://github.com/Zfex/MicroBeat/releases/latest) and run it (installs per-user, no admin required).

- Requires **Windows 10 (19041+)** or **Windows 11** (x64) and [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0).
- If you don't have .NET 8 installed, use **`MicroBeat-Setup-standalone.exe`** instead.

## Shortcuts

### Global *(configurable in Settings -> Controls)*

| Shortcut | Action |
|---|---|
| `Win + Alt + M` | Toggle flyout |
| `Win + Alt + L` | Toggle lyrics |
| `Win + Alt + ↑` / `↓` | Adjust music player volume |

### Taskbar widget

| Input | Action |
|---|---|
| Left-click cover / text | Toggle flyout |
| Middle-click | Play / Pause |
| Scroll wheel | Adjust player volume |
| Drag progress bar | Seek |
| `Ctrl` + drag | Move along taskbar |
| Right-click | Context menu |

### Flyout

| Shortcut / Input | Action |
|---|---|
| `Space` / `K` | Play / Pause |
| `←` / `→` | Seek -5s / +5s |
| `Ctrl + ←` / `→`, `J` / `L` | Previous / next track |
| `↑` / `↓` or scroll wheel | Volume |
| `M` | Mute |
| `S` / `R` | Shuffle / Repeat |
| `T` | Toggle lyrics |
| `C` | Compact / Full layout |
| `P` | Pin on top |
| `Esc` | Close lyrics or flyout |
| Left / right-click title | Copy `Artist — Title` / search in browser |
| Click source pill / output pill | Switch active media session / audio output device |

## Build from source

Requires [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) and optionally [Inno Setup 6](https://jrsoftware.org/isinfo.php) for the installer.

```powershell
# Single-file exe (requires .NET 8 Desktop Runtime)
.\build.ps1

# Exe + MicroBeat-Setup.exe
.\build.ps1 -Installer

# Standalone exe + installer (bundles .NET 8)
.\build.ps1 -SelfContained -Installer
```

Settings and cached lyrics live in `%AppData%\MicroBeat\`.

## Layout

```text
├── Program.cs
├── Audio/          WASAPI loopback FFT visualizer, per-app volume, output device switcher
├── Config/         JSON settings, hotkey bindings, EN/RU strings
├── Interop/        Win32 / DWM backdrop, hotkey, and multi-monitor P/Invoke
├── Services/       SMTC media controller, LRCLIB lyrics client, GitHub updater
├── UI/             Taskbar widget, flyout (partial), corner toasts, settings, GDI/UxTheme helpers
├── installer/      Inno Setup 6 script
└── build.ps1
```

## License

[MIT](LICENSE)
