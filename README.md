# WinIsland

A **Dynamic Island** for Windows. A black island that hangs from the top edge of
your screen (or floats, if you prefer) and shows what's playing, timers, tasks,
your calendar, system stats, clipboard history and system alerts, with fluid
60 fps animations and full High-DPI support.

Written in pure C# on top of **SkiaSharp** and **Win32** (a *layered* window with
no WinForms/WPF), rendering only when something changes so it stays light.

![WinIsland demo](WinIsland/demo/C2kZ4bM65H.gif)

## ✨ Features

- 🎵 **Music** — Apple Music-style player for the active media session (Spotify,
  browsers, etc.): large artwork over a blurred backdrop, seekable progress,
  transport controls and a volume slider that changes **only the app that is
  playing**. Track changes animate the artwork and titles. When collapsed, the
  island shows the artwork, the title and a live waveform in the album color.
- ⏱️ **Timer** — iOS Clock-style Pomodoro timer (Focus, Break, Long Break) with
  a progress ring and the finish time.
- ✅ **Tasks** — Reminders-style checklist with due dates and times.
- 📅 **Agenda** — upcoming events from Google Calendar (secret iCal link), with a
  reminder on the island 10 minutes before each event.
- 📊 **System** — CPU, memory and network widgets.
- 📋 **Clipboard history** — recent copied text, kept in memory by default;
  content marked private by password managers is never recorded.
- 📷 **Camera** — a live webcam preview inside the island.
- 🔔 **Notifications & alerts** — mirrors Windows notifications, plus volume,
  brightness, battery and connectivity alerts.
- 🎨 **Customization** — attached (notch) or floating style, position, accent
  color, album-art tinting, language (Portuguese/English), visible tabs.
- ⬆️ **Auto-update** — checks GitHub Releases at launch and every 6 hours and
  installs new versions from **Settings › Updates** or the tray icon. Downloads
  are verified against the SHA-256 digest GitHub publishes for each asset.

## 🚀 Getting started

### Download

Grab the latest build from the
[**Releases**](https://github.com/zHeuzy2/WinIsland/releases) page:

- **`WinIsland-x.y.z-Setup.exe`** — the installer (recommended). It installs
  WinIsland, adds shortcuts and can start it with Windows.
- **`WinIsland-x.y.z-portable.zip`** — a portable build. Unzip anywhere and run
  `WinIsland.exe`.

Both are self-contained: no .NET install is required.

### Build it yourself

#### Prerequisites

- Windows 10 version 19041 (2004) or later
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

#### Run from source

```bash
cd WinIsland
dotnet run -c Release
```

Developer helpers:

```bash
WinIsland.exe --snapshot <folder>   # render every screen to PNG files
WinIsland.exe --bench               # print render time per frame for each screen
```

## 📦 Releasing a new version

Releases are built by GitHub Actions
([`.github/workflows/release.yml`](.github/workflows/release.yml)). To publish:

```bash
git tag v1.2.3
git push origin v1.2.3
```

The workflow builds the self-contained app, the installer and the portable zip,
writes the release notes from the commits since the previous tag, and publishes
the GitHub Release. Installed copies detect it automatically.

Every push and pull request is also compiled by
[`.github/workflows/build.yml`](.github/workflows/build.yml).

`build-release.ps1` still produces the same artifacts locally (needs
[Inno Setup 6](https://jrsoftware.org/isdl.php)).

## 🧩 Project structure

| File / Folder | Responsibility |
| --- | --- |
| `Program.cs` | Main loop, layered Win32 window, input, frame pacing |
| `Renderer.cs` | All UI drawing with SkiaSharp |
| `Layout.cs` | Island sizes for each state |
| `Model.cs` | Shared application state (`AppState`) |
| `Settings.cs` | Settings persistence and localization (`Loc`) |
| `Composer.cs` | Inline task editor |
| `Spring.cs` | Damped-spring integrator for animations |
| `Native.cs` | Win32 P/Invoke declarations |
| `Services/` | Media, volume/brightness HUD, timer, calendar, clipboard, system monitor, weather, battery, connectivity, notifications, camera and updates |

Settings are stored in `%AppData%\WinIsland\settings.json`.

## ⚙️ Permissions & network

- **Camera**: requires camera access permission in Windows settings.
- **Notifications**: requires *UserNotificationListener* permission.
- **Weather**: IP-based geolocation (`ip-api.com`) and the forecast
  (`open-meteo.com`), both free and keyless.
- **Calendar**: only the iCal link you paste is fetched (every 10 minutes).
- **Updates**: `api.github.com` for the latest release of this repository.

No other telemetry is collected.

## 🛠️ Built with

- C# / .NET 8
- [SkiaSharp](https://github.com/mono/SkiaSharp) for rendering
- [Ical.Net](https://github.com/rianjs/ical.net) for calendar parsing
- Win32 API (UpdateLayeredWindow, DWM, hooks, Core Audio)
- Windows Runtime APIs (GSMTC, MediaCapture, UserNotificationListener)

## 📄 License

Distributed under the MIT License. See [`LICENSE`](LICENSE) for details.
