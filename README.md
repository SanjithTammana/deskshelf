# DeskShelf

A calmer Windows desktop: app folders that open on hover, widgets for your apps, pages, search and themes, like a phone's home screen. It sits on top of the desktop and leaves Explorer alone.

![A DeskShelf desktop](docs/board.png)

## Install

1. Open [the latest release](../../releases/latest) and download one file:
   - `DeskShelf-…-win-x64.exe` for Intel and AMD processors (most PCs)
   - `DeskShelf-…-win-arm64.exe` for Snapdragon and other Arm processors
2. Run it. The app is not code-signed, so Windows may say **Windows protected your PC**: choose **More info**, then **Run anyway**. (Each release lists SHA-256 checksums if you want to verify the download, or [build it yourself](#build-from-source).)
3. Choose **Yes** to install. No administrator rights are needed.

It starts with Windows, keeps your layout, and you can delete the downloaded file.

**Update:** download the newer file, run it, choose Yes. Your layout and themes stay.

**Remove:** Settings → Apps → Installed apps → DeskShelf → Uninstall. Your Windows look is put back and DeskShelf's taskbar pins are removed. Your layout is kept, so installing again brings it back.

## Using it

| To | Do this |
|---|---|
| Open a folder | Rest the pointer on it, or click it |
| Make a folder | Drag one app onto another |
| Move a tile | Drag it. From an open folder, drag its name, or drag without moving the pointer first |
| Take an app out of a folder | Open it, point at the app, drag it out |
| Resize | Drag a tile's bottom-right corner |
| Edit the screen | Press and hold, on a tile or on empty desktop |
| Search apps and commands | `Ctrl+Alt+Space`, or just start typing on the desktop |
| Turn the page | Two-finger swipe, scroll on empty desktop, `Ctrl+←` `Ctrl+→`, or the dots |
| Carry a tile to another page | Drag it to the side of the screen and wait |
| Pin an app or folder to the taskbar | Right-click → Pin |
| Add an app’s widget | Right-click the app → Add … widget |
| Stack widgets | Drag one onto another of the same size; scroll to flip, right-click to unstack |
| Undo a removal | **Undo** on the note that appears |
| Do a sum or a conversion | Type it in search: `12*(3+4)`, `5 km in mi`; Enter copies |
| Set up another monitor | Right-click → Screens, or a tile → Move to screen |
| Everything else | Right-click |

If another program already uses `Ctrl+Alt+Space`, DeskShelf takes `Alt+Shift+Space` or `Ctrl+Alt+K`; the desktop's right-click menu shows which.

| A folder | Editing |
|---|---|
| ![An open folder](docs/group.png) | ![Edit mode](docs/edit.png) |

![Search](docs/search.png)

## App widgets

![App widgets](docs/widgets.png)

Every program can have a widget, in the same card at every size. Add one from **Add widget**, or by right-clicking an app. The gallery offers the apps that have something to show.

| The widget shows | Where it comes from | Which apps |
|---|---|---|
| Open windows, then recent files. Click to switch or reopen | Windows' own taskbar lists | Any app. Some keep no recent list |
| Today's tokens and the sessions at work | Claude Code's local transcripts | Claude |
| How much of the plan's limits is used | Codex's local session files | Codex / ChatGPT |
| Recent projects, open ones first | The IDE's recent-projects file | JetBrains IDEs |
| Whatever you like | [A small JSON file](docs/widgets.md) | Any program or script |

This is the idea behind iOS and Android widgets (the app supplies the content, the system draws it), adapted to Windows, where apps do not publish widgets to the desktop. The built-in Widgets board is separate and accepts only its own packaged providers.

## Build your own

![The widget builder](docs/builder.png)

**Add widget → Build your own** gives a blank grid at the size you pick. Choose a source and click a piece to place it; drag to move it, drag its corner to resize it.

| Source | Pieces |
|---|---|
| This computer | Time, date, processor, memory, disk, battery, network, uptime |
| Any installed app, new ones listed first | Windows open, memory in use, windows and recent files, open button |
| Claude, Codex, JetBrains | Also tokens today, sessions working, plan limits, latest project |
| [A widget file](docs/widgets.md) | Its figure and each of its rows |
| Yours | A button that opens a site, file or program; your own words |

**Have your AI assistant make one** copies instructions you can paste into Claude, Codex or another assistant on your computer. It writes a widget file, which then appears in the gallery and the builder. DeskShelf has no account or AI connection of its own, and only draws the data.

## Bluetooth

The Bluetooth widget shows whether Bluetooth is on, what is paired, what is connected and, where Windows knows it, each device's battery. **+** opens a panel that lists devices in pairing mode and removes paired ones; a PIN is shown or asked for when the device needs it. Turning Bluetooth off asks twice, since it can take your mouse or keyboard with it. Connecting and disconnecting are Windows' own: click a device to open its settings.

## Screens

Each monitor has its own board and pages. Unplug one and its layout is kept; plug it back in and everything is where you left it. A new monitor starts with a clock.

## Desktop widgets

| Widget | Shows | Set up |
|---|---|---|
| Clock | Dot, digital or analog face | — |
| Weather | Now, today's high and low; three days ahead at the widest size | Pick a city |
| Agenda | Your next two weeks | Paste a calendar link, or choose an `.ics` file |
| Calendar, Notes, Now playing | | — |
| Battery | This computer, and Bluetooth devices that report a charge | — |
| Controls | Volume and mute, the sound output, and screen brightness where Windows can set it | — |
| Focus timer | 5 to 50 minutes, or Pomodoro work and breaks; rings even when hidden | Right-click for Pomodoro |
| Countdown | Days to or since a date | Right-click → Edit countdown |
| Reminders | A checklist; a ticked item can be brought back | Type and press Enter |
| System, Task manager | Processor, memory, disk, network, busiest apps. Click a name to switch to it | — |

For the agenda: in Google Calendar use *Settings → your calendar → Secret address in iCal format*; in Outlook on the web use *Settings → Calendar → Shared calendars → Publish* and copy the ICS link.

## Themes

Built-in themes, or your own colours, background and glass. Icons are redrawn in the theme's colour.

| Ivory & Gold | Moss |
|---|---|
| ![Light theme](docs/light.png) | ![Green theme](docs/moss.png) |

**Make Windows match** (optional, in Themes) can also set the wallpaper, hide the desktop icons, switch light or dark mode, colour the taskbar, and give taskbar buttons themed icons. Each setting is recorded before it is changed, and **Restore my old Windows look** puts it back.

## Library and AI

**Add widget → Library** offers themes and widgets other people made, from [`gallery/`](gallery/). They are data, never code: a shared widget can show figures and open a public `https` address whose whole text you see first, and it cannot start a program. Every pull request there is checked by the same reader the app uses. [How to add yours](gallery/README.md).

In the same panel you can **paste** a theme or widget someone sent you, copy instructions for an AI assistant to make one, and in Themes make a theme **from a picture**.

## What it touches

- **Network:** only for what you set up or open. Weather sends the chosen city's position to Open-Meteo (and what you type, while picking it); the agenda fetches your calendar link; opening the Library fetches its list from this repository on GitHub. No telemetry, no accounts, no update checks.
- **Sound and brightness:** the Controls widget changes them only when you use it.
- **Your apps' data:** app widgets read window titles, Windows' recent lists, and the local files named above, only to draw them. Clicking a recent item opens a document, folder or web address, or hands a code file to its editor; it never runs a program or script. They take numbers, times and names from Claude and Codex files, never what was said. Nothing is stored or sent.
- **Calendar link:** stored encrypted for your Windows account, and never logged.
- **Files:** the program is in `%LOCALAPPDATA%\Programs\DeskShelf`; your layout, themes and the originals of anything changed are in `%LOCALAPPDATA%\DeskShelf`.
- **Registry:** an entry so Windows lists it as installed, plus the appearance settings if you use *Make Windows match*. No services or scheduled tasks.
- **Explorer** is not injected into or patched.

## Limits

- Claude's plan limits are not kept on disk, so its widget shows tokens used, not the limit left.
- Claude, Codex and JetBrains do not document these files; an update could change them, and the widget would then show less.
- Windows does not let Settings, Start, Search, Task view or the tray be restyled.
- A pinned Store app keeps its own taskbar icon until you unpin it. A themed Store app may lose its badge while DeskShelf runs.
- *Show desktop* (`Win+D`) is detected from Windows' window layout, which a future Windows update could change.
- Developed on Windows 11 on Arm. Both builds run the self test automatically; older Windows 10 versions are untried.
- Calendar rules using week numbers, days of the year or times of day show only their first date.

## Build from source

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet publish -c Release -o dist
```

That makes one self-contained file. Run `dist\DeskShelf.exe`, or `dist\DeskShelf.exe --install`.

The self test drives the real gesture handlers without touching your mouse, layout or Windows settings:

```powershell
dotnet publish -c Release -p:SelfTest=true -o selftest/next
```

```powershell
Start-Process selftest/next/DeskShelf.exe -ArgumentList '--selftest', "`"$PWD/selftest/results`"" -Wait; Get-Content selftest/results/selftest.txt
```

| Folder | Holds |
|---|---|
| `src/App` | Start-up, install and update, paths |
| `src/Board` | The desktop: tiles, gestures, folders, pages, panels |
| `src/Look` | Themes, icons, wallpaper |
| `src/Widgets` | One file per widget, the calendar reader, the only network code |
| `src/Apps` | App widgets and builder sources: what each app can show |
| `src/Search` | Ranking and the search box |
| `src/Windows` | Shortcuts, taskbar, Windows settings |
| `tests` | Self test and the pictures above |

`DESKSHELF_DATA` points the app at another data folder, handy for trying changes without risking your layout. A picture named `<app name>.png` in the data folder's `glyphs` folder replaces that app's themed icon.

## DeskSpace 3.0.0

DeskSpace extends DeskShelf into a unified, local-first Windows + cross-Chromium workspace (`win-x64` and `win-arm64`) with seamless upgrades from earlier DeskShelf releases:

- **Smooth upgrades:** Existing `board.json` layouts, folders, themes, and taskbar pins stay intact. On first launch after upgrading, DeskSpace automatically registers/self-heals the local HKCU Native Messaging bridge (`com.deskspace.host`) pointing to the sibling NativeAOT `DeskSpaceHost.exe`.
- **DeskSpace Control** *(right-click desktop → DeskSpace Control…)*: Frameless, live-themed panel with four views — **FEED** (local FTS5 search & delete), **POLICIES** (honest collector status, DB compact, scrubbed handoff export, bridge registration), **SLEEP** (domain sleep-protection vetoes accepting pasted URLs), and **RULES** (validated JSON IA overrides) — plus one-click **PAUSE** and cryptographic **WIPE**.
- **Cross-Chromium Companion Extension (`DeskSpace-Extension-3.0.0.zip`):** Load unpacked in Brave, Chrome, Edge, Vivaldi, or Opera. Includes centered 3-zone New Tab (auto-synced with your desktop theme), opt-in **Side Panel**, and **Focus Shield** (exact hostname-boundary DNR `block` + escalating `focus.html` friction with 2-step removal confirmation). Zero `content_scripts`, zero `web_accessible_resources`, zero unconditional `host_permissions`.
- **Security & Privacy:** See [SECURITY.md](SECURITY.md) (threat model, Named Pipe SDDL/MIC, SBOM & SLSA provenance) and [PRIVACY.md](PRIVACY.md) (100% local storage, zero telemetry, secret scrubbing).

## Credits and licence

Weather data by [Open-Meteo.com](https://open-meteo.com/) (CC BY 4.0), free for non-commercial use. DeskShelf is released under the [MIT licence](LICENSE).
