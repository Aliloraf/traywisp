# Desktop tray host

This document specifies `TrayWisp.Desktop.exe`, the long-running desktop host introduced in Phase 7: startup and configuration, single-instance protection, the notification-area icons, tooltips and menus, how output-driven actions are offered, Explorer restarts, shutdown, diagnostics and the remaining limitations. The rules for carrying out actions (provenance, trust checks, URL and program targets) are in [output-actions.md](output-actions.md).

**Status (Phase 7).** Implemented in `src/TrayWisp.Desktop` and tested in `tests/TrayWisp.Desktop.Tests` (orchestration, presentation and the Windows Forms adapter, without Explorer) and in `tests/TrayWisp.Runtime.Tests` (the scheduler's action contract and real program launches). Behaviour that depends on the Windows shell itself, such as where Explorer places icons, the overflow area, balloon display, keyboard navigation of menus and the actual re-registration after an Explorer restart, has **not** been verified manually yet; see [Verification status](#verification-status).

**Approval is consent, not sandboxing.** Everything the tray runs, including programs started from plugin menus, runs as your Windows user with all of your access. See [security.md](security.md#trust-model).

## Contents

- [What the host does](#what-the-host-does)
- [Startup](#startup)
- [Single instance](#single-instance)
- [Architecture](#architecture)
- [Native implementation](#native-implementation)
- [Icons](#icons)
- [Tooltips](#tooltips)
- [Menus](#menus)
- [Untrusted text](#untrusted-text)
- [Host menu and windows](#host-menu-and-windows)
- [Approval changes made with the CLI](#approval-changes-made-with-the-cli)
- [Explorer restarts](#explorer-restarts)
- [Shutdown](#shutdown)
- [Diagnostics](#diagnostics)
- [Limits](#limits)
- [Walkthrough](#walkthrough)
- [Verification status](#verification-status)
- [Limitations](#limitations)

## What the host does

1. Validates its startup request and acquires single-instance ownership.
2. Creates **one** long-lived `PluginTrustService`, one `PluginExecutionService` using it, and one `PluginScheduler` for the plugin folder, which uses that execution service. The engine, the scheduler and every output action therefore check trust with the same instance (see [trust-model.md](trust-model.md#unsaved-invalidations)).
3. Shows a permanent TrayWisp host icon and starts the scheduler, which discovers plugins, checks their approvals and refreshes approved interval plugins (see [scheduling.md](scheduling.md)).
4. Shows one icon per tracked plugin (at most 64), with a tooltip and a menu built from the plugin's current published output.
5. Offers TrayWisp's own controls (refresh, status, information, approval help, reconcile, exit) and the plugin's output actions, which it carries out only after an explicit click and, for links and programs, an explicit confirmation.
6. Reflects failures, approval changes, removals and unavailable folders as the scheduler reports them.
7. Shuts everything down in one coordinated, bounded sequence on Exit.

The notification area cannot show persistent text: an icon has a small image, a tooltip on hover and a menu on click. Persistent text widgets are in the optional status bar of Phase 9, see [status-bar.md](status-bar.md) (and [architecture.md](architecture.md#platform-constraint-the-windows-notification-area)). Windows, not TrayWisp, decides where icons appear; on Windows 11 new icons usually start in the overflow flyout until you choose to show them.

## Startup

```text
TrayWisp.Desktop.exe [--root PATH] [--data-dir PATH] [--powershell PATH] [--python PATH] [--node PATH]
TrayWisp.Desktop.exe --help
```

| Argument | Meaning |
| --- | --- |
| `--root PATH` | The plugin folder. Default `%LOCALAPPDATA%\TrayWisp\plugins`. Never created. |
| `--data-dir PATH` | TrayWisp's data folder: approvals in `PATH\trust\approvals.json`, the (CLI's) run history in `PATH\diagnostics`, plugin preferences in `PATH\settings\plugins.json`, status bar settings in `PATH\settings\status-bar.json`. Default `%LOCALAPPDATA%\TrayWisp`. |
| `--powershell PATH`, `--python PATH`, `--node PATH` | Use exactly this interpreter (fully qualified local `.exe`); no fallback, as in the CLI. |
| `--help`, `-h`, `/?` | Show the usage and exit. |

These are the CLI's locations and rules ([cli.md](cli.md#locations)), so `traywisp` and the tray see the same plugins and approvals by default. Values follow as the next argument or after `=`; options are matched exactly (no abbreviations or case variants), may appear once each, and at most 16 arguments of at most 8,192 characters (no NUL) are accepted. Nothing is expanded: no environment variables, `~`, relative or drive-relative paths. There is no configuration file (the preferences only say which plugins are disabled), and nothing plugin-controlled is configuration.

Validation order, all before any scheduler exists:

1. **Syntax** (no file system access): paths must follow the `PluginRoot` rules (fully qualified local drive paths; no `.` or `..` segments, doubled separators, UNC, device or alternate-data-stream paths); interpreter paths the engine's configured-interpreter rule.
2. **Single-instance ownership** (see below).
3. On a thread-pool thread: the storage overlap check (the trust, diagnostics and settings folders must not lie inside the plugin folder or contain it), the plugin folder with `PluginRootValidation` (drive type, then the directory chain without following links, then the short-name check), and the approval store folder with `StorageLocation` (read-only). Then the services are created.

| Condition | Result |
| --- | --- |
| Invalid arguments | Message box with the usage, exit code `2`. Argument values are never repeated. |
| Plugin folder missing or temporarily inaccessible | Starts, with a warning (notification and host diagnostic `TW904`). The scheduler retries every 5 seconds and recovers when the folder appears. TrayWisp never creates it. |
| Plugin folder unsafe (a link, junction, alias, remote, case-sensitive, not a directory) | Fails closed: message box, exit code `1`. |
| Plugin preferences unreadable (corrupt, newer version, unsafe, locked) | Starts with **every plugin disabled** (`TW994`, notification, banner in the management window) until they can be read. Never repaired. |
| Status bar settings unreadable | Starts without a status bar (`TW1000`, notification, banner). Never repaired. |
| Storage overlapping the plugin folder, unusable approval store folder, no `%LOCALAPPDATA%` without explicit paths | Fails closed: message box, exit code `1`. |

Startup creates, repairs or resets nothing: no plugin folder, no approval store, no example plugins. The trust store's lock file and folder are created by the trust service when it first checks an approval, exactly as for the CLI. The tray does not write the run history (see [Diagnostics](#diagnostics)).

The WPF application uses `ShutdownMode="OnExplicitShutdown"` and opens no window at startup: it stays alive until Exit, the end of the Windows session or a fatal error, and closing any of its windows never ends it.

Exit codes: `0` normal exit (also after `--help`), `1` startup failed, `2` invalid arguments, `3` already running, `9` exited but could not confirm that everything it started has ended.

## Single instance

One Desktop host per Windows user per session: a named mutex `Local\TrayWisp.Desktop.<user SID>`, acquired with a zero wait on the UI thread before any scheduler is created, and released on that thread when the application exits. A second invocation shows "TrayWisp is already running" and exits with code `3`; there is no IPC, activation forwarding or remote command. A mutex abandoned by a crashed host is taken over and reported (`TW903`), because processes the crashed host started may still run.

Scope: the mutex does not coordinate CLI invocations (`traywisp run` can run a plugin while the tray runs it too), other Windows sessions, or other users. Another program running as you could create the name first; that only prevents TrayWisp from starting.

## Architecture

```text
App (WPF, OnExplicitShutdown) → DesktopApplication: arguments → SingleInstanceLock → HostConfiguration (thread pool)
  └─ TrayHost (UI thread)
       ├─ SnapshotObserver: WaitForChangeAsync on the thread pool; at most one queued UI delivery; latest snapshot wins
       ├─ TrayPresenter (pure): snapshot → TrayView (host icon, ≤ 64 plugin icons, overflow) and menus, windows, confirmations
       ├─ ITrayShell / ITrayIcon: WinFormsTrayShell (NotifyIcon + ContextMenuStrip), a fake in tests
       ├─ ActionCoordinator: one action at a time; confirmations; scheduler action API (output-actions.md)
       ├─ IHostUi: WpfHostUi: at most one confirmation, and InformationWindows: one reused window per kind (three)
       └─ IUrlLauncher (ShellExecute of validated http/https URLs only), called on the scheduler operation's thread
Runtime: PluginScheduler (+ CheckActionBinding, RequestActionRefreshAsync, HandOffUrlActionAsync, RunCommandActionAsync)
```

- Desktop references Core and Runtime only (build-time rule `TW0001` and `DependencyRulesTests`); Core and Runtime reference no WPF, Windows Forms or Desktop assembly. Windows Forms is used only for the notification area; every window is WPF.
- The host never creates a second scheduler, watcher, timer or trust cache. Presence, eligibility, activity, manual refresh, backoff, publication and cleanup blocks are the scheduler's. Ordinary refreshes go through `RequestRefresh`; the host never calls the execution engine.
- All native work happens on the WPF UI thread (STA). Discovery, hashing, trust checks, interpreter resolution, process waits and URL handoffs never run there.
- Snapshot consumption: a background loop waits with `WaitForChangeAsync` and stores the latest snapshot; it posts a delivery to the dispatcher only if none is queued. The delivery applies whatever is latest, and the host ignores any snapshot whose revision is not newer than the one it applied, and everything after shutdown began, so a stale delivery can never restore removed icons or output. The number of dispatcher posts is bounded by the number of deliveries, not by the number of revisions (tested).
- Scheduler faults and `ExecutionHalted` are fail-closed: the host shows a warning icon, reports it once, and carries out no action (the scheduler rejects every binding); it never replaces the scheduler. Exit and restart TrayWisp.

## Native implementation

TrayWisp uses the framework's Windows Forms `NotifyIcon` with a `ContextMenuStrip`, inside the WPF application, rather than its own `Shell_NotifyIcon` code:

- `NotifyIcon` owns its hidden message window and validates its own callback messages, so TrayWisp dispatches no raw shell messages.
- It re-adds its icon itself when Explorer broadcasts `TaskbarCreated`; TrayWisp adds no competing registration logic (see [Explorer restarts](#explorer-restarts)).
- `ContextMenuStrip` provides nested menus, separators, disabled and checked items, per-item tooltips and the foreground handling tray menus need, with lazy `Opening`/`DropDownOpening` events for bounded construction.
- The adapter is small (`WinFormsTrayShell`, `WinFormsTrayIcon`, `MenuBuilder`, `IconFactory`) and behind `ITrayShell`/`ITrayIcon`, so the host is tested with a fake.

Trade-off: `NotifyIcon` does not report a failed `Shell_NotifyIcon` call (for example while Explorer is not running), so TrayWisp cannot detect a persistent registration failure; it relies on the framework's re-registration at the next `TaskbarCreated`. Exceptions it does raise (handles exhausted) are handled as described next. No additional package is used: Windows Forms is part of the Windows Desktop shared framework.

**Failure recovery.** What counts is what succeeded:

- A presentation is recorded as applied only after its whole update succeeded. After a failed update (`TW911`) the icon's state is unknown (it may have been applied in part), so the next applied snapshot tries again, even when it asks for exactly the same, or for the previous, presentation. There is no retry timer. The failure is reported once until an update succeeds again. This covers the host icon too, except at startup, where a host icon that cannot be created or shown fails the start.
- An icon that cannot be created (`TW910`) is tried again with the next snapshot, reported once.
- An icon whose removal fails (`TW914`) is inert at once, stays owned, and is removed again with every snapshot, at shutdown, and when the shell is disposed. Its plugin gets no second icon meanwhile, and icons that cannot be removed count against the 64-icon budget.
- Every teardown step of an icon (hide, detach, dispose icon, close and dispose menu) and of the shell is attempted independently of the others; steps that failed are kept and retried by the next disposal. Shared icon handles are destroyed only when no icon is left.

## Icons

One permanent host icon, plus one icon per represented plugin. All icons are drawn by TrayWisp in code at the system's small-icon size (scaled for the display's DPI at startup); nothing is loaded from a plugin, its metadata, a URL or a file, and no icon pack is used. One shared icon per state is created when first needed and destroyed only after every `NotifyIcon` using it is disposed, so changing output never leaks a handle.

| State | Shape | Used for |
| --- | --- | --- |
| Host | Purple diamond with a dot | TrayWisp running |
| Host warning | Orange diamond with an exclamation bar | Scheduler faulted or halted, plugin folder unavailable |
| Normal | Filled teal disc | Up to date, no output yet, or empty output |
| Pending | Amber ring with a centre dot | Approval required |
| Active | Blue disc with a white quarter wedge | Running, queued, checking approval, running an output action |
| Failed | Red disc with a white cross | Last run failed; process cleanup unconfirmed |
| Unavailable | Grey ring with a slash | Disabled, unsupported language, not confirmed by the latest scan, cannot be verified |

States differ in shape, not only colour, and every shape has a dark outline and white inner marks so that it remains visible on light, dark and high-contrast taskbars (tested: no two states have the same grey-scale shape). Text is never drawn into icons.

**Icon budget.** At most **64 plugin icons** plus the host icon. Plugins are represented in identity order (the scheduler's snapshot order, ordinal case-insensitive), deterministically; the rest stay tracked and scheduled exactly as before, and the host menu lists them under "More plugins (N without an icon)", in pages of 25, each with its status, Refresh now and Plugin information. Adding a plugin earlier in the order can move the 64th plugin into that list. This is a presentation limit only: discovery tracks up to 500 plugins and nothing about their scheduling changes. No timer exists per plugin.

## Tooltips

```text
<name>
<status>
<identity>        (only when <name> is not already the identity)
```

- **Name:** the first title of the current published output (display text, trimmed), followed by the value of its visual in parentheses, if it has one and the title does not say it already (`CPU (24%)`, `Mail (3)`, `Load (latest 42)`; see [json-output-protocol.md](json-output-protocol.md#how-it-is-shown)); else the metadata title; else the plugin identity. Titles and metadata are untrusted display text, never identity.
- **Status:** fixed host text: Up to date; Up to date (no output); No output yet; Waiting to run; Running; Running an output action; Stopping; Last run failed / Last N runs failed; Blocked: process cleanup unconfirmed; Not runnable: unsupported language; Disabled; Unavailable: not confirmed by the latest scan; Checking approval; Approval required; Unavailable: cannot be verified.
- **Identity:** the root-relative path, shortened in the middle to 48 characters so that two plugins with the same title, or long paths that differ near their end, stay distinguishable.

The whole tooltip is at most **127 characters** (NotifyIcon's limit, the 128-character `szTip` with its terminator; tested against the framework). It is shortened without splitting a user-perceived character (surrogate pairs, emoji sequences, combining marks) or an escape sequence, and the status line is always kept. When the scheduler withdraws output, the tooltip changes at the next snapshot; a stale successful title is never kept. Title rotation is not implemented: only the first title is used.

## Menus

Right-clicking a plugin icon opens its menu, built from the latest applied snapshot at that moment (never from raw output, never parsed again; the same for both output protocols):

```text
Plugin: <identity>                          (TrayWisp, disabled header)
───────
<titles with dropdown ≠ false>              (plugin output)
───────                                     (between titles and the menu, if both exist)
<menu items, separators, submenus>          (plugin output, parser order and nesting)
───────
Status: <status>                            (TrayWisp)
Refresh now                                 (TrayWisp, enabled while the plugin is eligible)
Manage this plugin…                         (TrayWisp, opens the management window)
Plugin information…                         (TrayWisp)
How to approve this plugin…                 (TrayWisp, only while approval is required)
```

Without published output the plugin section is "(No output available.)"; with empty successful output, "(The plugin printed no menu.)".

**Supported presentation:** labels with `trim` and `length` applied (`MenuItem.ToDisplayText`), separators, nested submenus, `disabled=true`, `checked=true` and `tooltip=`. A title's visual (JSON protocol) is in its entry's tooltip, in words, above the plugin's own tooltip; nothing is drawn in menus, and icons never show anything of a plugin. **Not supported (ignored):** `color`, `font` and `size` (native menu typography and system colours are always used, for readability and so that plugin entries cannot imitate TrayWisp's own), images and SF Symbols, title rotation, and every SwiftBar/xbar behavioural parameter the parser already rejects. This is a documented subset, not full SwiftBar compatibility.

**Actions.** An entry whose action may be carried out gets a command bound to its exact published output ([output-actions.md](output-actions.md#provenance)). Entries whose action can never be carried out in this version, `terminal=true` and programs that are not given as a fully qualified local `.exe` path, are shown but disabled, with a TrayWisp tooltip saying why. Disabled items and items with submenus have no action (parser rule). Opening a menu, rendering it, an Explorer restart or a new snapshot never activates anything.

**Host-controlled entries** are visually distinct and cannot be imitated by output: they are created only by TrayWisp, carry TrayWisp's glyph in the image margin and use a bold font where they are controls; plugin entries never get an image or a bold font (the tray ignores `font=`). Only the host icon's menu has Exit. A plugin label such as "Exit TrayWisp" is an ordinary plugin entry without a host command (tested).

**Bounded construction.** Native items exist only while a menu is open: the top level is built when the menu opens, each submenu when it opens, and everything (items, handlers, images) is released after the menu closes (or rebuilt on the next opening). The model of one plugin menu is limited to **512 plugin entries in total and 100 per level**; omitted entries are summarised by a disabled TrayWisp entry such as "… 200 more entries not shown (TrayWisp limit)", which has no command, so an omitted action can never be bound to a visible item. Labels are cut at 200 and tooltips at 256 characters (grapheme-safe). A menu that stays open while the output changes keeps its old entries; clicking one is rejected as stale (see [output-actions.md](output-actions.md#stale-menus)).

**Mnemonics.** Windows Forms would turn `&` into a keyboard mnemonic; every menu text has `&` doubled, so `Save & Exit` shows literally. (WPF's `_` access keys do not apply: no plugin text is ever placed in a WPF element that processes access keys.)

## Untrusted text

Every value from plugins, metadata, output, the file system or diagnostics passes `DisplayText` before reaching a native control, and only plain-text properties are used (`NotifyIcon.Text`, `ToolStripItem.Text`, `TextBlock.Text`, `TextBox.Text`): nothing is interpreted as XAML, HTML, a format string or an event handler.

| Kind | Used for | Rule |
| --- | --- | --- |
| Identity | Plugin identities, folders, program paths, arguments, URLs | Control, format (bidirectional controls, zero-width, tag characters), line/paragraph separators, lone surrogates, unassigned, default-ignorable (`UnicodeVisibility`), U+2800 and non-U+0020 spaces become `\uXXXX` (per UTF-16 unit, supplementary planes included); `\u` written literally becomes `\u`; a space at either end becomes ` `. Never shortened in confirmations; shortened in the middle elsewhere. |
| Text | TrayWisp messages and diagnostics | The same escapes, without the identity disambiguation. Diagnostics quoted with `PluginDiagnosticText.Quote` keep supplementary-plane format characters raw; this policy escapes them. |
| Label | Plugin labels, titles, tooltips, metadata titles | Control characters, separators and lone surrogates escaped; format characters escaped except U+200D (emoji sequences); letters of every script, emoji and variation selectors kept. |

Lookalike characters (homoglyphs, mixed scripts) are **not** detected: two identities can look alike. Confirmations therefore show the full escaped identity and the plugin folder, and Plugin information shows the identity in full.

## Host menu and windows

```text
TrayWisp <version>                          (disabled)
Status: Running | Starting | Plugin folder unavailable | Stopped by an internal error … | Exiting
Plugins: N · P pending approval · R running or queued · E with problems
[Plugin folder unavailable; TrayWisp keeps retrying] [N plugin(s) not tracked] [N unconfirmed cleanup(s)]
Plugin folder: <path>
───────
Manage plugins…                             (plugin-management.md)
Status bar settings…                        (status-bar.md)
Show status bar | Hide status bar           (a saved setting)
Reconcile now                               (scan and check every approval now)
More plugins (N without an icon) ▸          (only above the icon budget)
Approval help…
About and status…
───────
Exit TrayWisp
```

Windows are small WPF windows with read-only, selectable text: About and status (paths, counts, slots, unconfirmed cleanups, the latest scheduler and host diagnostics), Plugin information (full identity, folder, status, eligibility, approval check, refresh interval, the last run's disposition and diagnostic codes), Approval help (the CLI commands to inspect, review and approve, see below) and action confirmations. **At most four windows exist** here: one Plugin information, one About and status, one Approval help, and one confirmation; plugin management adds at most two, its window and its own confirmation ([plugin-management.md](plugin-management.md#windows-and-operations)). Asking for another plugin's information replaces the content of the one window; nothing is kept per plugin, so plugins that come and go cannot accumulate windows or handlers (tested with hundreds of identities). Plugin information and About and status say which snapshot they show (time and revision): they are historical and never update; open them again for the current state. A plugin that is no longer tracked is described as such. A window is owned until it has ended: one that cannot be closed keeps its place (reported as `TW990` when no caller gets the failure), closing it is tried again, and no second window of its kind is created meanwhile; an information window that still exists is reused. A confirmation answers "yes" only if its confirming button was pressed and its window then closed without a failure; one that cannot be shown or closed, is replaced or is cancelled answers "no", and its buttons can no longer confirm anything. Approval, enabling and disabling, and history are in the management window (Phase 8). There is no plugin installation, editing or layout editor, and no "open plugin folder" command.

**Approval help** points to the management window and shows the CLI's way: `traywisp inspect -- '<identity>'` and `traywisp approve --sha256 FINGERPRINT -- '<identity>'` (with `--root`/`--data-dir` when the host uses explicit locations). The fingerprint is always a placeholder: TrayWisp never fills it in. An identity or path that cannot be shown safely inside single quotes is replaced by a placeholder too.

## Approval changes made with the CLI

`traywisp approve` and `traywisp revoke` (another process, another trust service instance) change the shared store. The tray notices through the scheduler's existing mechanisms: the periodic full reconciliation (every 30 seconds), the file system watcher (which sees plugin files, not the store), and **Reconcile now**, which requests a scan and a trust check of every plugin at once. Periodic reconciliation is not instant revocation detection. Independently of it, every output action makes its own authoritative trust check against the approval its output was published under, so an obsolete approval is denied even before the next reconciliation (refresh entries included), and such a denial invalidates the plugin's state at once (output withdrawn, runs cancelled, a fresh check requested). Incomplete discovery never revokes anything.

## Explorer restarts

When Explorer restarts it broadcasts `TaskbarCreated`; each `NotifyIcon` is expected to re-add its own icon with its current image and tooltip. TrayWisp only listens for the message (a hidden top-level window, `RegisterWindowMessage("TaskbarCreated")`) to record `TW913`, which says only that Windows announced a new notification area: `NotifyIcon` does not report whether re-adding succeeded, so TrayWisp never claims it did; it re-registers, recreates, runs, refreshes or activates nothing. Disposed icons are gone from the framework's list, so only currently represented icons come back, and a late click from a disposed or deactivated icon is ignored (its delivery checks the icon's state when it runs). If Explorer is not running at startup, the icons appear at the next `TaskbarCreated`. Simulated in tests through the adapter boundary; the real broadcast has not been tested manually.

## Shutdown

Exit starts one coordinated shutdown, shared by concurrent, repeated and nested requests, awaited without blocking the UI thread:

1. Stop accepting actions, refreshes, snapshots and notifications.
2. **Cancel first**, before any native step that could fail: the action in progress (from here on no URL handoff can begin, and a pending confirmation starts nothing); then `PluginScheduler.StopAsync`, whose synchronous part withdraws all output and signals the cancellation of every run and action at once; then the snapshot observer (a queued delivery applies nothing). The host's cancellation is delivered with `CancelAsync`: the token is cancelled at once, its callbacks run on the thread pool, and one that blocks or throws cannot hold the UI thread or stop anything else.
3. Close menus and windows (a pending confirmation answers "no").
4. Wait for the scheduler's bounded shutdown (default 15 s).
   The status bar takes part in the same steps: inert in step 2, its notifications, windows and menu ended in step 3 (a menu that cannot be confirmed as closed makes the shutdown incomplete), its settings store awaited in step 5 ([status-bar.md](status-bar.md#shutdown)).
5. Wait for the work the scheduler does not own, with the host's own deadline: **5 seconds from the shutdown request, and at least 1 second after the scheduler's result** (in which the outcome of a program that has just ended is reported). This covers a URL's authorization and handoff, the confirmation, the delivery of the cancellation, the observer, and management operations ([plugin-management.md](plugin-management.md#shutdown)).
6. Dispose every icon and menu, then (in the application) the shared icons, then release single-instance ownership on the UI thread, then shut down WPF.

Every native step in 3 and 6 is attempted independently; a failure is recorded (`TW983`, names only) and stops nothing else. What could not be removed or closed stays owned and is tried again by the host's and the shell's disposal. The lock is released on the UI thread whatever else failed.

**A URL handoff that does not return.** A call of `ShellExecute` can block for as long as the shell does, and it cannot be cancelled. If one that has begun has not returned at the deadline, shutdown finishes anyway and says so (`TW982`, and in the message box): the link had been passed to Windows, TrayWisp did not take it back and ended no browser, and it may still open. The scheduler's own result is reported unchanged. A handoff that had not begun never begins. When the call returns later, while the process still exists, nothing is shown, opened or refreshed; a late failure is observed and recorded; and the cancellation source, kept until then, is released.

**Result.** Shutdown is complete (exit code `0`) only if the scheduler reported every run, action, reconciliation and teardown ended, no process cleanup is unconfirmed, the host's action and observer ended in time, and no step failed. Otherwise `TW980` is recorded and the exit code is `9`. If runs or programs are outstanding or cleanups unconfirmed, a message box says so ("could not confirm that everything it started has ended … check them yourself"). It never starts a replacement scheduler. A run or action that ends after its wait publishes nothing. **Session end** is best effort: there is no time to wait, so the host signals every cancellation at once and Windows ends the process; the job objects of runs and actions terminate their processes when TrayWisp's handles close. Cleanup during forced termination or a sudden power loss is not promised.

## Diagnostics

Host diagnostics `TW900`–`TW999` (and `TW1000`–`TW1049` of the [status bar](status-bar.md#diagnostics)), kept in memory only (the latest 64, with a `TW999` summary when older ones were dropped), shown in About and status, and partly as notifications. They contain fixed text and escaped identities only, never URLs, program paths, arguments, plugin output, standard error, environment values or exception messages (exception types only).

| Code | Meaning |
| --- | --- |
| `TW900` | Startup arguments invalid. |
| `TW901` | Configuration invalid (unsafe folder, overlap, unusable store folder). |
| `TW902` | Another TrayWisp is already running. |
| `TW903` | A previous instance ended without releasing its lock. |
| `TW904` | The plugin folder is missing or unavailable (the scheduler keeps retrying). |
| `TW905` | The scheduler faulted; nothing more runs. |
| `TW906` | The scheduler halted execution (cleanup registry full). |
| `TW907` | Startup failed (the notification area could not be used). |
| `TW908` | The snapshot observer failed: icons and menus no longer follow the scheduler (their entries are still checked when used). Restart. |
| `TW910` | A plugin icon could not be created (retried with the next snapshot; reported once). |
| `TW911` | A plugin icon or the host icon could not be updated (not recorded as applied; retried with the next snapshot; reported once until it succeeds). |
| `TW912` | More plugins than the icon budget; the rest are listed in the host menu. |
| `TW913` | Windows announced a new notification area (Explorer restart). Not proof that the icons were re-added. |
| `TW914` | An icon could not be removed (it stays owned, inert and counted; retried; reported once). |
| `TW920` | An action was stale: its output was replaced or withdrawn. |
| `TW921` | An action was refused because another one is in progress, or the plugin is busy. |
| `TW922` | An action was refused or cancelled because TrayWisp is exiting. |
| `TW923` | An action was rejected (plugin not eligible, scheduler not running, unexpected failure). |
| `TW930` | The authoritative trust check at activation denied the action, a refresh, or a follow-up refresh. |
| `TW931`–`TW936`, `TW984`, `TW991`–`TW997` | Plugin management, see [plugin-management.md](plugin-management.md#diagnostic-codes). |
| `TW940` | The action's target is not supported (URL or program policy). |
| `TW941` | `terminal=true` is not supported. |
| `TW945` | The user did not confirm; nothing was done. |
| `TW950` | A URL was handed to the default browser (not proof that it loaded). |
| `TW951` | The URL handoff failed. |
| `TW960` | A program finished successfully. |
| `TW961` | A program exited with a non-zero code, or failed under supervision. |
| `TW962` | A program timed out and was stopped. |
| `TW963` | A program was cancelled. |
| `TW964` | A program could not be started. |
| `TW970` | A program's cleanup could not be confirmed: processes may remain; programs are disabled until restart. |
| `TW975` | A refresh requested by an action was accepted or coalesced. |
| `TW976` | A refresh request was rejected. |
| `TW980` | Shutdown did not finish cleanly: work, processes or a failed step may remain. |
| `TW981` | Stopping the scheduler, or cancelling the action in progress, failed unexpectedly. |
| `TW982` | A URL handoff that had begun had not returned when the shutdown deadline elapsed. |
| `TW983` | One or more shutdown steps failed; every other step was still carried out. |
| `TW990` | A window could not be closed (it stays owned and can confirm nothing; closing it is tried again). |
| `TW999` | Older host diagnostics were dropped. |

Scheduler (`TW700`–`TW799`), execution (`TW600`–`TW699`) and trust (`TW500`–`TW599`) diagnostics keep their codes and appear in About and status and Plugin information. The tray does **not** write the run history ([diagnostics.md](diagnostics.md)): `PluginRunHistory` remains the CLI's in Phase 7, and nothing about actions (arguments, URLs, output) is ever persisted. There is no telemetry.

## Limits

| Limit | Value |
| --- | --- |
| Plugin icons | 64 (plus the host icon) |
| Host menu page | 25 plugins |
| Plugin entries per menu | 512 in total, 100 per level |
| Label / entry tooltip | 200 / 256 UTF-16 units after escaping |
| Icon tooltip | 127 characters |
| Identity in tooltips / menus | 48 / 96 characters, shortened in the middle |
| Balloon title / text | 63 / 255 characters |
| Host diagnostics | 64 |
| Actions in progress | 1 per host |
| Windows | 4: one per information kind (3) and one confirmation; 6 with plugin management; with the status bar, its settings window and at most 8 bars |
| Shutdown wait for host work | 5 s from the request, at least 1 s after the scheduler's result |
| Startup arguments | 16, each at most 8,192 characters |

## Walkthrough

With PowerShell, from the repository root (see also [README.md](../README.md#quick-start-with-the-desktop-tray)):

```powershell
dotnet build TrayWisp.slnx --configuration Release
Set-Alias traywisp "$PWD\src\TrayWisp.Cli\bin\Release\net10.0\traywisp.exe"

# 1. Create the plugin folder yourself (TrayWisp never does).
New-Item -ItemType Directory -Path "$env:LOCALAPPDATA\TrayWisp\plugins"

# 2. Copy a sample plugin (Python 3 needed for this one).
Copy-Item .\plugins\examples\day-progress.10m.py "$env:LOCALAPPDATA\TrayWisp\plugins\"

# 3. Show its fingerprint and the exact file it covers.
traywisp inspect day-progress.10m.py

# 4. Review that file.
Get-Content "$env:LOCALAPPDATA\TrayWisp\plugins\day-progress.10m.py"

# 5. Approve exactly the fingerprint you reviewed.
traywisp approve day-progress.10m.py --sha256 <fingerprint shown by inspect>

# 6. Start the tray (it runs in the notification area; look in the overflow flyout).
& .\src\TrayWisp.Desktop\bin\Release\net10.0-windows\TrayWisp.Desktop.exe

# 7. Hover over the plugin's icon, right-click it, choose Refresh now.

# 8. Revoke it with the CLI ...
traywisp revoke day-progress.10m.py

# 9. ... and choose Reconcile now in the TrayWisp icon's menu: the plugin's output disappears and its icon shows
#    "Approval required".

# 10. Choose Exit TrayWisp in the TrayWisp icon's menu.
```

PowerShell samples run under your effective execution policy, which TrayWisp neither changes nor bypasses; do not weaken it for TrayWisp.

## Verification status

| Behaviour | How it is verified |
| --- | --- |
| Configuration, arguments, single-instance mutex (ownership, wrong-thread release, abandonment) | Automated, on Windows. |
| Snapshot coalescing, stale deliveries, icon lifecycle, removal and reappearance, faults, icon failures, shutdown (repeated, concurrent, early, incomplete), host commands, CLI approval changes | Automated, with a fake notification area, a manual UI thread and the scheduler's deterministic fakes. |
| Presentation: states, tooltips, budgets, menus, Unicode, impersonation, bounds, confirmations | Automated (pure). |
| Actions: provenance, stale menus, changes during confirmation and between the final check and the handoff, trust denial, refresh checks, cancellation, busy, cleanup, shutdown | Automated (host and scheduler); program launches with real processes and real trust stores in Runtime tests. |
| Bounded shutdown with a hanging URL handoff, late completions, blocking and throwing cancellation callbacks | Automated, with a fake launcher that hangs until released and a manual clock. No browser is opened. |
| Failed native updates, removals, menu and window closures and host icon updates, while running and during shutdown with active runs and programs; the information window bound | Automated, with injected failures (fakes, and injected teardown steps in the Windows Forms adapter). Which failures the real shell raises is not verified. |
| Windows Forms adapter: icon handle ownership, distinct shapes, lazy menus and release, mnemonics, host marks, click delivery and deactivation, the 127-character limit, STA requirement | Automated on an STA thread, with icons kept hidden: no test adds a real icon to the notification area. |
| Explorer placement and overflow, actual `TaskbarCreated` re-registration, balloon display, keyboard navigation of menus, DPI changes while running, high-contrast rendering, a real browser handoff (and how long `ShellExecute` blocks), the WPF windows' appearance and reuse | **Not verified** (requires manual testing on a desktop session). |

## Limitations

- **Not a sandbox.** Plugins and the programs their actions start run as you.
- Windows controls icon placement, visibility and overflow; TrayWisp cannot show an icon on the taskbar itself.
- Registration failures of `NotifyIcon` are not reported by the framework (see [Native implementation](#native-implementation)).
- The process is per-monitor DPI aware since Phase 9 ([status-bar.md](status-bar.md#dpi)). Icons are drawn for the DPI at startup; a later DPI change is not redrawn.
- Menus open with a right click; left-click and keyboard behaviour are the framework's and have not been verified manually. Keyboard navigation of Windows Forms menus inside a WPF message loop may be limited.
- Plugins beyond the 64th have no icon; long menus are cut with a visible note.
- Formatting other than trim, length, disabled, checked and tooltips is ignored in icons and menus (the status bar also applies colours, sizes and installed fonts); title rotation is not implemented.
- Lookalike Unicode characters are not detected.
- Approvals and revocations made with the CLI are learned by reconciliation (or at the next action); ones made in the management window take effect at once.
- The single-instance lock covers one user in one session; it does not coordinate CLI runs.
- Session end and forced termination get best-effort cleanup only.
