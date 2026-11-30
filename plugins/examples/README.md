# Example plugins

These scripts show the plugin file format described in [docs/plugin-format.md](../../docs/plugin-format.md).

> `traywisp run` can run these examples once you copy them to your plugin directory, review and approve them, and the interpreter is installed (see the quick start in the [README](../../README.md#quick-start-with-the-cli) and [docs/cli.md](../../docs/cli.md)). The desktop tray host shows them too: one icon per plugin, its title as the tooltip and its menu on right-click (see [docs/desktop-tray.md](../../docs/desktop-tray.md#walkthrough) for a walkthrough). The tray's management window can review and approve them ([docs/plugin-management.md](../../docs/plugin-management.md)); they are ASCII, so it shows them exactly as every interpreter reads them. PowerShell examples are subject to your execution policy, which TrayWisp never changes.

| File | Language | Refresh | Metadata namespace |
| --- | --- | --- | --- |
| `clock.1m.ps1` | PowerShell | every minute | `traywisp` |
| `day-progress.10m.py` | Python | every 10 minutes | `xbar` |
| `cpu.1m.py` | Python | every minute | `xbar` |
| `memory.1m.py` | Python | every minute | `xbar` |
| `battery.5m.py` | Python | every 5 minutes | `xbar` |
| `hello.js` | JavaScript | manual (no interval) | `traywisp` |
| `cpu-json.1m.py` | Python | every minute | `xbar` |
| `memory-json.1m.py` | Python | every minute | `xbar` |
| `battery-json.5m.py` | Python | every 5 minutes | `xbar` |
| `sparkline-json.10m.py` | Python | every 10 minutes | `xbar` |
| `tasks-json.30m.ps1` | PowerShell | every 30 minutes | `traywisp` |

The scripts are harmless. They read the local clock, or the processor, memory or battery state from Windows (`GetSystemTimes`, `GlobalMemoryStatusEx`, `GetSystemPowerStatus` through Python's `ctypes`), and print text. They do not touch files or the network, and they need nothing beyond their interpreter. `cpu.1m.py` takes a second, because it compares two readings. A computer without a battery shows `No battery`. The processor, memory and battery examples run on Windows only.

They suit the [status bar](../../docs/status-bar.md): its document has a [sample layout](../../docs/status-bar.md#settings-file). Adding a plugin to the status bar does not approve it; review and approve it as usual.

The output of the first six follows the SwiftBar/xbar text style: the first line is the title, and lines after `---` are menu items (see [docs/output-protocol.md](../../docs/output-protocol.md)).

## JSON examples

The `-json` examples print the [JSON output protocol](../../docs/json-output-protocol.md): the line `TRAYWISP-JSON/1` and one document, built with the language's own serializer (`json.dumps`, `ConvertTo-Json`). [docs/plugin-authoring.md](../../docs/plugin-authoring.md) explains how to write your own.

| File | Shows | Data |
| --- | --- | --- |
| `cpu-json.1m.py` | an icon, progress, a tooltip, a refresh action | measured, like `cpu.1m.py` |
| `memory-json.1m.py` | an icon and progress | measured, like `memory.1m.py` |
| `battery-json.5m.py` | an icon that follows the state, progress | measured, like `battery.5m.py` |
| `sparkline-json.10m.py` | an icon and a sparkline | **invented for demonstration**, computed from the clock |
| `tasks-json.30m.ps1` | a badge, a nested menu, check marks, a refresh action | **invented for demonstration**, constant |

They are exactly as harmless as the others. Visuals are drawn in the status bar only; everywhere else their values are text.

## Tests


An automated test discovers this directory and checks that every example is found with no diagnostics. Another test parses a recorded sample of each example's output, kept in `tests/TrayWisp.Core.Tests/Output/Fixtures/examples`, and checks that every example has such a fixture. An optional test copies the examples to a temporary plugin root, approves them and runs them through the execution engine with the interpreters installed on the machine; it skips examples whose interpreter is missing or whose PowerShell execution policy forbids scripts.

The clock example prints day and month names in the user's culture, which may be non-ASCII, so it starts with `[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)`, as every PowerShell plugin that prints non-ASCII text must (see [docs/execution-engine.md](../../docs/execution-engine.md#output-encoding)). It computes the ISO 8601 week number itself, because `[System.Globalization.ISOWeek]` is not available in Windows PowerShell 5.1, and it works with both Windows PowerShell 5.1 and PowerShell 7.
