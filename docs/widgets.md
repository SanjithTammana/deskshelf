# Publishing a widget from your own program

Write a JSON file into `%LOCALAPPDATA%\DeskShelf\widgets`. It shows up in **Add widget**, and the widget redraws within a few seconds of each change. Nothing to register, no library, no running service.

```json
{
  "title": "Nightly build",
  "value": "passing",
  "caption": "written by a script",
  "link": "https://example.com/build",
  "rows": [
    { "label": "tests", "value": "209 of 209", "progress": 1 },
    { "label": "coverage", "value": "82%", "progress": 0.82 }
  ]
}
```

| Field | Shows | Limit |
|---|---|---|
| `title` | Heading. The file's name if left out | 80 characters |
| `value` | The large figure | 80 characters |
| `caption` | A line under the figure | 80 characters |
| `rows` | `label`, `value`, and `progress` from 0 to 1 | 20 rows; fewer on small sizes |
| `link` | Opened when the widget is clicked | `http` or `https` only |
| `timeline` | Entries with a `date`, for things known in advance | 200 entries |

Every field is optional. The whole file must stay under 64 KB.

## Timeline

Instead of rewriting the file at the right moment, list what to show and when. The latest entry whose `date` has passed replaces the fields it names.

```json
{
  "title": "Deploys",
  "value": "open",
  "timeline": [
    { "date": "2027-03-05T16:00:00", "value": "frozen", "caption": "until Monday" },
    { "date": "2027-03-08T09:00:00", "value": "open", "caption": "" }
  ]
}
```

## From PowerShell

```powershell
$folder = "$env:LOCALAPPDATA\DeskShelf\widgets"
New-Item -ItemType Directory -Force $folder | Out-Null
@{ title = 'Disk'; value = "$([math]::Round((Get-PSDrive C).Free / 1GB)) GB"; caption = 'free on C:' } |
    ConvertTo-Json | Set-Content -Encoding utf8 "$folder\disk.json"
```

A widget file is data only. DeskShelf never runs anything in it, and the one thing it can open is a web address.
