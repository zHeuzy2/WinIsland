<div align="center">

# WinIsland

**The Dynamic Island, made for Windows.**

A black island that hangs from the top of your screen like a notch and turns into
whatever you need: a music player, a timer, your tasks, your calendar, live
system stats and your clipboard, with smooth 60 fps animations.

[![Release](https://img.shields.io/github/v/release/zHeuzy2/WinIsland?label=download&color=0A84FF)](https://github.com/zHeuzy2/WinIsland/releases/latest)
[![Build](https://github.com/zHeuzy2/WinIsland/actions/workflows/build.yml/badge.svg)](https://github.com/zHeuzy2/WinIsland/actions/workflows/build.yml)
![Windows 10/11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4)
[![License: source-available](https://img.shields.io/badge/license-source--available-lightgrey)](LICENSE)

<img src="WinIsland/demo/winisland-demo.gif" width="720" alt="WinIsland demo: music, track change, timer, tasks, system stats and settings" />

</div>

## ✨ What it does

**Hover or click the island and it opens. Move away and it closes.** In between
it stays out of the way, showing only what matters right now.

| | |
| --- | --- |
| 🎵 **Music** | An Apple Music–style player for whatever is playing (Spotify, YouTube, any app): large artwork over a blurred backdrop, seeking, and a volume slider that changes **only the app that's playing**. Songs animate in when they change. |
| ⏱️ **Timer** | A Clock-style Pomodoro timer (Focus, Break, Long break) with a progress ring and the time it will finish. |
| ✅ **Tasks** | A Reminders-style list with due dates and times; overdue items turn red. |
| 📅 **Agenda** | Your next events from Google Calendar, with a heads-up on the island 10 minutes before each one. |
| 📊 **System** | CPU and memory gauges plus a live network chart. |
| 📋 **Clipboard** | The last things you copied, one click to copy again. Kept in memory only by default, and anything marked private by password managers is skipped. |
| 🔔 **Alerts** | Volume, brightness, battery, Wi-Fi/Bluetooth and Windows notifications, shown on the island. |
| 🎨 **Yours** | Attached (notch) or floating style, position, accent color, album-art tinting, Portuguese or English, and which tabs show up. |
| ⬆️ **Updates** | Finds new versions on its own and installs them from Settings in one click. |

### A closer look

<table>
  <tr>
    <td align="center"><img src="WinIsland/demo/screens/compact-music.png" width="400" alt="Compact island playing music" /><br /><sub>Closed: artwork and a live waveform</sub></td>
    <td align="center"><img src="WinIsland/demo/screens/music.png" width="400" alt="Music player" /><br /><sub>Music player</sub></td>
  </tr>
  <tr>
    <td align="center"><img src="WinIsland/demo/screens/timer.png" width="400" alt="Timer" /><br /><sub>Timer</sub></td>
    <td align="center"><img src="WinIsland/demo/screens/tasks.png" width="400" alt="Tasks" /><br /><sub>Tasks</sub></td>
  </tr>
  <tr>
    <td align="center"><img src="WinIsland/demo/screens/system.png" width="400" alt="System stats" /><br /><sub>System</sub></td>
    <td align="center"><img src="WinIsland/demo/screens/settings.png" width="400" alt="Settings" /><br /><sub>Settings</sub></td>
  </tr>
</table>

## 🚀 Install

1. Download **`WinIsland-x.y.z-Setup.exe`** from the
   [latest release](https://github.com/zHeuzy2/WinIsland/releases/latest).
2. Run it. It installs WinIsland, adds a Start menu shortcut and can start it
   with Windows.

Prefer not to install? Grab **`WinIsland-x.y.z-portable.zip`**, unzip it
anywhere and run `WinIsland.exe`.

Requires Windows 10 version 2004 (build 19041) or later, 64-bit. Nothing else to
install: .NET is bundled.

To quit, right-click the WinIsland icon in the system tray and choose **Exit**.

### Connect your calendar

In Google Calendar open **Settings › your calendar › Secret address in iCal
format** and copy the link. Then in WinIsland go to **Settings › Calendar** and
click **Paste copied iCal link**.

## 🔒 Privacy

WinIsland has no account and no telemetry. It only talks to:

- `ip-api.com` and `open-meteo.com` for the weather (approximate location, no key);
- the iCal link you paste, every 10 minutes;
- `api.github.com` to check for new versions.

Settings and tasks live in `%AppData%\WinIsland\settings.json`.

## 🛠️ For developers

Built in C# / .NET 8 on [SkiaSharp](https://github.com/mono/SkiaSharp) and raw
Win32 (a layered window, no WinForms/WPF). The island only redraws when
something changes, and animations are paced to the display's refresh rate.

```bash
cd WinIsland
dotnet run -c Release
```

Helpers built into the app:

```bash
WinIsland.exe --snapshot <folder>                 # every screen as PNG
WinIsland.exe --bench                             # render time per frame
WinIsland.exe --demo <out.mkv> <assets> <stills>  # the README walkthrough
```

`./build-demo.ps1` regenerates the GIF and screenshots above (needs ffmpeg).

### Releasing

Every push is compiled by
[`build.yml`](.github/workflows/build.yml). To publish a version:

```bash
git tag v1.2.3
git push origin v1.2.3
```

[`release.yml`](.github/workflows/release.yml) builds the app, the installer
and the portable zip, writes the release notes from the commits since the last
version, and publishes the GitHub release. Installed copies find it within six
hours and offer to install it; downloads are checked against the SHA-256
GitHub publishes for each file.

### Project layout

| Path | What's in it |
| --- | --- |
| `Program.cs` | Window, input, main loop and frame pacing |
| `Renderer.cs` | Everything you see, drawn with SkiaSharp |
| `Layout.cs` | Island sizes for each state |
| `Model.cs` / `Settings.cs` | Shared state, saved settings and translations |
| `Services/` | Media, volume and brightness, timer, calendar, clipboard, system stats, weather, battery, connectivity, notifications, camera, updates |
| `Snapshot.cs` / `Demo.cs` | Screenshot, benchmark and demo tooling |
| `installer/` | Inno Setup script |

## 📄 License

WinIsland is **source-available, not open source**. Copyright (c) 2026 zHeuzy, all rights reserved. See [`LICENSE`](LICENSE) for the full terms.

- ✅ You can read the code, build it and run WinIsland on your own PCs for personal use, and send pull requests.
- ❌ You can't copy the code (or parts of it) into another project, redistribute WinIsland (re-uploads, mirrors, repacks, modded builds) or use it commercially without written permission.
