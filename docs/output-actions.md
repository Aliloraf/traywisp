# Output-driven actions

This document specifies how TrayWisp carries out the actions of plugin output (Phase 7): refreshes, URLs and programs requested by menu entries such as `Open | href=https://…`, `Run | shell=… param1=…` and `Reload | refresh=true`. The output format is specified in [output-protocol.md](output-protocol.md), the tray that offers the actions in [desktop-tray.md](desktop-tray.md).

**Status (Phase 7).** Implemented: the scheduler's action contract in `src/TrayWisp.Runtime/Scheduling` (`PluginScheduler.Actions.cs`, `OutputActions.cs`), the program launch in `src/TrayWisp.Runtime/Execution/PluginExecutionService.Actions.cs`, and the activation flow in `src/TrayWisp.Desktop/Tray/ActionCoordinator.cs`. Tested in `SchedulerActionTests`, `ActionAuthorizationTests`, `ActionCancellationTests`, `SchedulerActionIntegrationTests` and `CommandActionExecutionTests` (Runtime) and `OutputActionHostTests` and `UrlHandoffHostTests` (Desktop). No test ever opens a browser: handoffs go to a recording fake.

**Parsed actions are inert requests, not permissions.** An approved plugin can print any action, including one it copied from untrusted data. Carrying it out needs an explicit click, a current binding, an authoritative trust check and, for URLs and programs, your confirmation. **None of this is a sandbox:** a confirmed program runs as you, with all of your access.

**The status bar** (Phase 9, [status-bar.md](status-bar.md)) offers the same actions in its titles and menus. It creates bindings from the same snapshots and hands them to the same `ActionCoordinator`, so everything below, including *one external action at a time*, applies over tray and bars together.

**The JSON protocol** (Phase 10, [json-output-protocol.md](json-output-protocol.md#actions)) describes the same three actions in another notation (`{"type":"url",…}`, `{"type":"command",…}`, `{"type":"refresh"}`, with `refreshAfter` for `refresh=true`), checked by the same rules and parsed into the same types. Nothing below depends on the protocol. A title's visual is decoration: it has no action of its own, and it is not part of a binding. A new run is a new publication with new bindings, also when titles, visuals and actions are the same, and a binding of the earlier one is stale.

## Contents

- [Summary](#summary)
- [Provenance](#provenance)
- [Activation sequence](#activation-sequence)
- [Refresh actions](#refresh-actions)
- [URL actions](#url-actions)
- [Command actions](#command-actions)
- [Concurrency and the scheduler](#concurrency-and-the-scheduler)
- [Stale menus](#stale-menus)
- [Remaining races](#remaining-races)
- [Public API](#public-api)
- [Limitations](#limitations)

## Summary

| Action | Confirmation | Authoritative check | Effect | `refresh=true` |
| --- | --- | --- | --- | --- |
| `RefreshAction` | none | at activation: `CheckTrust(binding.Approval)`; and again at launch: the refresh run's launch-time check, requiring the bound approval | a refresh of the producing plugin through the scheduler | (is the action) |
| `UrlAction` (`href=`) | yes, every time | `CheckTrust(binding.Approval)` after the confirmation, on the thread and immediately before the handoff | `Uri.OriginalString` handed to the registered http/https handler | after a successful handoff, with an activation-time check of its own, if the binding is still current |
| `CommandAction` (`shell=`/`bash=`) | yes, every time | the launch-time `CheckTrustForExecution` with the bound approval, immediately before the launch | a direct, supervised launch of a fully qualified local `.exe` | after `Succeeded` only, with an activation-time check of its own made when the program has ended, if the binding is still current |

Nothing is ever activated automatically: not the first item, not a new item, not a title, not while rendering, opening a menu or restoring icons after an Explorer restart, and never from metadata.

## Provenance

`OutputActionBinding.Create(ScheduledPlugin plugin, MenuItem item)` binds an action to the exact publication it came from. It succeeds only when the plugin has published output and `item` is one of that output's own objects (a header title or a menu node at any depth, compared by reference), with an action. A binding records:

- the plugin identity (`PluginId`);
- the published output object itself (`PublishedPluginOutput`, internal), hence its run (`RunId`) and approval identity (`PluginApprovalIdentity`: root, identity, fingerprint, generation);
- the plugin's `ScheduledPlugin.LifecycleRevision`;
- the exact `MenuItem` and its `OutputAction`.

A binding is **current** (`PluginScheduler.CheckActionBinding`) only when, under the scheduler's lock: the scheduler is running and has not halted; the plugin is tracked (same root), not cleanup-blocked and `Eligible` (enabled, present, supported, approved, no trust check pending); its lifecycle revision is unchanged; its published output **is** the bound object (so no new run replaced it and nothing withdrew it); that output is publishable; and the entry's approval is the bound approval. Labels, line numbers, texts and executable strings are never used to identify an action.

Bindings are per plugin: changes of other plugins (new output, revocation, removal) never make a binding stale (tested). The global snapshot revision is not used.

## Activation sequence

1. **Click.** Only a click on an enabled entry with a command starts anything. The command is delivered on the UI thread after the menu has closed, and only while the icon is active (not during shutdown).
2. **One at a time.** The host refuses (`TW921`) and reports a click while another action, or its confirmation, is in progress; nothing is queued.
3. **Form checks.** The target must be supported ([URL](#url-actions), [program](#command-actions)); unsupported entries are already disabled in the menu.
4. **Binding check** before any user interaction: a stale menu never reaches a confirmation (`TW920`).
5. **Confirmation** (URLs and programs): see below. Closing or cancelling starts nothing (`TW945`). The confirmation is not remembered: there is no "always allow", and the next click asks again. It is not a substitute for approval.
6. **Authoritative check after the confirmation**, made against the scheduler's current state, because a confirmation can stay open while approvals or output change:
   - URL: `HandOffUrlActionAsync` is one operation on one thread-pool thread: binding check, `CheckTrust(binding.Approval)` on the host's trust service (a full rehash under the store lock), then, in one locked step, the binding and the cancellation again, and then at once the handoff. No authorization result is passed through the UI thread or queued ([URL actions](#url-actions)).
   - Refresh: `RequestActionRefreshAsync` makes the same check on the thread pool between two binding checks, and enqueues atomically with the second ([Refresh actions](#refresh-actions)).
   - Program: `RunCommandActionAsync` connects the caller's cancellation, then checks the binding and reserves the plugin atomically; the engine then validates the program and makes the launch-time check with the bound approval immediately before `Process.Start`, holding the check's lease until the program has ended.
7. **Denial invalidates at once.** If that check does not approve exactly the bound approval (revoked, reapproved under a new generation, content changed, unavailable), the action is refused (`TW930`) and the plugin's scheduler state is invalidated immediately (output withdrawn, runs cancelled, a fresh trust check requested), without waiting for the next reconciliation. A denial sets no trust status itself (the fresh check decides), and it withdraws nothing unless the plugin is still in the bound lifecycle: the tracked entry is the very one the binding was current for when the action began (an identity that was removed and discovered again is another entry, even if its revision, counted from zero, is the same) and its revision is the bound one. So a delayed result about an old approval generation or a removed plugin cannot affect a newer one. If the newer lifecycle holds exactly the denied approval, the order of that approval and the denial is unknown: one fresh check is requested, and it alone decides. Other plugins are never affected. A denial caused by incomplete discovery is not a revocation and changes no approval.
8. **Follow-up refresh** (`refresh=true`): requested only after an authoritative check of the bound approval made when the external action has ended, atomically with a binding check: an approval revoked, replaced or invalidated while the link was handed off or the program ran gives `TrustDenied` (and withdraws the output), even if the scheduler's cached state has not caught up. Never under another approval generation, never for another plugin, and never after the action was cancelled.

### Confirmation dialog

A WPF window titled "TrayWisp: open a link for a plugin?" or "TrayWisp: run a program for a plugin?", stating that TrayWisp is acting on behalf of a plugin, with read-only, selectable fields:

- **Plugin:** the canonical root-relative identity, escaped (`DisplayText.Identity`), never shortened; **Plugin folder:** the root.
- **Menu entry (from the plugin):** the label, marked as plugin-provided.
- **URL**, or **Program** and **Argument 1 … N** each in its own field (marked "(empty)" when empty), all escaped and never shortened or joined into a command line.
- Notes: that the program runs as you without a sandbox; that arguments are passed separately without a shell, but a program that is itself a shell or interpreter may treat them as commands; the 30-second limit, background execution and discarded output; whether the plugin will be refreshed afterwards.

Cancel is the default and Escape button; confirming needs a deliberate click.

## Refresh actions

`PluginScheduler.RequestActionRefreshAsync(binding, token)`:

1. Checks the binding; a binding that is not current is rejected without a trust check.
2. On a thread-pool thread, outside the scheduler's lock, makes the authoritative `CheckTrust(binding.Approval)`. This is the activation-time check. It never runs on the caller's (UI) thread.
3. In one locked step, checks the binding and the token again and enqueues a manual refresh bound to `binding.Approval`, so no state change can come between the last check and the enqueue.

It returns:

| Result | When |
| --- | --- |
| `Accepted` | A refresh is now pending, bound to `binding.Approval`. |
| `Coalesced` | A refresh was already pending; the requests merge. |
| `Stale` | The binding is no longer current (new output, invalidation, reapproval), before or after the trust check. |
| `TrustDenied` | The authoritative check did not approve exactly the bound approval. Nothing is enqueued, a pending action refresh is dropped, the output is withdrawn and a fresh check is requested (step 7 above). |
| `Cancelled` | The token was cancelled before the request was enqueued. |
| `Disabled`, `NotApproved`, `Uncertain`, `Unavailable`, `UnsupportedLanguage`, `CleanupBlocked`, `UnknownPlugin`, `NotRunning`, `ExecutionHalted` | As for `RequestRefresh`. |

The refresh then runs like any manual refresh, with every scheduler rule (global concurrency, one run per plugin, the minimum relaunch delay, failure backoff), and its launch-time check requires the bound approval: the activation-time check decides whether the request is accepted, the launch-time check authorizes the launch, and neither replaces the other. A pending action refresh is dropped by any invalidation of the plugin before it is dispatched (and, independently, at dispatch if the plugin's approval differs), so it can never run under a different approval generation (tested: reapproval while queued; a reapproval in the store that the scheduler has not noticed is denied by the launch-time check). A host refresh merged with a pending action refresh lifts the binding and keeps the host request's semantics. There is no refresh-all action. The host's own **Refresh now** is separate and uses the ordinary `RequestRefresh`.

## URL actions

Supported: absolute `http` and `https` URLs, as the parser already enforces. At activation, `OutputActionPolicy` checks again, from `Uri.OriginalString` (the text that is handed off):

- only printable ASCII, no white space, no `" < > \ ^ ` { | }`, and well-formed `%XX` escapes;
- the text itself starts with `http://` or `https://` (case-insensitive), parses as an absolute URI with scheme `http` or `https` and a non-empty host;
- **no user information**: URLs with embedded user names or passwords are refused (a Phase 7 restriction);
- `Uri.IsWellFormedOriginalString`, not a file or UNC URI.

The URL is never decoded, rewritten, completed, fetched or previewed, `Uri.ToString()` is never used, and escaped control characters such as `%0A` stay escaped. The handoff uses `ShellExecute` with the verb `open` through the operating system's registered http/https handler, on a thread-pool thread; this is the only use of `ShellExecute` in TrayWisp, and it accepts only a `ValidatedUrl`, which only `HandOffUrlActionAsync` creates, as the argument of its one call of the handoff. Nothing returns a `ValidatedUrl`, so there is no authorization that could be kept and used later. No file URLs, other protocol handlers, shell commands or approval data are ever involved, and nothing is sent to the destination by TrayWisp. A successful handoff (`TW950`) means the handler accepted the URL, not that a page loaded; a failure is `TW951` and requests no refresh.

**The handoff boundary.** `HandOffUrlActionAsync(binding, handoff, token)` calls the host's handoff itself, synchronously, on the thread that made the final check, with no lock held and at most once. Immediately before it, the binding (so the output, the plugin's eligibility and the scheduler's state) and the token are checked in one locked step, and the host's own handoff then enters the operating system only if the host has not begun to stop, exclusively with the host's stop: a handoff that has not begun when the host stops never begins, and one that has begun is known to have begun. It can block for as long as the shell does; it holds no execution slot, the scheduler's shutdown does not wait for it, and it **cannot be cancelled**: TrayWisp neither interrupts the call nor ends any browser process ([desktop-tray.md](desktop-tray.md#shutdown)).

## Command actions

### Supported targets

Phase 7 supports a deliberately narrow subset of SwiftBar/xbar commands:

- The executable must be an **explicit, fully qualified path on a local drive to an `.exe` file** (`ConfiguredExecutable`, the rule for configured interpreters): no bare names, no `PATH` lookup, no environment variables, no relative, drive-relative, UNC, device or alternate-data-stream paths, no `.bat`, `.cmd`, `.ps1`, `.com` or other scripts, no app execution aliases, no file associations.
- `terminal=true` is **not supported**: the entry is disabled, and the scheduler and engine refuse it too (`UnsupportedTerminal`); it is never silently run in the background. `terminal=false` and no `terminal` run in the background.

Before anything is started, the engine validates the file exactly as a configured interpreter: the drive type first, then every directory from the drive root down without following links (no reparse points, not offline or remote, final path equal to the path), then the short-name check, and only then the file itself (a regular local disk file, not a link or app execution alias, final path, `MZ`/`PE` header). A program **inside the plugin folder is refused**, as are interpreters there. Validation is not authentication: a valid path names a local Windows program, not a trustworthy one.

### Launch

- `UseShellExecute = false`, the validated final path, `ProcessStartInfo.ArgumentList` with the action's arguments in order (empty arguments and argument boundaries preserved; nothing joined, quoted by TrayWisp, expanded or interpreted), no shell, no elevation or `runas`, no window (`CreateNoWindow`), no automatic retry.
- Standard input is closed; standard output and standard error are redirected and drained with the engine's limits (1 MiB, 64 KiB); output beyond 1 MiB terminates the program (`Failed`). The output is **discarded**: it is not plugin output, never parsed into menus or actions, never shown or persisted, and nothing in it is activated.
- Working directory: the validated program's own directory. Environment: TrayWisp's environment with the same filter as plugin runs (interpreter startup and profiler variables removed, `PSExecutionPolicyPreference` kept); [execution-engine.md](execution-engine.md#environment).
- Timeout: **30 seconds** by default (`OutputActionPolicy.DefaultCommandTimeout`; the engine's 1 s to 5 min range), including the end of the output streams. A program meant to keep running (a GUI application, a server) is terminated at the timeout: intentional background programs are not supported.
- Supervision and cleanup are the engine's own (`PluginProcessRun`): a job object with kill-on-close assigned after the start, `Process.Kill(entireProcessTree: true)`, termination of processes left in the job after a normal exit (`DescendantsTerminated`), a bounded grace period and an honest cleanup status. The same limits apply ([security.md](security.md#process-tree-termination)).

No second process-supervision engine exists, and no public member takes an executable, arguments or `ProcessStartInfo`: the runner is reached only through `PluginScheduler.RunCommandActionAsync`, with the lease of an approved launch-time check of the producing plugin.

If the program is itself a shell (`cmd.exe`, `powershell.exe`), its arguments are interpreted by that shell. That is the plugin's request, within the plugin's trust; the confirmation shows the actual program and arguments.

### Outcomes

| Status | Meaning | Follow-up refresh |
| --- | --- | --- |
| `Succeeded` | Exit code 0 and cleanup confirmed (`Exited` or `DescendantsTerminated`). | yes, if `refresh=true` and the binding is still current |
| `NonZeroExitCode` | Exited with another code; cleanup confirmed. | no |
| `TimedOut` | Terminated at the timeout; cleanup confirmed. | no |
| `Cancelled` | Cancelled by an invalidation of the plugin, the caller or shutdown, before or while it ran. An already cancelled token reserves nothing. | no |
| `StartFailed` | `CreateProcess` failed; nothing ran. | no |
| `Failed` | Supervision or capture failed, or output exceeded 1 MiB; terminated, cleanup confirmed. | no |
| `CleanupIncomplete` | Cleanup could not be confirmed: processes may still run. | no |
| `UnsupportedTarget`, `UnsupportedTerminal` | Refused before anything started. | no |
| `Rejected` (`BindingStatus`: `Stale`, `Busy`, `NotEligible`, …) | The binding was not current or the plugin was busy. | no |
| `TrustDenied` | The launch-time check did not approve the bound approval; nothing started; the plugin is invalidated. | no |

The follow-up request (`FollowUpRefresh`) is made only after the program has ended and an authoritative check of the bound approval, which the action makes while it still holds its slot, cancelled with it: a revocation, reapproval or content change during the action makes it `TrustDenied`, a newer invalidation `Stale`, shutdown `NotRunning`. When the caller cancelled the action no refresh is requested, also if the program exited successfully anyway (the outcome is then still `Succeeded`). A newer publication cannot happen during an action, because the action reserves the plugin. Results contain statuses, exit code, cleanup, duration, the validated path and diagnostics codes; never output, standard error, arguments or environment values.

**Unconfirmed cleanup** is handled with the scheduler's existing registry: the incident is recorded before anything else, the plugin is blocked for the scheduler's lifetime (no run, refresh or action), one execution slot stays reserved, a `TW720` scheduler diagnostic and a `TW970` host diagnostic report that processes may remain, and the host additionally refuses every further program action until it restarts. Restarting does not prove that the processes ended; check them yourself.

### Cancellation

The caller's token is connected to the action **before** the action is reserved, outside the scheduler's lock:

| Cancelled | Effect |
| --- | --- |
| before the request, or before the reservation | nothing is reserved or changed |
| after the reservation, before the engine call | the engine is not called; the slot and the cancellation source are released. The worker also reads the token itself, so a callback that is delayed (another callback of the same token blocks) cannot let it through |
| between that decision and the engine call, or during validation and the launch-time check | the engine is called, or continues, with a cancelled token and starts nothing |
| while `CreateProcess` is under way | cannot stop the creation; the process is terminated at once |
| while the program runs | the program and its processes are terminated; unconfirmed cleanup is recorded as always |
| while a successful program's follow-up check runs | no refresh |

The token's callback only marks memory under the scheduler's lock and signals the attempt's own source with `CancelAsync`, so no cancellation callback ever runs under the lock and the caller's `Cancel` waits for none of them. The attempt's source is owned and released by the scheduler exactly as a run's ([scheduling.md](scheduling.md#cancellation-resources)). The registration is removed with `Unregister`, which does not wait for a running callback; a late callback finds an ended attempt and does nothing.

## Concurrency and the scheduler

A command action is reserved exactly like a run: it occupies one of the scheduler's execution slots (default 4) and the plugin's identity from the reservation until the engine has returned after cleanup. While it runs, the plugin's scheduled and manual runs wait (no overlap), another action of the plugin is `Busy`, and with no free slot an action is `Busy` instead of waiting. Invalidating the plugin (revocation, reapproval, content change, disabling, removal, root loss) cancels the action as it cancels a run; `StopAsync` cancels and awaits it within its bound and reports it as outstanding otherwise. `ScheduledPlugin.ActionRunning` shows it; the plugin's activity is `Running`.

The host adds one more rule: one external action (including its confirmation) at a time per host. URL handoffs do not use an execution slot. These guarantees hold within one scheduler instance in one host; CLI invocations are independent ([cli.md](cli.md#cli-runs-and-the-scheduler)).

## Stale menus

For the status bar's titles and menus, see also [status-bar.md](status-bar.md#clicks-and-menus): a title acts on the segment that was pressed, also when newer output with the same text is shown by then, and is refused as stale in that case.

An open menu can outlive the output it was built from. Its entries keep their bindings to the old publication, so clicking one after a new run, a revocation, a reapproval, a content change, disabling, removal or suspension does nothing except report `TW920` ("this menu entry belongs to output that has been replaced or withdrawn"). Confirmations that are open when such a change happens end the same way after you confirm. Consequence: for a plugin with a very short interval (for example `.1s.`), each run replaces the output, and an action whose confirmation takes longer than the interval is refused as stale; refresh actions, which need no confirmation, are unaffected unless a new run replaces the output before the click or during its check.

## Remaining races

- **Check to handoff.** A check cannot be made atomic with an operating-system call. A revocation, change or cancellation after the final check and before `ShellExecute` takes effect is not observed, and the URL is then opened once. Nothing is queued between the two, but no duration is promised: the thread can be suspended there, and the shell takes its own time.
- **Check to launch.** For programs, the launch-time check holds the plugin file and its directories open (so the plugin cannot change) until the program has ended, but the program's own file is validated by path and not held; it could be replaced between validation and `CreateProcess` by something able to write to its directory. A cancellation that arrives while `CreateProcess` is under way cannot stop the creation; the process is then terminated at once.
- **Post-start job assignment** and the other process-cleanup limits of the engine apply ([execution-engine.md](execution-engine.md#remaining-time-of-check-to-time-of-use-windows)).
- **Activation to launch of a refresh.** An approval that changes after the activation-time check is caught by the launch-time check (the run is denied) or by the invalidation that drops the pending request.
- **External approval changes** are seen by the action's own check; the tray's other state updates at the next reconciliation.

## Public API

In `TrayWisp.Runtime.Scheduling` (all results have internal constructors; every entry point takes a binding, never a path, URL, argument list or start information; the URL handoff is the only delegate any of them accepts):

| Member | Purpose |
| --- | --- |
| `OutputActionBinding.Create(ScheduledPlugin, MenuItem)` | Bind an action to its publication. |
| `PluginScheduler.CheckActionBinding(binding)` | `OutputActionBindingStatus` now, without a trust check. |
| `PluginScheduler.RequestActionRefreshAsync(binding, token)` | Authoritative check of the bound approval, then an atomic check and enqueue of a refresh under it. |
| `PluginScheduler.HandOffUrlActionAsync(binding, handoff, token)` | `UrlActionResult`: the final authorization and at most one call of `UrlHandoff` with a `ValidatedUrl`, as one background operation. |
| `PluginScheduler.RunCommandActionAsync(binding, timeout, token)` | `CommandActionResult` of one reserved, supervised program launch. |
| `OutputActionPolicy` | `IsSupportedUrl`, `IsSupportedExecutablePath`, `DefaultCommandTimeout`. |

## Limitations

- Not SwiftBar/xbar compatible for commands: no bare names, `PATH`, scripts or `terminal=true`.
- Programs are limited to 30 seconds and run without a window; long-running programs are terminated.
- Every URL and program action asks for confirmation every time.
- One action at a time per host.
- Homoglyphs and lookalike domains are not detected; read the exact URL and program in the confirmation.
- Validation of a program's path and format does not authenticate it.
- If a plugin copies untrusted data into its actions, TrayWisp cannot tell.
