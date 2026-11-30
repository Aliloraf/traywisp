# Plugin compatibility

How TrayWisp relates to SwiftBar, xbar and Crossbar, and how its two output formats relate to each other.

TrayWisp is an independent implementation for Windows. It understands a **documented subset** of the text output that SwiftBar and xbar plugins print, and it has a JSON protocol of its own. **It does not claim full compatibility** with any of these tools, and it neither imports nor translates plugins.

The statements about other tools below are based on their public documentation as consulted for [output-protocol.md](output-protocol.md#compatibility-with-swiftbar-xbar-and-crossbar) and [plugin-format.md](plugin-format.md); they may change.

## Contents

- [The formats](#the-formats)
- [Running an existing plugin](#running-an-existing-plugin)
- [Features](#features)
- [Where output is shown](#where-output-is-shown)
- [From text to JSON](#from-text-to-json)
- [Compatibility of the marker](#compatibility-of-the-marker)

## The formats

| Format | In TrayWisp |
| --- | --- |
| Text output (titles, `---`, `--` submenus, `\| name=value`) | Supported as specified in [output-protocol.md](output-protocol.md). The default. |
| SwiftBar text output | The subset above. Streamable plugins, images, symbols and other macOS features are not supported. |
| xbar text output | The subset above. |
| Crossbar text output | Where it is the same subset. Command strings (`bash='cmd --flag'`) are not split. |
| Crossbar JSON output | **Not supported.** |
| TrayWisp JSON, version 1 | [json-output-protocol.md](json-output-protocol.md). TrayWisp's own; no other tool reads it. Selected only by its first line. |

## Running an existing plugin

Most SwiftBar and xbar plugins are shell scripts for macOS, which TrayWisp does not run. A Python, Node.js or PowerShell plugin may work if it

1. has a supported extension (`.py`, `.js`, `.ps1`) and file name;
2. needs nothing of macOS (`osascript`, `open`, Homebrew paths, `/usr/bin`);
3. prints UTF-8 and exits with code 0;
4. prints the supported subset of the text format.

Copy it into the plugin folder yourself, read it, and approve it. TrayWisp never downloads, installs, converts or updates plugins. `traywisp validate-output` shows what TrayWisp makes of its output and what it does not support, without running anything. Mind the plugin's license when you change or share it.

## Features

| Feature | SwiftBar, xbar | TrayWisp text | TrayWisp JSON 1 |
| --- | --- | --- | --- |
| Several titles | cycled in the menu bar | all shown side by side in the status bar; the first one in the tray tooltip | the same |
| Submenus | `--` per level | yes, 8 levels; orphans are dropped, not re-parented | `children`, 8 levels |
| Nested separators | not documented | `-----`, `-------`, … | `{"type": "separator"}` in `children` |
| `color` | CSS colour or hexadecimal; SwiftBar also a pair | 148 names, `#RGB`, `#RRGGBB`, `light,dark`; status bar titles only, with a contrast of 4.5:1 | the same; a pair is an object |
| `font`, `size` | yes | status bar titles only, installed families, 10–24 units | the same |
| `length`, `trim`, `tooltip` | yes | yes | `format` |
| `dropdown=false` | yes | yes | `"showInDropdown": false` |
| `disabled`, `checked` | yes | yes | yes |
| `href` | any URL | `http` and `https`, after confirmation | `url` action, the same |
| `bash`/`shell` with `paramN` | a command line or program | a program by its full `.exe` path with separate arguments, after confirmation, no shell | `command` action, the same |
| `terminal=true` (or omitted) | opens a terminal | `terminal=true` is shown disabled; omitted runs in the background | no such property |
| `refresh` | yes | this plugin only | `refresh` action, `refreshAfter` |
| `alternate`, `key`/`shortcut`, `webview`, `stdin` | SwiftBar or xbar | not supported; suppress the action | no such properties |
| Images (`image`, `templateImage`), SF Symbols (`sfimage`, …) | yes | not supported; ignored | not supported; a fixed set of built-in icons instead |
| SwiftBar `badge` | yes | not supported; ignored | `badge` on titles, as plain text |
| ANSI colours, Markdown, `:emoji:`, symbolize | yes | literal text | literal text |
| Progress, sparkline | no | no | on titles |
| Streaming (`~~~`, `swiftbar.type=streamable`) | SwiftBar | the whole output is rejected | no |
| Shell semantics (variables, `~`, globs, pipes) in commands | through the shell | never | never |
| Environment variables set by the tool (`SWIFTBAR_*`, `XBAR*`) | yes | none | none |
| Plugin variables (`xbar.var`), preferences | xbar, SwiftBar | not supported | not supported |
| Downloading, updating, a plugin catalogue | xbar, SwiftBar | no | no |
| Errors in output | lenient | the line or parameter is dropped, with a diagnostic | the whole output is rejected, with a diagnostic |

**Nested menus in text.** A hyphen prefix counts in pairs, so `---Item` is an item named `-Item` one level down, and a line of an even number of hyphens is no separator. `children` in JSON has no such rules.

## Where output is shown

| | Notification area | Status bar | CLI |
| --- | --- | --- | --- |
| Titles | the first one, in the tooltip | up to 16 per plugin, as text | all |
| Formatting | none | titles: colour, size, installed font | listed |
| Visuals | in words, in tooltips | drawn where there is room, and in words | in words and as data |
| Menu | yes | yes (right-click) | listed |
| Actions | after confirmation | after confirmation | never carried out |

## From text to JSON

There is nothing to gain from converting a plugin that works. These examples show how the same output is written.

A title with formatting, a menu and a refresh:

```text
CPU 24% | color=#86EFAC tooltip="Processor utilization"
---
Processor information
--Average utilization: 24%
---
Refresh now | refresh=true
```

```text
TRAYWISP-JSON/1
{
  "titles": [
    { "text": "CPU 24%", "format": { "color": "#86EFAC", "tooltip": "Processor utilization" } }
  ],
  "items": [
    { "type": "item", "text": "Processor information", "children": [
      { "type": "item", "text": "Average utilization: 24%" }
    ] },
    { "type": "separator" },
    { "type": "item", "text": "Refresh now", "action": { "type": "refresh" } }
  ]
}
```

A light and a dark colour, a title only for the bar, and a link:

```text
3 unread | color=black,white dropdown=false
---
Open inbox | href=https://mail.example.com/ refresh=true
Nothing selected | disabled=true
```

```text
TRAYWISP-JSON/1
{
  "titles": [
    { "text": "3 unread", "format": { "color": { "light": "black", "dark": "white" } }, "showInDropdown": false,
      "visual": { "icon": "notification", "badge": "3" } }
  ],
  "items": [
    { "type": "item", "text": "Open inbox", "action": { "type": "url", "url": "https://mail.example.com/", "refreshAfter": true } },
    { "type": "item", "text": "Nothing selected", "disabled": true }
  ]
}
```

A program. Backslashes are literal in text and doubled in JSON; arguments are a list:

```text
Files
---
Open editor | shell="C:\Program Files\Editor\editor.exe" param1="D:\My Files\notes.txt" param2=""
```

```text
TRAYWISP-JSON/1
{
  "titles": [ { "text": "Files" } ],
  "items": [
    { "type": "item", "text": "Open editor", "action": {
      "type": "command",
      "executable": "C:\\Program Files\\Editor\\editor.exe",
      "arguments": ["D:\\My Files\\notes.txt", ""]
    } }
  ]
}
```

Differences to mind:

- Labels are taken literally in JSON: a trailing space before `|` is gone, `\|` is two characters, and `--` is text.
- What the text format repairs, JSON rejects: an action on an item with a submenu or a disabled item, an unknown property, an invalid colour.
- There is no `terminal` in JSON. Programs run in the background, as with `terminal=false`.
- `"disabled"` and `"checked"` are booleans, sizes and lengths are numbers.

## Compatibility of the marker

Output is JSON only if its first line is exactly `TRAYWISP-JSON/1`. The only text output that changed its meaning with Phase 10 is output whose very first characters are `TRAYWISP-JSON/`; see [json-output-protocol.md](json-output-protocol.md#selecting-the-protocol).
