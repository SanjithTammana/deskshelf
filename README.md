# DeskShelf

A calmer Windows desktop: app folders that open on hover, widgets, pages, search and themes, like a phone's home screen. It sits on top of the desktop and leaves Explorer alone.

![A DeskShelf desktop](docs/board.png)

## Install

1. Open [the latest release](../../releases/latest) and download one file:
   - `DeskShelf-…-win-x64.exe` for Intel and AMD processors (most PCs)
   - `DeskShelf-…-win-arm64.exe` for Snapdragon and other Arm processors
2. Run it. The app is not code-signed, so Windows may say **Windows protected your PC**: choose **More info**, then **Run anyway**. (Each release lists SHA-256 checksums if you want to verify the download, or [build it yourself](#build-from-source).)
3. Choose **Yes** to install. No administrator rights are needed.

It starts with Windows, keeps your layout, and you can delete the downloaded file.

**Update:** download the newer file, run it, choose Yes. Your layout and themes stay.

**Remove:** Settings → Apps → Installed apps → DeskShelf → Uninstall. Your Windows look is put back.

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
| Everything else | Right-click |

If another program already uses `Ctrl+Alt+Space`, DeskShelf takes `Alt+Shift+Space` or `Ctrl+Alt+K`; the desktop's right-click menu shows which.

| A folder | Editing |
|---|---|
| ![An open folder](docs/group.png) | ![Edit mode](docs/edit.png) |

![Search](docs/search.png)

## Widgets

| Widget | Shows | Set up |
|---|---|---|
| Clock | Dot, digital or analog face | — |
| Weather | Now, today's high and low; three days ahead at the widest size | Pick a city |
| Agenda | Your next two weeks | Paste a calendar link, or choose an `.ics` file |
| Calendar, Notes, Battery, Now playing | | — |
| System, Task manager | Processor, memory, disk, network, busiest apps | — |

For the agenda: in Google Calendar use *Settings → your calendar → Secret address in iCal format*; in Outlook on the web use *Settings → Calendar → Shared calendars → Publish* and copy the ICS link.

## Themes

Built-in themes, or your own colours, background and glass. Icons are redrawn in the theme's colour.

| Ivory & Gold | Moss |
|---|---|
| ![Light theme](docs/light.png) | ![Green theme](docs/moss.png) |

**Make Windows match** (optional, in Themes) can also set the wallpaper, hide the desktop icons, switch light or dark mode, colour the taskbar, and give taskbar buttons themed icons. Each setting is recorded before it is changed, and **Restore my old Windows look** puts it back.

## What it touches

- **Network:** only for widgets you set up. Weather sends the chosen city's position to Open-Meteo (and what you type, while picking it); the agenda fetches your calendar link. No telemetry, no accounts, no update checks.
- **Calendar link:** stored encrypted for your Windows account, and never logged.
- **Files:** the program is in `%LOCALAPPDATA%\Programs\DeskShelf`; your layout, themes and the originals of anything changed are in `%LOCALAPPDATA%\DeskShelf`.
- **Registry:** an entry so Windows lists it as installed, plus the appearance settings if you use *Make Windows match*. No services or scheduled tasks.
- **Explorer** is not injected into or patched.

## Limits

- One screen: the board covers the primary monitor.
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
| `src/Search` | Ranking and the search box |
| `src/Windows` | Shortcuts, taskbar, Windows settings |
| `tests` | Self test and the pictures above |

`DESKSHELF_DATA` points the app at another data folder, handy for trying changes without risking your layout. A picture named `<app name>.png` in the data folder's `glyphs` folder replaces that app's themed icon.

## Credits and licence

Weather data by [Open-Meteo.com](https://open-meteo.com/) (CC BY 4.0), free for non-commercial use. DeskShelf is released under the [MIT licence](LICENSE).
