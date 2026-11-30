# Writing plugins

A practical guide to writing a TrayWisp plugin, from an empty file to a title in the status bar. The exact rules are in the reference documents this guide links to.

## Contents

- [What a plugin is](#what-a-plugin-is)
- [1. Create a script](#1-create-a-script)
- [2. Choose a name and a refresh interval](#2-choose-a-name-and-a-refresh-interval)
- [3. Add metadata](#3-add-metadata)
- [4. Print text or JSON](#4-print-text-or-json)
- [5. Validate sample output](#5-validate-sample-output)
- [6. Install the script](#6-install-the-script)
- [7. Review the source](#7-review-the-source)
- [8. Approve the fingerprint](#8-approve-the-fingerprint)
- [9. Enable the plugin](#9-enable-the-plugin)
- [10. Add it to the status bar](#10-add-it-to-the-status-bar)
- [11. Diagnose problems](#11-diagnose-problems)
- [Encoding](#encoding)
- [Building JSON safely](#building-json-safely)
- [Actions](#actions)
- [Visuals](#visuals)
- [Errors](#errors)
- [Scheduling](#scheduling)
- [Limits](#limits)
- [Secrets](#secrets)

## What a plugin is

A plugin is one script that prints text or JSON and exits. TrayWisp runs it, on a schedule or on request, and shows what it printed.

**A plugin runs as you.** It has all of your access to files, the network and other programs. Approving it records that you agree to run exactly that content. It is consent, **not a sandbox**: TrayWisp limits time, output and processes, but not what a script may do. See [security.md](security.md).

## 1. Create a script

TrayWisp runs three languages, with interpreters that are already installed:

| Extension | Interpreter |
| --- | --- |
| `.ps1` | PowerShell 7 if installed, otherwise Windows PowerShell 5.1 |
| `.py` | Python 3 |
| `.js` | Node.js |

`.sh`, `.bat` and `.cmd` files are listed but not run. TrayWisp installs no interpreter; `traywisp doctor` shows which ones it would use, and an explicit path can be configured ([execution-engine.md](execution-engine.md#interpreter-resolution)). A shebang line has no effect.

A plugin runs with its own directory as the working directory, no arguments, closed standard input, a filtered environment and no window.

Start with one of the [examples](../plugins/examples/README.md).

## 2. Choose a name and a refresh interval

`name.interval.extension`, for example `cpu.1m.py`. The interval is a whole number and `ms`, `s`, `m`, `h` or `d`, between 250 ms and 30 days. Without one (`hello.js`), the plugin runs only on request. The complete rules are in [plugin-format.md](plugin-format.md#file-names).

Choose the longest interval that is useful: every run starts an interpreter.

## 3. Add metadata

Optional tags in comments near the top, shown in the management window and the CLI:

```python
# <xbar.title>Processor</xbar.title>
# <xbar.version>v1.0</xbar.version>
# <xbar.author>Your name</xbar.author>
# <xbar.desc>Shows how busy the processors are.</xbar.desc>
```

`traywisp.`, `swiftbar.` and `xbar.` tags are read ([plugin-format.md](plugin-format.md#embedded-metadata)). Metadata is never trusted and grants nothing.

## 4. Print text or JSON

**Text** is the shortest way. The first line is the title, `---` starts the menu, parameters follow `|`:

```python
print("CPU 24% | color=green")
print("---")
print("Refresh now | refresh=true")
```

The format is specified in [output-protocol.md](output-protocol.md).

**JSON** is for output that a program builds: nested menus, values from elsewhere, and [visuals](#visuals). Print the marker as the very first line, then one document:

```python
import json

output = {
    "titles": [{"text": "CPU 24%", "visual": {"icon": "cpu", "progress": 24}}],
    "items": [{"type": "item", "text": "Refresh now", "action": {"type": "refresh"}}],
}
print("TRAYWISP-JSON/1")
print(json.dumps(output))
```

It is specified in [json-output-protocol.md](json-output-protocol.md).

Which one?

| | Text | JSON |
| --- | --- | --- |
| Written by hand, a few lines | easy | more than needed |
| Values with `\|`, quotes or leading hyphens | must be escaped | no problem with a serializer |
| A mistake | the line is dropped or a parameter ignored, with a diagnostic | **the whole output is rejected**, with a diagnostic |
| Icons, progress, badges, sparklines | no | yes, on titles |

Three rules for both:

- **Only output on standard output counts.** Standard error is kept for diagnostics (its last 64 KiB) and is never parsed. Write logs and warnings there, never to standard output: with JSON, a single extra line before the marker makes the output plain text, and one after the document makes it invalid.
- **Print everything, then exit with code 0.** Output is used only when the run ended by itself, with code 0, in time, and was read completely. Whatever a run printed before a timeout, a crash or a nonzero exit code is discarded.
- **Print the whole output every time.** There is no streaming and no partial update.

## 5. Validate sample output

Without installing or approving anything, check what TrayWisp would make of some output:

```powershell
cmd /c "python cpu.1m.py > sample.txt"
cmd /c "traywisp validate-output < sample.txt"
```

(`cmd /c` keeps the program's bytes as they are. PowerShell's own `>` and `|` decode and re-encode what a program prints, see [cli.md](cli.md#validate-output).)

The report names the protocol, and lists titles, entries, visuals, actions as inert data, and diagnostics. `--json` prints the report as JSON; **it does not select the protocol of the input**, which its first line does. An editor can check a JSON document with [the schema](../schemas/plugin-output-v1.schema.json), without the marker line.

**Valid output says nothing about the script**: not that it is safe, not that it is approved, not that its actions will be carried out.

## 6. Install the script

Copy it into the plugin folder yourself: `%LOCALAPPDATA%\TrayWisp\plugins`, or the folder you pass with `--root`. TrayWisp never writes, downloads or updates plugin files. The folder must be an ordinary local folder, and links, hidden and system files are not followed ([plugin-format.md](plugin-format.md)).

A new plugin is *pending approval*: it is listed and never run.

## 7. Review the source

Read what you are about to allow, also when you wrote it: in the management window (**Manage plugins…** → **Review source**, [plugin-management.md](plugin-management.md#source-review)) or with `traywisp inspect -- cpu.1m.py` and an editor.

## 8. Approve the fingerprint

An approval is for the SHA-256 fingerprint of the file's exact content:

```powershell
traywisp inspect -- cpu.1m.py
traywisp approve --sha256 FINGERPRINT -- cpu.1m.py
```

or with **Approve** in the management window, after reading the source there. **Every change of the file ends the approval** and stops the plugin until the new content is approved, so approve after the last edit. There is no automatic approval. See [trust-model.md](trust-model.md).

**Never change the PowerShell execution policy of your account or computer for a plugin.** TrayWisp does not bypass the policy either: where it forbids scripts, PowerShell plugins do not run.

## 9. Enable the plugin

Approved plugins are enabled unless you disabled them in the management window ([plugin-management.md](plugin-management.md#enabling-and-disabling)).

## 10. Add it to the status bar

The notification area shows every plugin by itself. For persistent text, open **Status bar settings…** from the TrayWisp menu and add the plugin to a group ([status-bar.md](status-bar.md#settings-window)). Adding a plugin there approves and enables nothing.

## 11. Diagnose problems

Run it once and read the report:

```powershell
traywisp run --show-stderr -- cpu.1m.py
traywisp logs
```

| Code | Usual cause |
| --- | --- |
| `TW417` | JSON without the marker line, or with something before it; it was shown as text. |
| `TW450` | The first line is not exactly `TRAYWISP-JSON/1` (another version, a trailing space). |
| `TW451` | Not one JSON document: text around it, a log line, a comment, a trailing comma, `NaN`, single quotes, or no document at all. |
| `TW454`–`TW458` | A repeated, unknown, misspelled, missing or mistyped property. Names are case-sensitive; `null` is never accepted, so leave out what you do not have. |
| `TW459`, `TW460` | A visual out of range (also by the smallest amount, like `100.00000000000001`), with two values, or with an unknown icon. |
| `TW461` | Half of a surrogate pair: a string cut in the middle of an emoji. |
| `TW462`, `TW440`–`TW442` | An action that is not allowed where it is, or an unacceptable URL, program or argument. |
| `TW430`–`TW437` | Text parameters: a missing quote, a space around `=`, an unknown name. |
| `TW632` | The script failed: look at its standard error. |
| `TW643` | The output is not valid UTF-8, usually non-ASCII text from PowerShell; see [Encoding](#encoding). |
| `TW644` | The output was rejected as a whole; the output diagnostics say why. |

Codes are explained in [output-protocol.md](output-protocol.md#diagnostics), [json-output-protocol.md](json-output-protocol.md#diagnostics) and [execution-engine.md](execution-engine.md#diagnostics). Line and column refer to the plugin's whole output.

## Encoding

Output must be UTF-8, or UTF-16 with a byte order mark. Invalid bytes fail the run; nothing is guessed or replaced.

- **Python** is started in UTF-8 mode.
- **Node.js** writes UTF-8.
- **PowerShell** (both) writes the console's code page unless told otherwise. Before the *first* output:

  ```powershell
  [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
  ```

  Windows PowerShell reads a script without a byte order mark in the ANSI code page: save a script with non-ASCII text as UTF-8 *with* a byte order mark, or keep it ASCII.

JSON written as ASCII with `\u` escapes (Python's default) avoids the question for the document.

## Building JSON safely

**Use your language's serializer for the whole document.** Never build JSON by concatenating strings: a quote, a backslash or a line break in a value then breaks the document or changes its structure.

```python
import json
print("TRAYWISP-JSON/1")
print(json.dumps({"titles": [{"text": value_from_elsewhere}]}))
```

```javascript
console.log("TRAYWISP-JSON/1");
console.log(JSON.stringify({ titles: [{ text: valueFromElsewhere }] }));
```

```powershell
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$output = [ordered]@{ titles = @([ordered]@{ text = $valueFromElsewhere }) }
Write-Output 'TRAYWISP-JSON/1'
Write-Output (ConvertTo-Json -InputObject $output -Depth 10)
```

- In PowerShell, pass `-Depth` (the default of 2 turns deeper values into strings, which are then rejected), wrap lists in `@( )` so that a single element stays a list, use `-InputObject` rather than the pipeline, and convert values to the type you need (`[string]`, `[int]`).
- In Python, `float('nan')` is written as `NaN`, which is not JSON: pass `allow_nan=False` to find out early.
- **Clamp and round numbers yourself**, for example `round(min(100, max(0, value)), 1)`. Ranges are exact: `-1e-17` or `100.00000000000001`, typical results of floating-point arithmetic, are out of range and reject the whole output, and a number may be at most 32 characters long. A serializer's exponents (`1e-05`) are accepted, except for `length` ([json-output-protocol.md](json-output-protocol.md#numbers)).
- Shorten long values to the [limits](#limits) without cutting a surrogate pair. Python and PowerShell 7 count differently: Python strings have code points, JavaScript and PowerShell strings UTF-16 code units, as TrayWisp does.
- Leave out optional properties instead of writing `null`.
- Empty labels are rejected: `text or "(none)"`.

Values from elsewhere are fine as labels. Be careful with them as URLs, and **do not put them into programs or arguments**: see below.

## Actions

An action is a request. TrayWisp shows it as an entry; when the user clicks it, the exact link, or the exact program and each argument, is shown for confirmation, the plugin's approval is checked again, and only then is it carried out ([output-actions.md](output-actions.md)). Refreshing the plugin itself needs no confirmation.

- Programs are given by a fully qualified path to an `.exe` file, with separate arguments and without a shell. Nothing is split or expanded. Bare names, scripts and `terminal=true` are shown disabled.
- Do not name a shell (`cmd.exe /c …`, `powershell.exe -Command …`) with a value that came from elsewhere in its arguments: the shell would interpret it as commands. Put the logic into the plugin, or pass the value to a program that treats it as data.
- Percent-encode values in URLs with your language's function (`urllib.parse.quote`, `encodeURIComponent`, `[uri]::EscapeDataString`).
- A program has 30 seconds; its output is discarded.
- An action belongs to the output it was printed in. When a newer run replaces it, an old menu entry does nothing.

## Visuals

`"visual"` on a JSON title: an icon, and at most one of progress, badge and sparkline ([json-output-protocol.md](json-output-protocol.md#visuals)).

- They are drawn **only in the status bar, and only where there is room**: in a narrow bar, decorations go before they cost any label its room. The tray, menus, the CLI and assistive technology get the value in words.
- So put everything that matters into `text`: `CPU 24%` with a progress of 24, not `CPU`.
- Colours follow the label (`format.color`), which must contrast with the bar.
- A sparkline is complete each time, on a scale from 0 to 100: keep your own samples if you need history.

## Errors

- If there is nothing to show, print a valid, empty or short output (`{}` after the marker, or nothing) and exit with 0.
- If something failed, exit with another code and write the reason to standard error. The previous output is withdrawn, the plugin is shown as failed, and it is retried with increasing delays.
- Do not print a half-built document and then fail: build everything first, then print.

## Scheduling

Runs of one plugin never overlap; the next one starts an interval after the previous one ended. A few plugins run at the same time, others wait. A failing plugin is retried after 5 to 60 seconds, or its interval if that is longer. A changed, revoked, disabled or removed plugin is stopped and its output withdrawn. See [scheduling.md](scheduling.md#scheduling-policy).

A run has 30 seconds by default. Programs a plugin starts are ended with it: do not start background processes.

## Limits

1 MiB of standard output, 262,144 characters, 64 titles, 2,048 entries, eight submenu levels, 4,096 characters per value, 32 arguments; the complete lists are in [output-protocol.md](output-protocol.md#limits) and [json-output-protocol.md](json-output-protocol.md#limits). The bar shows 16 titles per plugin, a menu 100 entries per level. All published output together may take 32 MiB (an estimate that includes visuals); what does not fit is not published (`TW731`).

## Secrets

- A plugin file is reviewed, fingerprinted and possibly shared: keep tokens out of it. Read them from a place you protect (Windows Credential Manager, a file only you can read).
- Anything printed is shown on screen, and arguments of actions are shown in confirmations. Do not print secrets, and do not pass them as arguments: other processes can read command lines.
- Standard error is shown by `traywisp run --show-stderr`. The run history stores codes and numbers only, never output.
- A URL with a token in its query ends up in the browser's history.
