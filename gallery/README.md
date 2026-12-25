# The DeskShelf library

Themes and widget layouts anyone can offer. DeskShelf lists them under **Themes → Library & AI** and **Add widget → Library**.

## Add yours

1. In DeskShelf, make a theme or build a widget, then choose **Share** (themes) or right-click → **Copy to share** (widgets).
2. Save the text as `themes/your-name.json` or `widgets/your-name.json`: small letters, digits and `-`.
3. Set `author`, and add a `description`.
4. Update the list: `DeskShelf.exe --lint <path to this folder> report.txt --write`
5. Open a pull request that changes only your item and `index.json`.

A check runs on every pull request. Run it yourself with the command above, without `--write`.

## The format

One JSON object per file, UTF-8, at most 16 KB. Unknown keys are refused.

| Key | Theme | Widget |
|---|---|---|
| `format` | `1` | `1` |
| `type` | `"theme"` | `"widget"` |
| `name` (≤ 30), `author` (≤ 40) | required | required |
| `description` (≤ 120) | optional | optional |
| `theme` | `tile`, `ink`, `accent`, `back1`, `back2` as `#RRGGBB`; `pattern` `Dots`, `Glow` or `Plain`; `glass` 0–0.8; `recolor`; `taskbar` | |
| `size` | | `[1,1]` `[2,1]` `[2,2]` `[3,2]` `[3,3]` `[4,2]` `[4,4]` |
| `blocks` | | 1–24, on a grid twice the size, none overlapping |

`ink` on `tile` must have a contrast of at least 3 to 1.

| Block `source` | Also takes | Shows |
|---|---|---|
| `system` | `piece`: `stat:time` `stat:date` `stat:cpu` `stat:memory` `stat:disk` `stat:free` `stat:battery` `stat:down` `stat:up` `stat:uptime` | This computer |
| `app` | `app` (a program's name), `piece`: `headline` `list` `stat:windows` `stat:memory` | What that program has open |
| `text` | `text` | Your words |
| `button` | `text`, `url` | Opens a web address |

Every block has `x`, `y`, `w`, `h`.

## What an item can never do

Items are data. They cannot contain code or scripts, name a file or folder, start a program, include pictures, or send anything from the computer. A button opens a plain `https://` address of a public site, shown in full before the widget is added. DeskShelf checks every item again after downloading it.
