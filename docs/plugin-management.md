# Plugin management

This document specifies the plugin management window of `TrayWisp.Desktop.exe`, introduced in Phase 8: what it shows, how source review and graphical approval work, revocation, enabling and disabling with persistent preferences, manual runs, diagnostics, and what it deliberately does not do. The tray host itself is specified in [desktop-tray.md](desktop-tray.md), approvals in [trust-model.md](trust-model.md), scheduling in [scheduling.md](scheduling.md).

**Status (Phase 8).** Implemented in `src/TrayWisp.Desktop/Management` and `src/TrayWisp.Desktop/Ui`, with the source review in `TrayWisp.Core/Trust` and `TrayWisp.Runtime/Trust`, the preferences in `TrayWisp.Core/Scheduling` and `TrayWisp.Runtime/Preferences`, and a small scheduler integration; awaiting review. Tested automatically, including the real WPF window laid out on an STA thread without being shown. How it looks and behaves on a real desktop, with a real keyboard, screen reader, high-contrast theme or DPI change, has **not** been verified manually; see [Verification status](#verification-status).

**Approval is consent, not sandboxing.** An approved plugin runs as your Windows user with all of your access. Showing its source does not make it safe.

## Contents

- [Opening the window](#opening-the-window)
- [What the window shows](#what-the-window-shows)
- [Search, filters and order](#search-filters-and-order)
- [Statuses](#statuses)
- [Source review](#source-review)
- [Approval](#approval)
- [Revocation](#revocation)
- [Enabling and disabling](#enabling-and-disabling)
- [Preference storage](#preference-storage)
- [Startup order](#startup-order)
- [Manual runs](#manual-runs)
- [Plugin files](#plugin-files)
- [Diagnostics and history](#diagnostics-and-history)
- [Architecture](#architecture)
- [Windows and operations](#windows-and-operations)
- [Shutdown](#shutdown)
- [Appearance and accessibility](#appearance-and-accessibility)
- [Diagnostic codes](#diagnostic-codes)
- [Limits](#limits)
- [Verification status](#verification-status)
- [Limitations](#limitations)

## Opening the window

- **Manage plugins…** in the menu of the TrayWisp icon.
- **Manage this plugin…** in a plugin icon's menu (and in the host menu's list of plugins without an icon): opens the same window with that plugin selected.

The header's **Status bar…** opens the status bar settings and shows in its tooltip what the bar does now; a problem with those settings is listed with the window's other conditions ([status-bar.md](status-bar.md)).

There is one management window. Opening it again brings it to the front; closing it does not exit TrayWisp, and reopening it creates no scheduler, watcher or timer. If the plugin is no longer tracked, the window says so for exactly that identity; it never selects another plugin instead.

## What the window shows

- A header with the host status and the plugin folder, and **Rescan** (F5), which requests one full reconciliation (a scan and an approval check of every plugin).
- A banner with conditions that affect every plugin: scheduler stopped or halted, unknown preferences, an unavailable folder, an incomplete scan, plugins that are not tracked.
- Six figures: tracked, approved, not approved, running or queued, problems, cleanup blocks. When discovery found more plugins than the scheduler tracks (500), the number of untracked ones is shown; the tracked ones are never presented as everything.
- The list of tracked plugins, and for the selected one: **Overview**, **Source**, **Diagnostics**, **History** and **Files**.
- A footer with the operation in progress and the latest result. Both always name the plugin the operation was started for, whatever is selected meanwhile.

Selecting, searching, filtering, sorting and switching tabs never inspect, approve, enable or run anything.

## Search, filters and order

Search (Ctrl+F, at most 128 characters, trimmed) is case-insensitive and ordinal, whatever the culture, over the identity, the metadata title, author and description, and the language.

| Filter | Plugins |
| --- | --- |
| All | every tracked plugin |
| Approved | runnable, the latest applied check found it approved, and no newer check is pending |
| Not approved | every other plugin (exactly the complement of Approved) |
| Disabled | the preference is disabled |
| Running or queued | running, stopping, queued, or with a refresh requested |
| Problems | last run failed or its output was withheld, cleanup unconfirmed, not confirmed by the latest scan, cannot be verified, unsafe path, approval store unavailable, or a language this version does not run |

Filters other than Approved/Not approved overlap. The order is by name, identity, or status (problems first), always with the identity as tie-breaker. The **selection is an identity**: it survives updates, sorting and filtering (a note says when the selected plugin is not in the list), is kept but marked as not tracked when the plugin disappears, and applies again when the same identity reappears. Two plugins with the same title are told apart by their identity, which is always shown.

## Statuses

These are independent and shown separately; none implies another:

| Shown | Meaning |
| --- | --- |
| Enabled / Disabled | The preference. An enabled plugin may be unapproved; an approved plugin may be disabled. |
| Approval | What the scheduler last **observed**, with its time: approved, approval required, changed, being checked, cannot be verified. Never a permission: every launch makes its own authoritative check. |
| Activity | Running, stopping, queued, not running, blocked after an unconfirmed cleanup, suspended. |
| Last run | The last completed run of this session. A successful run says nothing about the current approval. |
| Execution | The scheduler's eligibility in words, including why the plugin does not run. |

The details add presence, refresh interval, next refresh, trigger, times, duration, exit code, process cleanup, consecutive failures and diagnostic codes. Times are the scheduler's. **Check approval** makes one explicit authoritative `CheckTrust` of the selected plugin and reports its result (with the approved SHA-256 and generation); like every check it removes an approval of changed content. The window never hashes all plugins to fill itself.

## Source review

**Review source** shows what you are asked to trust. `PluginTrustService.ReviewSource` is the inspection of [trust-model.md](trust-model.md#filesystem-validation) with one addition: the hashing loop hands every chunk it hashes to a bounded capture. So the **displayed source and the SHA-256 come from the same reads of the same validated file handle**; the file is never opened a second time. Everything else is the inspection's own code: path validation order, local drives only, no links or aliases, case collisions, hidden and offline entries, sharing that blocks writing and replacing, checks before and after reading, cancellation, and the 16 MiB limit. Ordinary inspections and trust checks pass no capture and allocate none.

- **Size.** At most **1 MiB** of bytes actually read (`MaxReviewBytes`). A larger file is fingerprinted but not shown at all, never in part, and cannot be approved here (`TW524`); the CLI remains available.
- **Encodings.** Strict decoding, never with replacement characters, and only where the interpreter reads the same text that is shown:

| Language | Shown |
| --- | --- |
| PowerShell | ASCII; UTF-8 **with** a byte order mark; UTF-16 with a byte order mark. UTF-8 without a byte order mark and with non-ASCII characters is refused (`TW526`): Windows PowerShell 5.1 reads it in the ANSI code page, where UTF-8 bytes can become quotation marks and change what runs. |
| Python | UTF-8 (with or without a byte order mark). A PEP 263 declaration of another encoding in the first two lines is refused (`TW526`), because it changes what Python runs. |
| JavaScript, Bash | UTF-8 (with or without a byte order mark). |
| Batch | ASCII, or UTF-8 with a byte order mark. |

  Files with NUL characters (binary, or UTF-16/UTF-32 without a supported mark) and malformed text are refused (`TW525`).
- **Marks.** Whitespace, tabs, letters of every script, combining marks and emoji are shown as they are. Control characters, format characters (bidirectional controls, zero-width, tag characters), unusual spaces, line and paragraph separators, default-ignorable, private-use and unassigned characters are shown as `⟦U+202E⟧`-style marks and counted. A literal `⟦` in the source is marked too, so every `⟦` starts a mark and nothing in a file can imitate one. Ordinary `\u202e` text is left alone. A lone CR, U+0085, U+2028 and U+2029, which some interpreters treat as line ends, are marked and followed by a line break; CR LF is shown as one line break. Apart from CR LF, the original can be reconstructed from the display (tested).
- **Nothing out of sight.** Lines are wrapped. A file with a line longer than 4,096 characters, more than 20,000 lines, or more than 2,097,152 displayed characters is refused (`TW525`).
- **Notes** say how many characters are marked and whether right-to-left letters occur, around which text can be displayed in another order. Lookalike letters are **not** detected.
- The source is plain, read-only, selectable text: no markup, no highlighting, no editing. It is never executed, parsed as a script, or loaded.

At most one reviewed source is in memory, for the selected plugin. It is discarded by selecting another plugin, closing the review or the window, the plugin's removal, any approval attempt, and exit, and it is never written anywhere. A review that is still being read when you select something else is cancelled and its result discarded, even if you come back.

**A review belongs to one tracking of its plugin**, not only to an identity. `ScheduledPlugin.TrackingInstance` is assigned when a plugin is discovered, kept until a complete scan removes it, and never used again; per-entry revisions are not used, because they repeat. When the tracking a review began under ends, the review ends: one being read is cancelled, reported, and its late result discarded; a shown one (approvable or not) is discarded, and an open approval confirmation withdrawn. That holds when the plugin reappears under the identity, whatever its bytes, and also when only the later of the two snapshots is delivered. When the result of a read arrives, and before an approval is confirmed and committed, the scheduler's latest snapshot is consulted as well, in case it has not been delivered yet. The selection stays on the identity. Runs, trust changes, edits, disabling, an incomplete scan, a lost folder and changes of other plugins do not end a tracking; an edited file is found by the fingerprint check of the approval. Nothing is remembered about removed plugins.

## Approval

1. Review the source. Approval is possible only while the complete source is shown, and only for languages this version runs.
2. Check "I have read the complete source …". TrayWisp never checks it for you, and unchecks it with every review.
3. Choose **Approve this exact file**, and confirm. The confirmation shows the full identity, the plugin folder, the exact file, its size, the full SHA-256, that approved scripts run with your permissions and are not sandboxed, and whether the plugin will then run by itself. Cancel is the default button.

On confirmation, TrayWisp checks that this review is still the current one and calls `PluginTrustService.Approve(root, id, fingerprint)` with **the fingerprint of that review**, off the UI thread. The trust service validates and hashes the file again under its lock and approves only if it is still exactly the reviewed bytes. If the file has changed, nothing is approved, nothing is inspected again on its own, and a fresh review is needed. There is no approve-all, no automatic approval, and no refreshed fingerprint inside an open confirmation. Selecting another plugin, closing the review or the window, or the plugin's removal withdraws an open approval confirmation.

Afterwards the scheduler is told (`NotifyTrustChanged`) whenever the stored approval may have changed, including by a failed attempt that invalidated an obsolete approval; otherwise it is asked to look once (`RequestReconciliation`). It withdraws output and cancels work by its own rules and applies **its own fresh check**: the window never publishes a trust state. An enabled interval plugin then runs through normal scheduling; a disabled one stays disabled.

## Revocation

**Revoke approval** asks for confirmation and then removes **whatever approval the identity has at that moment**, exactly as `traywisp revoke` does (also one made meanwhile by the CLI): you are revoking permission for that plugin identity, not one generation. It is also available for a selected identity that is no longer tracked. The scheduler is told at once: output withdrawn, pending work invalidated, running work asked to stop, a new approval needed before anything runs again. Processes already started are not guaranteed to have ended.

The result is reported as it is: revoked, no approval existed, or not revoked (store unavailable, invalid request, cancelled). A failed save is never reported as success, and the approval then remains; disabling the plugin still stops it. There is no repair or reset of the approval store.

## Enabling and disabling

A preference, separate from approval, with its own buttons:

- **Disable** takes effect in memory **at once** (`PluginScheduler.SetEnabled`): output withdrawn, running work cancelled by the scheduler's semantics, pending refreshes dropped, output actions of old menus invalid. Then it is saved. If saving fails or is cancelled, or another operation is in progress, the plugin stays disabled **for this session only**; the window says so and offers **Save preference**. The approval is kept.
- **Enable** is saved **first**; only if that succeeded does it take effect. It never approves, never clears a cleanup block, and uses no path of its own: the scheduler decides when the plugin runs. Not possible while the preferences are unknown (below).
- **A newer disable wins.** If you disable a plugin while its enabling is being saved, that operation itself is marked as superseded, independently of the bounded list of unsaved changes, and applies nothing when it ends. What was committed is reported as it is: if the enabled preference was saved, the plugin is disabled **in this session only** and is enabled after a restart unless you choose **Save preference** before. Nothing is saved on its own. Disabling another plugin supersedes nothing.
- **Reports say what is in force and what is stored**, separately, also for saves that failed, were cancelled, or ended unexpectedly (then whether the preference was saved is not known).
- **Unsaved changes are remembered for at most 1,024 plugins**, so that reloading the preferences keeps them disabled. Further ones are disabled as well, but the window can no longer say which ones are not saved: a banner says so, **Save preference** is offered for every disabled plugin, and preferences that could not be read cannot be reloaded before a restart. A disable that is saved needs no place in that list.
- **At most 4,096 plugins can differ from the default in memory** (`PluginEnablement.MaxExceptions`; the stored preferences are limited to 1,024). Disabling one more disables **every** plugin at once, tracked or not, as if each had been disabled; enabling one more while every other plugin is disabled is refused and changes nothing. Both are reported (`TW998`) with what was actually saved, the first also in a banner; each plugin can be enabled individually again after it, and a restart applies the saved preferences.

A preference is never an authorization. It can keep a plugin from running and nothing else; neither its presence nor its loss creates or clears an approval. Preferences apply to the tray host; the CLI runs what you ask it to run, if approved.

## Preference storage

`%LOCALAPPDATA%\TrayWisp\settings\plugins.json`, or `settings\plugins.json` under `--data-dir`, written by `PluginPreferenceStore` only when you enable or disable something:

```json
{
  "schemaVersion": 1,
  "disabled": [
    {
      "root": "C:\\Users\\me\\AppData\\Local\\TrayWisp\\plugins",
      "pluginId": "clock.1m.ps1"
    }
  ]
}
```

- Only disabled plugins are stored; everything else is enabled. A record is a normalized plugin folder and identity, compared without case. Nothing else is stored: no fingerprints, approvals, source, output, arguments, environment or credentials.
- **Strict.** Exactly these properties, each once; version 1; valid UTF-8 without a byte order mark; no escaped unpaired surrogates, comments or trailing commas; normalized values; no duplicate identities. Anything else is `Corrupt` (`TW831`), a newer version `UnsupportedVersion` (`TW832`), and **neither is ever repaired, overwritten or cleared**.
- **Bounded.** 1 MiB on the bytes read and written, 1,024 records. Records of plugins that do not exist are kept (so that a plugin that reappears stays disabled) until the plugin is enabled; nothing is evicted, and at the limit further plugins cannot be saved as disabled (`TW834`).
- **Safe.** The settings folder is validated and held open like the other stores (local drive, no links or aliases, not case-sensitive, final path), must not overlap the plugin folder, and is created when first needed. The file, the lock and the temporary file must be regular local files with one name. Updates read and replace the file under `plugins.json.lock` (its own lock, 5 s timeout), through a flushed temporary file in the same folder that is renamed over it, so concurrent changes are not lost and a failed write leaves the previous file.
- Cancellation is observed until the new file is being written; after that the result says what was committed.

| State | Effect |
| --- | --- |
| Missing | Every plugin is enabled (nothing is created). |
| Valid | As stored, for this plugin folder. |
| Corrupt, unsupported, unsafe, locked, unreadable | **Fail closed:** every plugin is disabled, nothing runs by itself or on request, `TW994`, a notification and a banner. See [Recovery](#recovery). |

### Recovery

While the preferences are unknown, TrayWisp does not know which plugins you disabled. So until they have been **read again successfully**, no plugin can be enabled, not even individually and not even when a save would succeed because the file has been repaired meanwhile: the window does not offer it, and a request is refused before anything is written (`TW992`). Reviewing, approving, revoking, checking, disabling and the diagnostics stay available. An approval made meanwhile is stored as always, and the plugin stays disabled.

Repair or remove the file yourself, then choose **Reload preferences**. If that fails, nothing changes and every plugin stays disabled. If it succeeds, the stored preferences apply to every plugin at once, except that plugins disabled in this session without that being saved stay disabled; with more of those than are remembered (above), nothing is applied before a restart. If the scheduler no longer runs, nothing is applied, and that is said. Reloading is possible only while the preferences are unknown. TrayWisp never repairs, resets or overwrites the file, and makes no backups.

## Startup order

1. The host reads the preferences **before** the scheduler exists (`HostConfiguration`) and passes them as `PluginSchedulerOptions.InitialEnablement`.
2. The scheduler gives every newly tracked plugin its preference in the same locked step that creates its entry, so a disabled plugin is never due or eligible, not even once, and nothing is read or called under the lock.
3. The same holds when a disabled plugin is removed and discovered again: with `InitialEnablement`, `SetEnabled` also remembers the identity. Hosts that pass none keep the earlier behavior (new and returning plugins are enabled).

## Manual runs

**Run now** calls `PluginScheduler.RequestRefresh` and nothing else. It is offered for eligible plugins (and ones waiting for their check). "Requested" means queued: the scheduler still checks the approval at launch and enforces concurrency, exclusivity, relaunch delay, supervision and cleanup blocks. Every other answer is shown: already pending, approval required, disabled, cleanup blocked, not running, execution halted, unavailable, no longer tracked. There is no run-once bypass.

## Plugin files

**Importing and removing plugin files is deliberately not implemented in this phase.** TrayWisp still never creates, writes, renames or deletes anything in the plugin folder. Doing so safely would need, at once: write and delete access to that folder in the validated-handle code, copying that preserves or refuses the Mark of the Web and other alternate streams, an ordering across the approval store, the file system and the scheduler that can only fail in documented partial states, and a modal system file dialog whose end the bounded shutdown cannot guarantee. The **Files** tab explains the manual workflow instead:

- **Add:** create the folder yourself if needed; copy one `.ps1`, `.py` or `.js` file into it with File Explorer (which keeps Windows' mark on downloaded files); **Rescan**; review; approve. If you had approved and removed a plugin with the same name and exactly the same bytes, that approval would apply again: revoke it when you remove a plugin, or later with `traywisp revoke`.
- **Remove:** disable it and wait until it is not running; revoke its approval (and do not continue if that fails); delete its file in File Explorer; **Rescan**. Nothing the plugin created elsewhere is undone, and a cleanup block is not lifted.

There is no downloading, updating, marketplace, archive or dependency installation, and no plugin editor.

## Diagnostics and history

- **Diagnostics** shows the recent management operations, the selected plugin's file and last-run diagnostics, the scheduler's, the latest scan's and the host's own diagnostics, with their existing codes and severities, newest first, bounded by their sources (64 each) and to 600 characters per message, and the storage locations.
- **History** reads the CLI's run history (`PluginRunHistory.Read`, unchanged: read-only, strict, bounded to 200 records) when you choose **Read history**, and shows only records of this plugin folder, by the existing root identity. Missing, empty, corrupt, unsupported and unavailable histories are reported as such. The tray still writes no history.

The window shows no plugin output, of either protocol: a run that failed because its JSON was rejected is an ordinary failed run whose codes (`TW450`–`TW462`, [json-output-protocol.md](json-output-protocol.md#diagnostics)) and fixed messages are listed here. To see output, validate a sample with `traywisp validate-output` or run the plugin once with `traywisp run`.

Nothing is persisted about source, output, arguments or URLs, and there is no telemetry.

## Architecture

```text
TrayHost (UI thread) ── SnapshotObserver (one, coalesced) ──► TrayHost.Apply ──► ManagementController.Apply
  └─ ManagementController: one window, one review, one changing and one reading operation
       ├─ ManagementViewModel (no WPF controls) ◄── ManagementPresenter (pure)
       ├─ IManagementServices ► HostManagementServices: the host's PluginTrustService, PluginPreferenceStore, PluginRunHistory
       ├─ PluginScheduler: RequestRefresh, SetEnabled, ApplyEnablement, NotifyTrustChanged, RequestReconciliation
       └─ IManagementUi ► WpfManagementUi: ManagementWindow (XAML), one confirmation
```

- The window is WPF with XAML resources and data binding; there is no MVVM or UI package, no new project, no subprocess.
- Management uses **the same trust service instance** as the scheduler and the engine (tested), and the tray's own snapshot delivery: no second scheduler, watcher, timer, trust cache, engine or queue.
- Services run on the thread pool; results are applied on the UI thread. Presentation does no I/O.

## Windows and operations

- **Windows: at most six** at the same time, apart from the status bar's own (its settings window and its bars): the three information windows and the action confirmation of [desktop-tray.md](desktop-tray.md#host-menu-and-windows), the management window (with the review embedded), and one management confirmation. The two confirmations are separate, so neither can replace or answer the other.
- A window is owned until it has ended. One that cannot be shown is closed; one that cannot be closed stays owned, is reused, and closing it is tried again (`TW990`, `TW991`); no second one is created. A confirmation that failed, was cancelled or withdrawn can confirm nothing later.
- **Operations:** one that can change something (its confirmation included) and one read-only one at a time. A request while its slot is taken is refused and reported, never queued. Each is bound to the identity (an approval also to the review) that started it, and has its own cancellation source, created before anything is dispatched and released when the work and the delivery of its cancellation have ended.
- Closing the window cancels reads and withdraws confirmations; a change being saved continues, and its outcome is notified. The latest 16 results are kept in memory.

## Shutdown

Management takes part in the tray host's coordinated shutdown ([desktop-tray.md](desktop-tray.md#shutdown)): accept nothing more; cancel operations (before any window is touched, and before the scheduler is stopped); close the confirmation and the window, each on its own; wait for operations within the host's bound (5 seconds from the request, at least 1 second after the scheduler's result). Work that ignores cancellation, such as a hanging file system, is reported (`TW984`, exit code 9, and for a change a message that it is not known whether it was saved); its late result opens, selects, runs, enables and publishes nothing, and is recorded as what it was. An atomic save that had begun is not undone and not reported as cancelled. Failures of the window never stop the scheduler's cancellation.

## Appearance and accessibility

Native window chrome; one fixed light and one fixed dark palette following the system's app mode (chosen when the window is activated), and the system colours in high contrast. Not configurable. Every status is text; colour only adds emphasis. Every text colour of both palettes has a contrast of at least 4.5:1 on its backgrounds (tested). All controls are reachable with the keyboard, have visible focus and an accessible name; access keys, F5 and Ctrl+F are available; changing texts are live regions. The list is virtualized and the window resizes from 820×560.

Only fixed resources and code-drawn shapes are used. Plugin text is bound to plain-text properties after `DisplayText`; there is no XAML, HTML, link, image or font from plugins, and no access key can come from plugin text.

## Diagnostic codes

| Code | Meaning |
| --- | --- |
| `TW524`, `TW525`, `TW526` | Source too large, not displayable, or in an encoding that cannot be shown faithfully ([trust-model.md](trust-model.md)). |
| `TW830`–`TW839` | Plugin preferences ([diagnostics.md](diagnostics.md)). |
| `TW931`, `TW932` | A plugin was approved; not approved. |
| `TW933`, `TW934` | An approval was revoked (or there was none); not revoked. |
| `TW935` | The source could not be shown for review, or its plugin was removed (and perhaps added again) while it was being read. |
| `TW936` | The result of an explicit approval check. |
| `TW984` | A management operation had not ended when the shutdown deadline elapsed. |
| `TW991` | The management window could not be shown. |
| `TW992` | A request was refused (another operation in progress, no current review, unknown preferences) or cancelled before it was saved. |
| `TW993` | An operation, or its cancellation, failed unexpectedly (exception type only). |
| `TW994` | The preferences cannot be read: every plugin is disabled. |
| `TW995`, `TW996` | A preference was saved; not saved. |
| `TW997` | The preferences were read again. |
| `TW998` | More plugins differ from the default than can be remembered in a session: every plugin was disabled, or an enable was refused. |

`TW945` (not confirmed), `TW975`/`TW976` (refresh requested/rejected) and `TW990` are shared with the tray.

## Limits

| Limit | Value |
| --- | --- |
| Reviewed source | 1 MiB read; 20,000 lines; 4,096 characters per line; 2,097,152 displayed characters; one at a time |
| Operations | 1 changing, 1 read-only |
| Windows | 6 in total (management: 1 and 1 confirmation) |
| List | the 500 tracked plugins, virtualized |
| Search | 128 characters |
| Operation results kept | 16 |
| Plugins disabled without being saved, remembered for a reload | 1,024 (further ones stay disabled, but no reload is possible) |
| Preferences | 1,024 records, 1 MiB; 4,096 exceptions in memory (then: everything disabled, or enabling refused) |

## Verification status

| Behaviour | How it is verified |
| --- | --- |
| Source text (encodings, marks, unambiguity, limits) | Automated (pure, seeded random texts). |
| Same-read review and fingerprint, path rules, limits, replacement while reading, approval of changed files | Automated on Windows with real files, including a program replacing the file continuously. |
| Preferences: format, strictness, bounds, links, locks, concurrency, failures | Automated on Windows with real files. |
| Disabled plugins never start (startup, reappearance, unknown preferences) | Automated: launches counted at the fake engine, and with a real scheduler, trust service, engine and helper process. |
| The capacity of the preferences in memory, at once for every tracked plugin: runs, actions, output, refreshes, returns | Automated: launches and cancellations counted at the fake engine, and against a model. |
| A newer disable during an enable, the unsaved list's capacity, cancelled and failed saves, recovery of unknown preferences | Automated with the real host, controller, view model and scheduler, and a fake store. |
| Reviews across removal and replacement (delivered separately, coalesced, not yet) | Automated, with equal revisions and with equal and other bytes. |
| Operations, identity binding, stale results, confirmations, preferences order, shutdown, ownership | Automated with the real host, controller, view model and scheduler, and fake windows and services. |
| The WPF window: XAML, bindings, plain text, virtualization, tabs, names, contrast, sizes | Automated on an STA thread; laid out, **never shown**. |
| Appearance on a desktop, real keyboard and screen reader use, high contrast, DPI changes, dark title bar, window activation | **Not verified manually.** |

## Limitations

- Not a sandbox. Reading source is not a security analysis; lookalike letters and obfuscated code are not detected, and code a script loads from elsewhere is not shown or fingerprinted.
- The file can change after the review; that is why approval checks it again. Between a launch-time check and the interpreter opening the file, the limits of [trust-model.md](trust-model.md) apply unchanged.
- Approval and preference stores are per user; another program running as you can change them.
- A review is not ended by the replacement of the plugin folder itself while its plugins stay tracked, or by a removal and return between two complete scans: the source shown is what was read, and the approval checks the file again.
- Preferences are not watched: a change made by another host is seen at the next start (or a reload while they were unknown).
- The preference and the approval store are separate files; there is no transaction across them, the scheduler and CLI processes.
- Files that cannot be shown faithfully must be approved with the CLI.
- No import, removal, bulk actions or editor. The status bar's settings are a window of their own, opened with **Status bar…** ([status-bar.md](status-bar.md#settings-window)); selecting, approving or disabling a plugin here does not change its place there.
