# DeskShelf

Black tiles on the Windows desktop: app groups that open on hover, a dot-matrix clock, pinnable taskbar groups.

Build and test: `dotnet publish -c Release -o app`, then `app\DeskShelf.exe --selftest selftest`.
Run: `app\DeskShelf.exe`. Layout is in `app\board.json`. Custom icons: `app\glyphs\<name>.png`.

## Rules

1. Explorer, the taskbar and the wallpaper are not modified, injected into, or re-parented into.
2. User shortcuts are read and opened only. Icons are recoloured in memory, never on disk.
3. No registry writes, services or scheduled tasks. Start with Windows is a menu choice, off by default.
4. Anything that depends on undocumented behaviour must fail soft: the tiles misbehave, Windows does not.
5. The runtime ships inside the folder.

The one soft dependency: desktop window class names, used to detect Show desktop (`DesktopLevel.cs`).

## Themes, widgets, matching Windows (2026-12-24)

- Right-click a tile: open, pin to taskbar (Windows asks Yes/No), size, themes, edit screen.
- Press and hold a tile for edit mode: add widgets or apps, drag, resize, remove.
- "Apply to Windows" in Themes changes wallpaper, desktop icon visibility, light/dark mode,
  taskbar pin icons and startup. Each is recorded first; "Restore my old Windows look" undoes them.
  Originals: app\old-wallpaper.*, app\taskbar-original\. Restore before deleting the app folder.

## Taskbar icons of running apps

With **Taskbar icons** on, each open app that is not pinned gets the theme's icon. DeskShelf sets the
window's taskbar properties; nothing in the app is changed, and closing DeskShelf removes them. While
themed, a Store-style app may lose its unread badge and its right-click recent list. A pinned Store app
keeps its own icon until you unpin it. Settings, Start, Search, Task view and the tray cannot be restyled.

## Safety nets

- The layout is saved beside the old file and swapped in; `board.json.bak` is the save before it.
- On a smaller screen tiles move into view, and go back on the usual one.
- Widgets stop updating while a maximized window covers the desktop.
- An uninstalled app is hidden; its place in the layout is kept.
