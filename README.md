<div align="center">

# WinIsland

**A Dynamic Island for Windows.**

[![Release](https://img.shields.io/github/v/release/zHeuzy2/WinIsland?label=download&color=0A84FF)](https://github.com/zHeuzy2/WinIsland/releases/latest)
[![Build](https://github.com/zHeuzy2/WinIsland/actions/workflows/build.yml/badge.svg)](https://github.com/zHeuzy2/WinIsland/actions/workflows/build.yml)
![Windows 10/11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4)
[![License: source-available](https://img.shields.io/badge/license-source--available-lightgrey)](LICENSE)

<img src="WinIsland/demo/winisland-demo.gif" width="720" alt="WinIsland: music, track change, timer, tasks, system stats and settings" />

</div>

WinIsland puts a small black pill at the top of your screen. Most of the time
it just shows the song that's playing, the clock and the weather. Point at it
(or click, if you prefer) and it opens into a panel with your music, a timer,
your tasks and calendar, the files you're moving around and a few other things
you'd otherwise dig through the taskbar for. Move the mouse away and it folds
back up.

It's drawn from scratch and only redraws when something changes, with
animations paced to your monitor's refresh rate.

## The closed island

The pill changes with what's going on:

- the current song, with its artwork and a small waveform, or the line being
  sung if lyrics are on;
- a countdown when the timer is running, or your next meeting when one starts
  within the hour;
- download progress, files going to or coming from your phone;
- an orange dot while any app is using the microphone.

Things that happen in the background show up on it for a few seconds: volume
and brightness changes, a Bluetooth headset connecting (with its battery
level), Wi-Fi dropping, low battery, a finished download, and the notifications
other apps send to Windows. Click a notification and the app that sent it comes
to the front.

When a maximized or full-screen window is underneath, the island shrinks to a
thin bar so it doesn't cover anything. Hover over it to bring it back.

<table>
  <tr>
    <td align="center"><img src="WinIsland/demo/screens/compact-music.png" width="400" alt="Closed island playing music" /><br /><sub>Playing music</sub></td>
    <td align="center"><img src="WinIsland/demo/screens/compact-lyrics.png" width="400" alt="The line being sung on the closed island" /><br /><sub>With lyrics on</sub></td>
  </tr>
  <tr>
    <td align="center"><img src="WinIsland/demo/screens/now-playing.png" width="400" alt="A new song starting" /><br /><sub>A new song starting</sub></td>
    <td align="center"><img src="WinIsland/demo/screens/compact-notification.png" width="400" alt="A notification on the island" /><br /><sub>A notification. Click it to open the app</sub></td>
  </tr>
</table>

## Inside

Every tab can be turned off in **Settings › Visible tabs**, so you only keep
the ones you use.

**Music.** A player for whatever is playing: Spotify, Apple Music, YouTube in
the browser, any app that reports to Windows. Big artwork, seeking, and a
volume slider that changes only that app, not the whole system. Synced lyrics
come from [LRCLIB](https://lrclib.net); click a line to jump to it. You choose
which apps are allowed to take over the island, so a video in a browser tab
doesn't push your music away.

**Timer.** A Pomodoro timer with Focus, Break and Long break, a progress ring
and the time it will end.

**Tasks.** A simple checklist with optional dates and times. Overdue items turn
red.

**Agenda.** Your upcoming events from Google Calendar (or any iCal link),
with a reminder on the island ten minutes before each one.

**System.** CPU and memory gauges and a live chart of network traffic.

**Clipboard.** The last 30 things you copied. Click one to copy it again.
Anything a password manager marks as private is never recorded.

**Notifications.** A history of the notifications that reached the island.
Click one to open its app. Saved encrypted for your Windows account, or kept in
memory only if you turn that off.

**Tray.** Drop files on the island to keep them at hand, then drag them out
into another window or send them to your phone. Files your phone sends land
here too.

**Camera.** A quick mirror from your webcam before a call.

**Assistant.** A chat that runs on the AI tools you already use: Claude Code,
Codex, Antigravity, OpenCode, Gemini CLI, any agent that speaks the
[Agent Client Protocol](https://agentclientprotocol.com), or any API
compatible with OpenAI's or Anthropic's. Press <kbd>Alt</kbd>+<kbd>Space</kbd>
anywhere to open it. You can add several accounts per service; when one runs
into its usage limit, the question moves to the next one. The agents can only
talk: WinIsland turns down every tool they ask to run.

<table>
  <tr>
    <td align="center"><img src="WinIsland/demo/screens/music.png" width="400" alt="Music player" /><br /><sub>Music</sub></td>
    <td align="center"><img src="WinIsland/demo/screens/lyrics.png" width="400" alt="Synced lyrics" /><br /><sub>Lyrics</sub></td>
  </tr>
  <tr>
    <td align="center"><img src="WinIsland/demo/screens/timer.png" width="400" alt="Timer" /><br /><sub>Timer</sub></td>
    <td align="center"><img src="WinIsland/demo/screens/tasks.png" width="400" alt="Tasks" /><br /><sub>Tasks</sub></td>
  </tr>
  <tr>
    <td align="center"><img src="WinIsland/demo/screens/agenda.png" width="400" alt="Agenda" /><br /><sub>Agenda</sub></td>
    <td align="center"><img src="WinIsland/demo/screens/system.png" width="400" alt="System stats" /><br /><sub>System</sub></td>
  </tr>
  <tr>
    <td align="center"><img src="WinIsland/demo/screens/notifications.png" width="400" alt="Notification history" /><br /><sub>Notifications</sub></td>
    <td align="center"><img src="WinIsland/demo/screens/clipboard.png" width="400" alt="Clipboard history" /><br /><sub>Clipboard</sub></td>
  </tr>
  <tr>
    <td align="center"><img src="WinIsland/demo/screens/tray.png" width="400" alt="File tray" /><br /><sub>Tray</sub></td>
    <td align="center"><img src="WinIsland/demo/screens/incoming.png" width="400" alt="Files arriving from a phone" /><br /><sub>Files arriving from a phone</sub></td>
  </tr>
  <tr>
    <td align="center"><img src="WinIsland/demo/screens/assistant.png" width="400" alt="Assistant" /><br /><sub>Assistant</sub></td>
    <td align="center"><img src="WinIsland/demo/screens/settings.png" width="400" alt="Settings" /><br /><sub>Settings</sub></td>
  </tr>
</table>

## Your phone

WinIsland trades files with phones over your Wi-Fi, without cables or cloud
uploads.

- **Android** (Samsung, Pixel and most others) uses the Quick Share that's
  already on the phone. The PC shows up in the Android share sheet; to send
  from the PC, set the phone's Quick Share visibility to "Everyone" and keep
  Bluetooth on.
- **iPhone** needs the free [LocalSend](https://localsend.org) app.

Incoming files wait for you to accept them on the island, then go to
`Downloads\Quick Share` or `Downloads\LocalSend` and appear on the tray. If
Windows asks, allow WinIsland on private networks.

## Install

1. Download **`WinIsland-x.y.z-Setup.exe`** from the
   [latest release](https://github.com/zHeuzy2/WinIsland/releases/latest).
2. Run it. It adds a Start menu shortcut and can start WinIsland with Windows.

If you'd rather not install anything, take **`WinIsland-x.y.z-portable.zip`**,
unzip it anywhere and run `WinIsland.exe`.

You need Windows 10 version 2004 (build 19041) or later, 64-bit. Everything
else comes in the package.

WinIsland checks for new versions every six hours and asks before installing
one. To quit, right-click its icon in the system tray and choose **Exit**.

## Setting things up

Most of it works as soon as it starts. A few features need a minute:

- **Calendar.** In Google Calendar, open *Settings › your calendar › Secret
  address in iCal format* and copy the link. In WinIsland, go to
  *Settings › Calendar* and click *Paste copied iCal link*.
- **Exact download progress.** Without help, WinIsland watches your Downloads
  folder and can show the speed but not the percentage. For the percentage,
  click *Settings › Downloads* to open the bundled extension's folder, then
  load it in `chrome://extensions` or `edge://extensions` with Developer mode
  on and *Load unpacked*.
- **Assistant.** Pick a service on the assistant's settings page (the gear next
  to the prompt). The command-line tools use the login you already have on this
  PC; APIs need a URL and a key, which is stored encrypted.
- **Notifications.** Windows asks once whether WinIsland can read your
  notifications. If you said no, allow it again under *Settings › Privacy &
  security › Notifications* in Windows.

## Privacy

There's no account and no telemetry. WinIsland only connects to:

- `ip-api.com` and `open-meteo.com` for the weather (your approximate location
  from your IP, no key);
- `lrclib.net` for lyrics, with the title and artist of the song playing;
- the iCal link you pasted, every ten minutes;
- `api.github.com` to look for updates;
- the AI service you picked, and only with what you type in the assistant;
- phones on your own network, for Quick Share and LocalSend.

Everything it keeps stays in `%AppData%\WinIsland`: settings and tasks, the
tray list, the assistant chat, and the clipboard and notification history when
you choose to save them. Notification history and API keys are encrypted for
your Windows account.

## For developers

C# on .NET 8, drawn with [SkiaSharp](https://github.com/mono/SkiaSharp) into a
raw Win32 layered window. There's no WinForms or WPF: every pixel and every
click region comes from the renderer.

```bash
cd WinIsland
dotnet run -c Release
```

The app has a few helpers built in:

```bash
WinIsland.exe --snapshot <folder>                 # every screen as a PNG, without opening the window
WinIsland.exe --bench                             # render time per frame
WinIsland.exe --demo <out.mkv> <assets> <stills>  # the walkthrough and screenshots in this README
```

`./build-demo.ps1` rebuilds the GIF and the screenshots (needs ffmpeg).

### Releasing

Every push is built by [`build.yml`](.github/workflows/build.yml). To publish
a version, push a tag:

```bash
git tag v1.2.3
git push origin v1.2.3
```

[`release.yml`](.github/workflows/release.yml) builds the app, the installer
and the portable zip, writes the release notes from the commits since the last
tag, and publishes the GitHub release. Installed copies pick it up within six
hours, and each download is checked against the SHA-256 published with it.

### Where things are

| Path | What's in it |
| --- | --- |
| `Program.cs` | Window, input, main loop, frame pacing, and the actions behind every button |
| `Renderer*.cs` | Everything on screen: the island, each tab, the assistant, lyrics, text and font fallback |
| `Layout.cs` | The island's size in each state |
| `Model.cs` / `Settings.cs` | Shared state, saved settings, migrations and the Portuguese and English strings |
| `Services/` | One file per feature: media, lyrics, volume and brightness, notifications, calendar, clipboard, tray, downloads, LocalSend, the assistant and its ACP client, updates and more |
| `QuickShare/` | The Quick Share protocol: mDNS, Bluetooth wake-up, the connection and its `.proto` files |
| `Snapshot.cs` / `Demo.cs` | Screenshot, benchmark and demo tooling |
| `extension/chromium` | The browser extension for download progress |
| `installer/` | Inno Setup script |

## License

WinIsland is **source-available, not open source**. Copyright (c) 2026 zHeuzy,
all rights reserved. The full terms are in [`LICENSE`](LICENSE).

In short, you can read the code, build it, run WinIsland on your own computers
for personal use, and send pull requests. You can't copy the code or parts of
it into another project, redistribute WinIsland (re-uploads, mirrors, repacks,
modified builds) or use it commercially without written permission.
