# Status bar

This document specifies TrayWisp's optional status bar, introduced in Phase 9: a floating desktop bar that shows the titles of your plugins as persistent text, its settings, windows, layout, interactions, storage, shutdown and limitations.

**Status (Phase 9; [visuals](#visuals) in Phase 10).** Implemented in `src/TrayWisp.Core/StatusBar` (models and pure policies), `src/TrayWisp.Runtime/StatusBar` (the settings store) and `src/TrayWisp.Desktop` (`StatusBar`, `Native`, `Ui`). Phase 10's part is awaiting review. Everything that depends on a real desktop (several monitors, mixed scaling, fullscreen applications, Explorer restarts, activation, the look of the bar) has **not** been verified manually; see [Verification status](#verification-status).

**The bar is a presentation, not a permission.** It shows what the tray's one scheduler publishes and passes clicks to the tray's one action coordinator. It runs, approves, enables and refreshes nothing, and nothing in its settings is an authorization. Approval remains consent, not sandboxing ([security.md](security.md#trust-model)).

## Contents

- [Enabling and disabling](#enabling-and-disabling)
- [A floating window, not an app bar](#a-floating-window-not-an-app-bar)
- [Monitors](#monitors)
- [DPI](#dpi)
- [Placement](#placement)
- [Fullscreen and z-order](#fullscreen-and-z-order)
- [Widgets](#widgets)
- [Layout and overflow](#layout-and-overflow)
- [Appearance](#appearance)
- [Plugin formatting](#plugin-formatting)
- [Visuals](#visuals)
- [Clicks and menus](#clicks-and-menus)
- [Trust and authorization](#trust-and-authorization)
- [Settings window](#settings-window)
- [Settings file](#settings-file)
- [Concurrent edits](#concurrent-edits)
- [Failure recovery](#failure-recovery)
- [Window ownership](#window-ownership)
- [Menu ownership](#menu-ownership)
- [Explorer restarts](#explorer-restarts)
- [Shutdown](#shutdown)
- [Accessibility](#accessibility)
- [Diagnostics](#diagnostics)
- [Limits](#limits)
- [Verification status](#verification-status)
- [Limitations](#limitations)

## Enabling and disabling

- **Off by default, also after an upgrade.** Without saved settings the bar is disabled: no window, no monitor enumeration, no display notifications, no observation of the foreground window, no timer. Nothing about the desktop changes.
- **On:** choose **Show status bar** in the TrayWisp menu. The first time (no widgets yet) this also opens the settings window, where you add plugins from a list; no identity is typed. Or open **Status bar settings…** in the TrayWisp menu, **Status bar…** in the management window, or TrayWisp's own control on the bar.
- **Off:** **Hide status bar** in the same menus, or *Show the status bar* in the settings window.
- Showing and hiding are saved settings; they apply at once, without a restart, and after the next start.
- A disabled bar disables no plugin and revokes no approval. Closing a bar window never ends TrayWisp.

## A floating window, not an app bar

The bar is a **floating** window at the top or bottom edge of a monitor's *work area* (so it lies above or below the taskbar, never on it). It is borderless, has no taskbar button, is not in Alt+Tab, and reserves no screen space.

**Reserving screen space (an app bar, `SHAppBarMessage`) is deliberately deferred.** A reserved area is state in Explorer that outlives mistakes: a missed `ABM_REMOVE`, a failed renegotiation after a display change or an Explorer restart leaves a hole on the user's desktop. Its correctness depends on shell behaviour that cannot be verified by automated tests without registering real app bars, and this phase allows neither that nor manual testing. So the settings have one mode, `"floating"`; there is no hidden or nonfunctional option, no app bar message is ever sent, and the work area is only read (`GetMonitorInfo`), never changed (`SystemParametersInfo` is not called). No other window is moved or resized.

The default edge is the **bottom**: a bar on top that does not reserve space would cover the title bars and buttons of maximized windows.

## Monitors

| Mode | Shows the bar on |
| --- | --- |
| `primary` | The primary monitor, following changes. |
| `selected` | Exactly the monitor with the saved identity. |
| `all` | Every monitor, at most 8. |

- **Identity.** The display's device interface name (`EnumDisplayDevices` with `EDD_GET_DEVICE_INTERFACE_NAME`, for example `\\?\DISPLAY#DEL4123#…`), or the display device name (`\\.\DISPLAY1`) where Windows reports none. Friendly names are only displayed; monitor handles are never stored. Windows does **not** guarantee that the identity survives another port, adapter, driver or dock; then the saved monitor counts as not connected.
- **Never substituted.** A selected monitor that is not connected shows no bar, with a status and a diagnostic; its setting is kept, and the bar returns with the monitor. When several monitors report the selected identity, none is guessed.
- **Order and limits.** The primary monitor first, then by left edge, top edge, device name and identity. At most 32 monitors are observed and at most 8 show a bar; more are reported (`TW1011`).
- **One layout** per plugin folder is shared by all monitors. Layouts per monitor are deferred.
- **Changes** (hot-plugging, resolution, orientation, scaling, primary monitor, taskbar) are followed by events: `WM_DISPLAYCHANGE` and `WM_SETTINGCHANGE` (work area) of one hidden window, the bars' own DPI changes, and `TaskbarCreated`. They are collected for 250 ms and cause one enumeration. Nothing is polled. Windows that stay are kept and moved only when their frame changed.

## DPI

- `TrayWisp.Desktop.exe` declares **per-monitor DPI awareness, version 2** (with per-monitor as fallback) in `app.manifest`, and nothing else beyond the defaults (`asInvoker`, no UI access). It applies to the whole process: WPF scales every window for its monitor; the tray menus are Windows Forms' own. The host checks its awareness at run time and reports `TW1013` if it is missing.
- **Two coordinate systems, one conversion.** Monitor rectangles, work areas and window frames are physical pixels (negative coordinates included). The settings are whole device-independent units. `StatusBarGeometry.Place` converts height and margin to pixels once, rounding halves away from zero, with the monitor's effective DPI (`GetDpiForMonitor`); the window is placed with `SetWindowPos`. WPF lays out its content in device-independent units of that window; nothing is scaled twice.

## Placement

**A bar is visible only at the frame it was given.** `StatusBarController.Place` moves the window (`SetWindowPos`) and reads its frame back (`GetWindowRect`); only equality counts, and a frame that cannot be read counts as a failure.

- **Bounded.** A window is placed at most **3 times** at one frame. The count starts again when the frame, the monitors or the settings change, and when a bar that was at its place returns after a fullscreen application; not because of the window's own messages.
- **Before and after showing.** The frame is checked before the window is shown and, because showing can move a window to another DPI and Windows then resizes it, again right after, on the same turn of the UI thread. A window that is not at its frame then is put back or hidden.
- **Later.** `WM_DPICHANGED` (handled by WPF, which resizes the window), `WM_MOVE` and `WM_SIZE` that TrayWisp did not cause are followed by a check within 250 ms. Until then, if the window is known to be elsewhere, its input and menu commands are ignored.
- **When it fails:** the window is kept, owned and **hidden**, its menu is closed, and it takes no input; `TW1021` once, and the status says "kept hidden because their position could not be established". It is not closed and created again, so nothing can loop. If it cannot even be hidden, it is closed like any other failing window. Other monitors are not affected, and fullscreen detection goes on (it shows no bar without a place).
- **Recovery:** a change of the displays (or Explorer's restart), or saving or reloading the settings, tries again, up to the same bound. Likewise, a window that could not be created, placed (an error), filled or shown is created again only then, not because another bar's window sent a message.
- **Too small:** below **20 x 20 units** of work area (rounded up to pixels), there is no window at all, rather than a meaningless one of a few pixels: TrayWisp's own control needs 16 x 16 units, inside a border of one unit and with room for rounding. The margin is given up first, then the height is reduced to what there is. The bar returns when the work area is large enough. The TrayWisp icon's menu is never affected. `TW1021`.

## Fullscreen and z-order

- **Keep above other windows** (default on): the bar is a topmost window. It covers the edge of maximized windows; that is the price of not reserving space. Off: an ordinary window that others may cover; nothing is observed then.
- While a topmost bar exists, the **foreground window's geometry** is looked at once per second: its rectangle, whether it is visible, maximized with a frame, the shell's (by window class), or TrayWisp's own. No hooks, no titles, no process names, no screenshots, no history.
- A bar hides on a monitor while the foreground window covers **that whole monitor** and is neither an ordinary maximized window (with a caption or sizing frame) nor the desktop or taskbar. Bars on other monitors stay. It returns, without activation, when another window is in the foreground. The bar is not shown first when it appears on a monitor with a fullscreen application.
- An unknown foreground window and TrayWisp's own windows and menus change nothing: each bar keeps its state.
- **Limits.** Up to one second passes. A fullscreen application that is not in the foreground does not count. Exclusive fullscreen, borderless fullscreen and full-screen shell surfaces (Start, Task View) are recognized only by their rectangle; some shell surfaces hide the bar while they are open. A fullscreen window that keeps a frame and the maximized state looks like a maximized window, and the bar stays above it. Fullscreen detection cannot be complete, and none of this was verified on a desktop. The secure desktop and other sessions are never covered.

## Widgets

A widget is a plugin identity in a group. It shows the titles of the output **the scheduler publishes now**; the bar keeps no output of its own.

- **Titles** are shown side by side, in output order: at most 16 per widget and 128 per bar (over left, center and right, in this order). There is no rotation. Titles beyond the limits are counted in the tooltip and reported once (`TW1030`); menus are not affected.
- **No titles** (or none within the limits): a placeholder `identity: no title`, which opens the menu.
- **Nothing published**: a placeholder in italics with the identity and a fixed text: `not found`, `approval required`, `disabled`, `checking approval`, `running`, `no output yet`, `last run failed`, `blocked: cleanup unconfirmed`, `unsupported language`, `unavailable`, `TrayWisp is not running plugins`, `TrayWisp halted`. Placeholders have no action; a click opens the menu.
- Output disappears from the bar exactly when the scheduler withdraws it: revocation, changed content, disabling, an incomplete scan, an unavailable folder, a failed run, an unconfirmed cleanup, a fault, or shutdown. The same snapshot update removes the old text and its action bindings.
- A configured plugin that does not exist keeps its place. When it returns, the scheduler's approval and enablement checks apply as always.
- Widgets are not refreshed by the bar, and several monitors show the same output of the same run: nothing runs per widget or per monitor.

## Layout and overflow

`[TrayWisp] left … center … right [»]`

- TrayWisp's own control (a purple diamond in an outlined capsule) is always at the left end. Plugin content never gets that capsule or glyph.
- **Narrow bars.** Its natural width is about 28 units. In a narrower bar, first the horizontal padding is given up (evenly at both ends), then the control shrinks, down to 16 units, with its whole glyph; in a low bar, the space above and below it is given up. If it cannot have 16 x 16 units, **nothing** is shown and everything counts as collapsed: plugin content is never shown without it. (A bar that small is not created, see [Placement](#placement).)
- The left group follows it, the right group ends at the right end, and the center group is centered **in the bar**, moving only as far as a neighbour requires.
- Each widget gets its natural width, at most 360 units. If not everything fits, the widest widgets are trimmed first, evenly, to no less than 48 units (or their natural width). Text is trimmed with an ellipsis.
- If that is not enough, widgets are collapsed into the overflow control: the center group from its end, then the left group from its end, then the right group from its start, so its last widget (a clock, typically) stays longest. The overflow menu lists every collapsed widget by its identity; choosing one opens its menu. Titles' own actions are not reachable from there unless the title is shown in the menu.
- Within a widget, the widest titles are trimmed first (to 20 units), and titles that do not fit are hidden from the end; right-click for the menu.
- If there is no room for the overflow control either, the collapsed widgets are reachable through the icons' menus only.
- A control that is not shown has no place and takes no input: not from the mouse, and not through assistive technology, which can still name it. Nothing overlaps or leaves the bar at any width or height; every control is clipped to its place.
- The arrangement is a pure function of natural widths (`StatusBarLayoutPolicy`), which do not depend on it, so layout settles in one pass. The padding is part of it, applied by the panel; nothing is scaled a second time.

## Appearance

Whole numbers in device-independent units (1/96 inch), validated exactly:

| Setting | Range | Default |
| --- | --- | --- |
| Theme | system, light, dark | system (the app mode) |
| Background and text colour | both `#RRGGBB` with a contrast of at least 4.5:1, or neither | the theme's |
| Font family | an installed family | Segoe UI |
| Font size | 10–24 | 13 |
| Height | 24–80, at least 1.4 × the font size | 36 |
| Horizontal padding | 0–32 | 10 |
| Widget spacing | 0–32 | 8 |
| Corner radius | 0–20, at most half of the height | 8 |
| Margin (distance from the edges) | 0–32 | 6 |
| Background opacity | 50–100 % | 95 % |
| Lines between widgets | on, off | on |

- Only the **background** is transparent (the window is layered, so its text is smoothed in grey levels, not with ClearType). Confirmations are separate, opaque windows.
- **High contrast** takes precedence over every colour and the transparency; the system's colours are used as they are.
- **Contrast.** The threshold (WCAG's ratio for ordinary text, 4.5:1) applies to the two **nominal** colours: configured text on the configured background, a plugin's colour on the bar's background, and TrayWisp's own muted and accent colours, which fall back to the text colour. It is no promise about the screen: a transparent background is mixed with whatever is behind it, hovering and pressing change the background, and fonts are smoothed.
- A font that is not (or no longer) installed is replaced by Segoe UI. No font files, images, markup or other resources are loaded.

## Plugin formatting

| Output parameter | In the bar |
| --- | --- |
| `trim`, `length` | As in menus (`MenuItem.ToDisplayText`), grapheme-safe; then at most 200 UTF-16 units. |
| `color` | Used where its nominal contrast with the bar's background is at least 4.5:1 (the dark or light value, by that background); never in high contrast. Otherwise ignored, and the bar's own text colour is used. |
| `size` | Points, limited to 10–24 units and to what fits the height. |
| `font` | Used only if it is exactly the name of an installed family (ignoring case). Never interpreted as a path, URI, fragment or list. Otherwise ignored. |
| `tooltip` | Below the identity, at most 256 UTF-16 units in total. |
| `disabled` | Muted; never activates anything. |
| `dropdown=false` | The title is in the bar, not in the menu. |
| `href`, `shell`, `refresh` | The title's action, see below. |

Ignored hints are reported once (`TW1031`). Text goes through the tray's display policy ([desktop-tray.md](desktop-tray.md#untrusted-text)): control, reordering and invisible characters are shown as escapes, and everything is plain text. A hint never becomes an instruction to run anything. This is not complete SwiftBar or xbar compatibility: there is no rotation, no images, no ANSI and no Markdown.

## Visuals

A title of the JSON protocol can have a visual ([json-output-protocol.md](json-output-protocol.md#visuals)): a built-in icon before its label, and after it a progress indicator, a badge or a sparkline.

| Decoration | Drawing |
| --- | --- |
| Icon | 14 x 14 units, from one of 14 fixed shapes |
| Progress | an outline of 40 x 6 units with the filled part; 0 and 100 % differ in every theme |
| Badge | filled, 14 units high, at most 72 wide, the text trimmed with an ellipsis |
| Sparkline | one line in 48 x 14 units, on a scale from 0 to 100 whatever the samples are; equal samples are a level line |

- **Colour.** Everything is drawn in the label's own colour (plain, hinted or muted), which has a nominal contrast of at least 4.5:1 with the bar; a badge's text has the bar's background colour. High contrast uses the system's colours and no hints. TrayWisp's accent colour, glyph and outlined shape are never used.
- **Labels come first.** Decorations get only the width that no label needs. In order: everything, if it fits; otherwise every label's natural width, then as many icons as fit, then as many of the other decorations as fit, each from the first widget (or title) on; otherwise no decoration at all, and the labels are trimmed, hidden and collapsed exactly as if nobody had a visual ([Layout and overflow](#layout-and-overflow)). Where the bar is lower than 14 units inside, there are none.
- **What that guarantees.** Compared with the same titles without visuals, in the same bar: no label gets less width, no label is trimmed that would be whole, and no title or widget is hidden or collapsed that would be shown. A label that is itself trimmed has no decoration. It does **not** mean that nothing is trimmed wherever something is decorated: a widget never gets more than 360 units, with or without visuals, so a title (or the titles of one widget together) that needs more is trimmed even in a bar with room to spare, and other widgets are decorated beside it. A visual does not change that limit: decorations that would take a widget beyond it are left out.
- **Rounding.** Widths are rounded to device pixels, and a decoration is kept when that leaves it up to half a unit short. The half unit is that widget's (or title's) own spare room, never a neighbour's, and the widths never add up to more than there is.
- **One target.** A title with a visual is one segment with one action, as before. Its decorations are one drawing without elements, they take no input of their own, and they stay inside the segment's place. A segment has one element more than without Phase 10, whatever it shows; 64 samples are one line.
- **Updates.** Elements are kept. A new value redraws the segment's drawing without a layout as long as the icon and the value each take the same width as before. When either is added, removed or takes another width (another kind of value, another badge, font or scaling), the whole bar is laid out again, also when both together are as wide as before; until then the segment draws no decoration, so that nothing is seen in an old place or over a label. **The binding is replaced with every publication**, whether or not anything looks different. Withdrawn output takes its drawing away at once, before any layout. There is no animation and no history.
- **In words.** The tooltip (below the identity) has the value, and the accessible name has the whole visual: `CPU 24% (icon cpu, progress 24%). Widget of plugin cpu.1m.py: Up to date`.
- **Nothing is loaded.** Icons are geometry in the program. No image, font file, address, SVG or markup of a plugin is ever used.

## Clicks and menus

| | |
| --- | --- |
| Left-click a title with an action | Activates exactly that action (with the usual confirmation). |
| Left-click anything else of a widget | Opens the plugin's menu. |
| Right-click a widget | Opens the plugin's menu. |
| TrayWisp's control | Opens the TrayWisp menu (management, status bar settings, exit, …). |
| Overflow control | Lists the collapsed widgets. |

- The action is the one of the title that was **pressed**: when newer output with the same text is shown before the button is released, the old action is refused as stale (`TW920`); the new one is never taken in its place.
- Menus are the tray's models (`TrayPresenter.PluginMenu`, `HostMenu`) in native WPF menus: same nesting, separators, disabled and checked state, tooltips, limits (512 entries, 100 per level) and provenance. Labels are text blocks, so `_` and `&` are literal. TrayWisp's entries have its glyph; plugin entries never do.
- At most **one** bar menu is open over all monitors ([Menu ownership](#menu-ownership)). It closes when its output is withdrawn or published under another approval, when its plugin is removed, when its bar hides or goes, and when settings are applied. A newer run under the same approval leaves it open (a plugin may run every second); its entries are then refused as stale.
- Opening a menu is the one moment at which the bar takes the keyboard: the menu (not the bar) is brought to the foreground, so it can be navigated and closes when you click elsewhere. Windows may refuse.

## Trust and authorization

- The bar is created on the tray host's scheduler, snapshot observer and `ActionCoordinator`. There is no second scheduler, observer, watcher, trust service, execution path or coordinator, and no trust state in the bar.
- A title's action is an `OutputActionBinding` created from the exact `MenuItem` of the exact `PublishedPluginOutput` in the snapshot that is shown. Every update replaces the bindings, also when the visible text is identical.
- The coordinator and the scheduler check it as for the tray ([output-actions.md](output-actions.md)): identity, approval generation, run, lifecycle revision, membership, a fresh trust check, confirmation, URL and program policy, execution capacity, per-plugin exclusivity, cleanup blocks and follow-up refreshes.
- **One external action at a time** over tray and bars together.
- Adding a widget approves and enables nothing; removing one disables, revokes and deletes nothing.

## Settings window

One window (opened again, it comes to the front) with a **draft**: *General* (on or off, edge, above other windows, monitors), *Layout* (available plugins, three groups, add, remove, up, down, move between groups; no drag and drop needed), *Appearance*, and a preview.

- Editing changes only the draft. **Save** stores it and applies it only after it was stored. **Discard changes** goes back to the stored settings; closing the window discards the draft. **Reset to defaults** resets the draft's position, monitors and appearance (not the widgets) and saves nothing. **Reload** reads the stored settings again and discards the draft.
- Invalid values are explained and cannot be saved. While settings are being saved or read, nothing can be edited.
- A widget whose plugin does not exist is marked *Not found in the plugin folder now* and stays until you remove it. A saved monitor that is not connected stays selectable.
- The **preview** draws fictional text (`Sample 1`, …) with the bar's own elements in the draft's layout and look. It runs nothing, opens nothing, creates no bar window and takes no input.
- Showing or hiding the bar from the tray menu while the window has unsaved changes keeps them.
- Saved and shown are reported separately: after a save the window says what the bar actually does, for example that the selected monitor is not connected.

## Settings file

`%LOCALAPPDATA%\TrayWisp\settings\status-bar.json` (`DATA\settings\status-bar.json` with `--data-dir DATA`), next to the plugin preferences, with its own lock file `status-bar.json.lock`. Namespace `TrayWisp.Runtime.StatusBar`: `StatusBarStore.Read(root)`, `Save(root, configuration, expectedRevision)`, `StatusBarRevision`, results with statuses and one `StorageDiagnostic`.

```json
{
  "schemaVersion": 1,
  "bars": [
    {
      "root": "C:\\Users\\you\\AppData\\Local\\TrayWisp\\plugins",
      "enabled": true,
      "position": "bottom",
      "mode": "floating",
      "alwaysOnTop": true,
      "monitors": { "mode": "primary" },
      "appearance": {
        "theme": "dark",
        "backgroundColor": null,
        "foregroundColor": null,
        "fontFamily": "Segoe UI",
        "fontSize": 13,
        "height": 36,
        "horizontalPadding": 10,
        "widgetSpacing": 8,
        "cornerRadius": 8,
        "margin": 6,
        "backgroundOpacityPercent": 95,
        "separators": true
      },
      "layout": {
        "left": ["cpu.1m.py", "memory.1m.py"],
        "center": ["clock.1m.ps1"],
        "right": ["battery.5m.py"]
      }
    }
  ]
}
```

This is also a sample layout for the [example plugins](../plugins/examples/README.md). Configuring a widget does not authorize its plugin.

- **Root scoping.** One entry per plugin folder (`PluginRoot`, compared ignoring case). A layout never applies to another folder, and saving one entry keeps the others as they are stored.
- **Exactly these properties**, each once, in any order. `monitors` is `{"mode":"primary"}`, `{"mode":"all"}` or `{"mode":"selected","id":"…"}`. Numbers are plain digits (no sign, fraction, exponent, leading zero, `NaN`). Identities are normalized `PluginId`s that discovery can produce, at most 64 in total, each once (ignoring case). The same rules as for the settings window apply (`StatusBarConfiguration.Validate`).
- **All or nothing.** Invalid UTF-8, unpaired surrogates, comments, trailing commas, unknown or duplicate properties, invalid values: the whole file is corrupt (`TW841`). Another version is unsupported (`TW842`). Nothing is ever repaired, replaced, cleared or backed up automatically.
- **Bounds.** 256 KiB actually read or written, 16 plugin folders, 8 levels, collections bounded while reading.
- **Defensive checks.** Before its settings are read, the whole file is checked to be valid UTF-8; the number of widgets is limited while the lists are read, before a layout exists; and the settings directory, which is held open, is validated once more, through its handle and by its path, between writing the temporary file and renaming it. Later checks would refuse most of the same inputs (the JSON parser invalid UTF-8, `Validate` too many widgets), and while the directory is held, Windows normally prevents its replacement. They stay: they bound the work and the race before the later step, and do not depend on it.
- **Writing** is deterministic: the directory chain and files are validated as for the preferences (no links, aliases, hard links, case-sensitive directories, offline or remote entries), the lock is exclusive between processes (5 s), and the file is replaced by renaming a flushed temporary file in the same directory.
- **Never stored:** source, output, labels, fingerprints, approvals, generations, URLs, arguments, environment values, credentials. `plugins.json` and `approvals.json` are not touched.
- The settings folder must not overlap the plugin folder.

## Concurrent edits

`Read` returns a `StatusBarRevision`: the SHA-256 of the entry's canonical form (or *none*). `Save` reads the file again under the lock and refuses with `Conflict` (`TW848`) unless the root's stored entry still is that revision; nothing is written then. Two sessions editing the same folder therefore never overwrite each other silently: the second one is told, keeps its draft, and can reload. Reformatting the file, or changing another folder's entry, is no conflict. If the file already says exactly what is saved, that is success.

## Failure recovery

| Condition | What happens |
| --- | --- |
| No file, or no entry | Disabled bar, defaults. |
| Corrupt, unsupported, unsafe, locked or unreadable file | No bar, no desktop change; tray and scheduler run; `TW1000`, a notification, a banner in both windows. Correct the file, then **Reload**. Saving is not possible meanwhile. |
| Save fails | The bar stays as it is; the draft is kept; the reason is said. |
| Saved, but a window cannot be shown | Both are said. The bar does not claim to be active. |
| A window cannot be created, placed, filled or shown | It is closed, reported once per monitor (`TW1020`), and tried again when displays or settings change. Other monitors are not affected. |
| A window cannot be updated | It is closed rather than left showing output that may have been withdrawn. |
| A window does not take or keep its frame | It is kept hidden and inert ([Placement](#placement), `TW1021`). |
| A menu cannot be closed | It is inert and stays owned; no other bar menu opens ([Menu ownership](#menu-ownership), `TW1025`). |
| Monitors cannot be enumerated | Windows stay as they are (`TW1012`). |
| Display changes cannot be followed | The bar is shown; `TW1012`. Saving the settings tries again. |

## Window ownership

- One controller owns every bar window, by monitor key. A window is owned until it has **ended** (its `Closed` event, or `Close` returned); one that cannot be closed is made inert first (no content, no input), keeps its place, counts against the 8 windows, and is closed by the next reconciliation, at shutdown and by the host's disposal. Its monitor gets no second window meanwhile.
- A partly created window is closed or owned like any other. Repeated enabling and disabling leaves no window, handler, hook, timer or listener behind.
- A window closed by something else is not replaced until the displays or settings change.
- Every handler of a window is removed when it ends; its message hook goes with it. The bar has one message hook (`WM_MOUSEACTIVATE`, so that clicks do not activate it) and the platform one hidden listener window.

## Menu ownership

A menu is one object in the controller (`BarMenuSession`), from its opening until the next menu or until TrayWisp closes it. Its callbacks carry that object, so a late callback can only ever concern its own menu. There is one such object at most; there is no list of earlier menus.

| State | Native menu | Its commands |
| --- | --- | --- |
| Open | exists | count |
| Closed by the user | has ended | one that is still under way counts, once |
| Used (a command was delivered) | ends | do not count |
| Closed by TrayWisp | has ended | do not count |
| Unresolved (its opening or closing failed) | may exist | do not count |

- **Legitimate clicks.** WPF hides a menu, raises the click, and raises `Closed` when it later destroys the menu's window; something else ending the menu can put `Closed` first. A menu the *user* closed therefore keeps delivering its click, in either order, whether or not anything is still visible.
- **Obsolete callbacks.** A menu *TrayWisp* closes is inert from that moment, also for a click that is already queued: because its output was withdrawn, settings were saved or read, another menu or a title was used, its bar was hidden, misplaced, retired or closed, or TrayWisp stops. A command counts only for the current menu, and only while its bar is in use, visible and at its frame. The window's own menu object refuses as well; neither relies on the other.
- **What counts is still checked.** A plugin's entry is its exact `OutputActionBinding`, with the fresh checks of every action; nothing is rebound to newer output. Choosing a widget in the overflow menu closes that menu and opens the plugin's.
- **Failed closing.** The menu stays owned until its closing is confirmed: by the popup's own native window, not by a property. Until then **no other bar menu opens**, on any monitor (`TW1025`, once per menu); titles with an action and all icons' menus work. Closing is tried again after a second, at most 5 times, and besides by every reconciliation, by the next menu that is asked for, and at shutdown; a second attempt destroys the popup's window if hiding it did not work. A new snapshot is no reason to try.
- **Failed opening.** What was created of the menu is closed at once, or is unresolved as above (`TW1023`, and `TW1025`).
- A bar window can end before its menu does; the menu then stays owned on its own.

## Explorer restarts

The tray's existing `TaskbarCreated` listener triggers a reconciliation: live windows are kept, and their frames checked against the new work area. Nothing is registered with Explorer, so nothing has to be restored or removed; `NotifyIcon` recovery is unchanged. No plugin runs, and stale menus stay stale. Whether the bars stay above a restarted taskbar has not been verified.

## Shutdown

Part of the host's one coordinated shutdown ([desktop-tray.md](desktop-tray.md#shutdown)):

1. Nothing new is accepted; the store operation in progress is cancelled, timers stop, and every bar is made inert (before the scheduler is stopped, and whatever fails does not prevent that).
2. After the cancellation of actions and the scheduler: display notifications are stopped, bar windows, the menu and the settings window closed, each step on its own (`TW983` names the ones that failed). A menu that may still exist is a failed step, so the shutdown is then not complete, also when its window has ended.
3. A save that is still running is awaited within the host's deadline. If it has not ended, shutdown says so (`TW1040`, a message box, exit code 9); whether it was saved is not known. A save that ends later reports what it committed and applies nothing.
4. What could not be closed stays owned and is tried again by the host's disposal.

Late notifications, ticks, clicks, menu commands and saves after shutdown began do nothing. A process that is killed or crashes is cleaned up by Windows, which destroys its windows; since the bar reserves nothing, no desktop state remains.

## Accessibility

- The bar itself is never activated, so it cannot be tabbed into. **Everything it offers is reachable by keyboard** through the TrayWisp icon's menu, the plugins' icon menus, the management window and the settings window. Its controls have automation names (text, identity, status) and can be invoked by assistive technology.
- States are text, not colour alone. High contrast uses the system's colours and a border. Configured colours need a nominal contrast of 4.5:1; plugin colours below that are not used ([Appearance](#appearance)). With a transparent background, the contrast on the screen depends on what is behind the bar.
- The settings window has labels, accessible names, visible focus, keyboard-only editing and live regions for results. Opened menus take the keyboard.
- Confirmations are the tray's own, with Cancel as the default.

Not tested with a screen reader or on a desktop; no conformance is claimed.

## Diagnostics

Host diagnostics `TW1000`–`TW1049`, in memory only, fixed text without titles, identities of other things, URLs, arguments or exception messages. A lasting condition is reported when it begins, not with every snapshot. The latest are in *About and status* and the management window's *Diagnostics*; the bar's state is in both.

| Code | Meaning |
| --- | --- |
| `TW1000` | The settings cannot be read; no bar is shown. |
| `TW1001` | The settings were saved (and what is shown). |
| `TW1002` | The settings were not saved. |
| `TW1003` | Not saved: they were changed elsewhere meanwhile. |
| `TW1004` | The settings were read again. |
| `TW1005` | A request was refused (invalid settings, another operation in progress, settings unknown). |
| `TW1006` | Saving or reading failed unexpectedly. |
| `TW1010` | The selected monitor is not connected or ambiguous, or there is no usable monitor. |
| `TW1011` | More monitors than can be shown or observed. |
| `TW1012` | Monitors could not be enumerated, or display notifications started or stopped. |
| `TW1013` | The process is not per-monitor DPI aware. |
| `TW1014` | The foreground window cannot be observed. |
| `TW1020` | A bar window could not be created, updated, shown or hidden. |
| `TW1021` | A monitor is too small for a bar, or a bar did not take or keep its position and is hidden. |
| `TW1022` | A bar window could not be closed (inert and owned; tried again). |
| `TW1023` | A bar menu could not be opened. |
| `TW1024` | The settings window could not be shown. |
| `TW1025` | A bar menu could not be closed (inert and owned; no other one opens; tried again). |
| `TW1030` | Titles are not shown because of the limits. |
| `TW1031` | Formatting hints are not applied. |
| `TW1040` | A settings operation had not ended at the shutdown deadline. |

The store's own codes are `TW840`–`TW849` ([diagnostics.md](diagnostics.md#diagnostic-codes)).

## Limits

| Limit | Value |
| --- | --- |
| Bar windows / observed monitors | 8 / 32 |
| Widgets | 64 over all groups, each identity once |
| Titles | 16 per widget, 128 per bar |
| Label / tooltip | 200 / 256 UTF-16 units |
| Visual of a title | 1 icon, and 1 progress, badge (24 UTF-16 units, 72 units wide) or sparkline (64 samples) |
| Open bar menus | 1 over all monitors (512 entries, 100 per level) |
| Settings windows, settings operations | 1 each |
| Settings file | 256 KiB, 16 plugin folders |
| Monitor identity / font name | 512 / 64 characters |
| Selectable fonts | 4,096 |
| Display notifications | one enumeration per 250 ms |
| Foreground observation | one per second, only with a bar that stays on top |
| Placements at one frame | 3 |
| Smallest bar / host control | 20 x 20 / 16 x 16 units |
| Repeated closing of a menu by itself | 5 times, a second apart |

## Verification status

| Behaviour | How it is verified |
| --- | --- |
| Validation, layout, overflow, monitor selection, geometry at 100–200 % with mixed DPI and negative coordinates, fullscreen rule | Automated, pure policies with exact values. |
| Settings file: strictness, bounds, root scopes, conflicts, locks, atomic replacement, path safety, cancellation | Automated, with real files. |
| Publication, withdrawal, provenance, same text with other actions, limits, formatting | Automated, with the scheduler's deterministic fakes. |
| Windows, monitors, hot-plugging, DPI changes, frames that are not kept, fullscreen, failures at every step, ownership of windows and menus, shutdown, late callbacks | Automated, **simulated**: fake windows, menus, monitors, foreground and clock. |
| Actions, menus, stale clicks, one action over tray and bars, conflicts, settings window logic | Automated, with fakes. |
| WPF elements, natural widths, trimming, places and hit regions from 1 to 1920 units wide and 1 to 80 high, with and without visuals, what is drawn for each visual and in which colours, the order of menu events, the settings window, the bar window's styles, frame and messages | Automated on STA threads, **offscreen**: laid out or created hidden, never shown; menus without a popup. |
| Reading the machine's monitors and foreground window | Automated, read-only. |
| The look on a desktop (also of icons and other visuals), real monitors and scaling, hot-plugging, fullscreen applications, z-order, activation and focus, real menus, Explorer restarts, high contrast, screen readers, Windows versions | **Not verified** (requires manual testing). |

## Limitations

- No reserved screen space; a bar on top of other windows covers their edge.
- One layout for all monitors; no drag and drop; no title rotation; no images; icons from a fixed set only; no per-widget appearance.
- Visuals are for titles only, have no colours of their own, and do not adapt their size to the font.
- Fullscreen detection is a heuristic ([Fullscreen and z-order](#fullscreen-and-z-order)).
- Monitor identities may change with ports, adapters, drivers and docks.
- Text is not smoothed with ClearType.
- Contrast is checked for nominal colours only, not on the screen.
- Which failures Windows and WPF really produce when they close a menu's popup, or when they move a bar between scales while it is shown, was not observed; only the reactions to them are tested. A bar that another program moves again and again is hidden until the displays or the settings change.
- `WM_SETTINGCHANGE` tells about theme changes; a change Windows does not announce is seen with the next one.
- Third-party shells, taskbar replacements and tiling window managers may treat the bar differently.
- Per-monitor awareness applies to the whole process; the tray icons are still drawn for the DPI at startup.
