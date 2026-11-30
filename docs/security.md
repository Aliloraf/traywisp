# Security model

TrayWisp's core job is to run scripts on your behalf, so its security model has to be stated plainly. This document describes the trust model, the discovery, output parsing, approval and execution safeguards that are **implemented**, and the safeguards that are still **planned**. **As of Phase 8, TrayWisp discovers plugin files, reads their metadata, parses plugin output text, records explicit approvals with an authoritative trust check, has an execution engine that runs an approved plugin under that check, and has a scheduler that refreshes approved plugins through that engine and reacts to changes. The `traywisp` command line exposes discovery, inspection, approval, revocation, trust checks, single runs through the engine, output validation and host diagnostics, and keeps a bounded local run history. A desktop tray host runs the scheduler and shows plugin output in the notification area, and carries out output-driven actions (refreshes, links, programs) only after an explicit click, a current binding to the exact output that produced them, an authoritative trust check and, for links and programs, a confirmation. Its management window shows a plugin's source with the fingerprint of exactly those bytes, and approves, revokes, enables, disables and refreshes plugins through the same services.** [Plugin discovery](#plugin-discovery-implemented), [Output parsing](#output-parsing-implemented), [Plugin approval](#plugin-approval-implemented), [Plugin execution](#plugin-execution-implemented), [Scheduling and hot reload](#scheduling-and-hot-reload-implemented), [Command-line interface](#command-line-interface-implemented), [Diagnostics storage](#diagnostics-storage-implemented), [Desktop tray host](#desktop-tray-host-implemented), [Plugin management](#plugin-management-implemented) and [Output-driven actions](#output-driven-actions-implemented) describe implemented controls. Everything under [Planned safeguards](#planned-safeguards) is not implemented yet. They are design commitments that later phases (see [roadmap.md](roadmap.md)) must meet or explicitly revise.

To report a vulnerability, see [SECURITY.md](../SECURITY.md).

## Trust model

- **A plugin is arbitrary code.** A plugin script runs as a normal process under your Windows user account, with the same access you have: your files, your network, your credentials stored for your account, and the ability to start other programs. Running a plugin through TrayWisp is equivalent to running the script yourself.
- **Approval is consent, not containment.** TrayWisp does not run a plugin until you approve it, and checks the approval again immediately before every run. Approval only records that you chose to trust that script. It does not restrict what the script can do. **User approval is not sandboxing.**
- **TrayWisp does not sandbox plugins.** See [Process isolation limitations](#process-isolation-limitations).
- **Plugin output is untrusted data.** Even an approved plugin may print content it fetched from elsewhere, such as web pages or API responses. TrayWisp will treat output as data to display, never as code to evaluate, except for the explicit action features described below, which run with the plugin's own trust.

Only install plugins you have read or whose author you trust, just as you would for any script.

## What TrayWisp aims to guarantee, and what it does not

TrayWisp aims to:

- Run a plugin only after you have approved it, with the approval check applied on every execution path.
- Avoid adding shell interpretation of its own to plugin launches and output-driven actions.
- Bound how long each plugin run lasts and how much output TrayWisp captures from it.
- Attempt to terminate a plugin's processes when a run times out or is cancelled.

TrayWisp does **not**:

- Sandbox plugins or restrict their access to files, the registry, the network or other processes.
- Guarantee that the content you approved is exactly the content that runs (see [Plugin approval](#plugin-approval-implemented)).
- Guarantee that every process a plugin starts is terminated (see [Process-tree termination](#process-tree-termination)).
- Undo anything a plugin has already done.

## Plugin discovery (implemented)

Discovery (Phase 1, specified in [plugin-format.md](plugin-format.md#discovery)) treats the plugin directory and everything in it as untrusted input:

- **No execution.** Discovery never starts a process or interpreter, never evaluates script content, and never resolves interpreters. A discovered plugin is neither approved nor runnable.
- **Read-only.** Candidate files are opened for reading only, with sharing that does not block other programs. Nothing is created, written, deleted, renamed, locked exclusively or re-permissioned. A test checks hashes, timestamps and attributes before and after discovery.
- **Bounded.** At most 64 KiB + 1 byte is read per file. Directory depth (8), entries enumerated (10,000, one budget for the whole scan, charged at listing time) and candidates (500) are capped by default. Metadata parsing caps tag count (128), value length (1,024) and tag-name length (64), and uses neither regular expressions nor an XML parser.
- **Inert metadata.** Metadata is read only from comment-shaped lines, in the comment syntax of the plugin's language, so ordinary code lines cannot supply it. The parser is line-based, not a tokenizer: a comment-shaped line inside a multi-line string literal can supply tags. Metadata is therefore untrusted descriptive text. It never establishes identity or approval. Values are opaque text: no entity expansion, no DTDs, no URL fetching or validation, no control characters.
- **Safe diagnostics.** Messages never repeat metadata values. File names, paths and system messages in them are length-limited, invisible or reordering characters are escaped, and literal backslashes are doubled so they cannot imitate escapes. `PluginDiagnostic.ToString()` escapes and bounds the raw `Path` the same way.
- **No link following.** Symbolic links, junctions and other reparse points are skipped, and a root that is itself a reparse point is refused. Each directory and file is re-checked immediately before it is listed or opened, and is skipped if it has turned into a link, a remote-storage entry or a different kind of entry. It is checked again after it is listed or read, and the result is discarded on the same conditions.
- **No remote fetches.** Entries marked offline or recall-on-access (cloud placeholders, hierarchical storage) are not read, and a root marked this way is not listed, because doing so could trigger a download.
- **No ambiguous identities.** Plugin files or directories whose names differ only by case are all excluded before anything is read. A locked or broken twin therefore cannot let the other one be selected. A directory whose listing was cut off by the entry budget contributes nothing, because an unseen entry could be a case variant.
- **No spoofed names.** File and directory names containing Unicode bidirectional controls, which can disguise an extension, are rejected.
- **Failure isolation.** Unreadable, locked, vanished or malformed files produce diagnostics and do not stop discovery of other plugins. A scan in which a plugin's state could not be determined is marked incomplete.
- **No arbitrary executables.** Only `.ps1`, `.py`, `.js`, `.sh`, `.bat` and `.cmd` files are candidates. `.exe` and other binaries are ignored.

Limitations. These checks are **not a complete security boundary**:

- **Races.** The pre-use and post-use re-checks narrow, but do not eliminate, link-swap races (TOCTOU). They are path-based: an entry swapped for a link just after the pre-use check and back before the post-use check, or a parent directory replaced by a junction during the scan, can make discovery read up to 64 KiB of a file outside the root. Closing this fully needs handle-relative opens, which .NET does not provide. Nothing is executed or written as a result. See [plugin-format.md](plugin-format.md#security-limitations).
- **Ancestors and hard links.** Only the root itself is checked for being a reparse point, not its parent directories. Hard links to files elsewhere on the volume cannot be distinguished from ordinary files.
- **Lookalike names.** Identity comparison approximates NTFS case-insensitivity. Homoglyphs and zero-width characters in file names, and format characters in metadata values, are not filtered. Display surfaces must account for them.
- **Incomplete scans.** A plugin missing from an incomplete scan may still exist. The scheduler (Phase 5) keeps such a plugin as *uncertain* instead of removing it, and nothing ever revokes an approval because of absence (see [Scheduling and hot reload](#scheduling-and-hot-reload-implemented)).

## Output parsing (implemented)

The output parsers (the text format of Phase 2, specified in [output-protocol.md](output-protocol.md), and the JSON protocol of Phase 10) treat plugin output as untrusted data, even from an approved plugin:

- **Inert.** Parsing never evaluates, expands or executes anything, and never touches the file system, network, clock or environment. `CoreIsolationTests` checks the compiled Core assembly for such references.
- **Actions are requests, not permissions.** A command is an executable plus an explicit argument list, never a shell command line. `shell` and `bash` are just names for the executable. URLs are limited to `http` and `https`. `refresh` only ever means the producing plugin. Nothing is resolved, checked for existence, opened or launched. Every action must pass the [trust checks](#trust-checks-on-every-execution-path) and execution safeguards when it is activated (implemented in Phase 7, see [Output-driven actions](#output-driven-actions-implemented)).
- **Fail closed (text).** Malformed syntax, duplicated or conflicting action parameters, unknown parameters on action lines and unsupported behavioural parameters (`alternate`, `key`, `webview`, …) suppress the whole action, including its refresh request. A parsed action is never partial. An invalid `disabled` value disables the item. A disabled item or an item with a submenu exposes no action.
- **Bounded.** Input length, lines, line length (text), structural depth (JSON), titles, menu nodes, depth, parameters, value length, arguments and diagnostics are capped. Output that exceeds a global cap, including a single over-long physical line, exposes no menu and no action. Problems confined to one item or parameter only drop that item, ignore those parameters or suppress that action. Processing is linear and uses no regular expressions.
- **Incomplete output exposes nothing.** A cut can leave syntactically valid but different values (`param1=document.txt` cut to `param1=doc`), and the parser cannot detect this. A caller that passes `isTruncated: true` gets a failed result (`TW405`) with no menu and no action. The parser never infers truncation, for example from a missing final line feed, so the execution engine reports every incomplete capture and never passes truncated stdout as complete input.
- **Streaming is rejected.** A SwiftBar `~~~` streaming delimiter fails the whole parse (`TW416`), so actions from earlier frames can never be shown alongside later ones.
- **Display text is sanitized.** Control characters (including terminal escape sequences and a lone CR), line separators and invalid UTF-16 become U+FFFD, and directional formatting characters are removed. Action values containing them are rejected. Labels and tooltips made only of invisible characters (white space, format characters, default-ignorable code points such as Hangul fillers and variation selectors, and U+2800) are dropped. This is a best-effort safeguard, not a guarantee that every font renders every accepted label visibly.
- **Strict URL syntax.** URLs must be well formed (`Uri.IsWellFormedOriginalString`), use only characters RFC 3986 allows, have valid two-digit percent escapes, and have no user information or rewritten hosts. Raw `|`, spaces, backslashes and control characters are rejected. Percent escapes, including escaped control characters such as `%0A`, are kept exactly as written and never decoded by the parser; future code must hand off `Uri.OriginalString`, never `Uri.ToString()`.
- **The JSON protocol is explicit and strict** (Phase 10, [json-output-protocol.md](json-output-protocol.md#security)). Only an exact first line selects it; nothing is guessed, and marked output that is rejected is never reinterpreted as text. The first problem (malformed JSON, a repeated name in any spelling, an unknown name, a wrong type, an unpaired surrogate, an exceeded limit, an unacceptable action or visual) rejects the whole document, so no partial menu or action can appear. Actions go through the text parser's own checks; there are no new action types. Nothing of the document is kept except the decoded model, whose visuals count against the output budget, and diagnostics repeat nothing of it.
- **Visuals are inert and fixed.** A title's icon is one of a fixed set of shapes drawn in code; no image, font, SVG, address, file or markup is loaded or interpreted. Visuals are bounded, take no input, have no action, stay inside their title's place and colour, and never use TrayWisp's glyph, outline or accent colour. They are decoration and no statement by TrayWisp: a `check` or `warning` icon is the plugin's.
- **Parsing is not authorization.** A complete parse only says the text is syntactically acceptable. It never authorizes running a command, opening a URL or refreshing a plugin.
- **Safe diagnostics.** Messages never repeat labels, URLs, executables or argument values, so logging them does not leak plugin output.

Limitations: homoglyphs, zero-width characters inside visible text and lookalike domains are not detected; display surfaces should show the exact URL or command behind an action. If a plugin passes untrusted data (for example an API response) into its own action parameters, the parser cannot tell.

## Plugin approval (implemented)

Approval (Phase 3, specified in [trust-model.md](trust-model.md)) records explicit consent and provides the one trust check that execution will use:

- **Pending by default.** Newly discovered plugins have no approval and are `PendingApproval`. Discovery, metadata, successful parsing, file existence, timestamps and earlier approvals never authorize anything. There is no implicit, wildcard, directory-wide or author-based approval.
- **Bound to root, identity and content.** An approval is bound to the normalized **plugin root**, the plugin's **identity** (its root-relative path, see [plugin-format.md](plugin-format.md#identity)) and the SHA-256 of the **entire raw file**. The identity alone is not enough: the same relative path under another root is a different plugin.
- **Explicit approval of reviewed content.** `Approve` requires the fingerprint the user reviewed. Under the store lock it validates the path again and rehashes the file immediately before saving, and refuses if the content differs. A caller-supplied hash is never taken as proof of the file's content.
- **One authoritative check.** `PluginTrustService.CheckTrust` reads the persisted approval and hashes the complete current file under the store lock every time. Only `Approved` permits execution. Nothing is cached. An approved decision also returns `ValidatedFilePath`, the exact file (with its on-disk spelling) that was validated and hashed; execution must launch that path from the immediate check, never a path rebuilt from the case-insensitive identity.
- **Invalidation.** When a check, or an approval request, observes different content, the obsolete approval is removed persistently and is not restored if the old bytes return. Explicit reapproval is required. A rejected approval request does not preserve an obsolete approval. Missing, locked, unreadable, oversized or unsafe files deny the plugin at that moment but are not treated as a change, so their approval is kept. Absence from discovery results never removes an approval.
- **Unsaved invalidations.** If the removal cannot be written, the service instance that observed the change keeps denying that approval, even if the old bytes return, and retries the removal. This memory is bounded and only denies, but it exists only in that instance: other instances, other processes and a restarted TrayWisp see the old approval in the store. Hosts must therefore use one long-lived trust service per store. See [trust-model.md](trust-model.md#unsaved-invalidations).
- **Stale output.** Each approval has a random generation. Revocation followed by reapproval, even of the same bytes, creates a new one, and `CheckTrust(approvalIdentity)` rejects identities that are no longer current. Output-driven actions will be checked this way.
- **Conservative paths.** Only local drive paths are supported. Relative, drive-relative, UNC, device-namespace and alternate-data-stream paths are rejected, as are reparse points, offline or cloud placeholders, hidden or dot-prefixed entries, case collisions, case-sensitive ancestors of the root, short-name and `subst` aliases, and network drives. Each component is opened without following links, checked through its handle and held open, and the file's final path is verified with `GetFinalPathNameByHandle`.
- **Bounded, strict, atomic store.** Approvals live in a versioned JSON file under `%LOCALAPPDATA%\TrayWisp\trust`, read strictly and all or nothing (unknown fields, duplicates and invalid values reject the whole store, which is then never partially trusted or silently replaced), synchronized between processes with a lock file, and replaced atomically through a flushed temporary file in the same directory. The store directory is held open during each operation; the lock, store and temporary files must be single-link regular files at their configured paths; case-sensitive store directories are rejected; and the directory's final path is checked again before publication. Roots and identities that are not well-formed UTF-16 are rejected, so every stored string reads back exactly.
- **Bounded.** 16 MiB per plugin file (never partially hashed), 4 MiB and 4,096 records per store, 10,000 directory entries per validation, 64 diagnostics per result, a bounded lock wait.

Limitations (details in [trust-model.md](trust-model.md#security-guarantees-and-limitations)):

- **Time of check to time of use (TOCTOU).** TrayWisp checks the hash, but the interpreter opens and reads the file by path on its own. During a trust operation, TrayWisp holds the file and its directories open so they cannot be changed or renamed. Public trust operations release them when they return; the execution engine re-checks immediately before every launch and keeps them held until the run ends (see [Authorization lease and remaining races](#authorization-lease-and-remaining-races)). This narrows the window but does **not** eliminate it. The validated path only guarantees that the launched path names the file that was checked. Read an approval as "this content was trusted when it was checked", not as a guarantee that exactly this content runs.
- **Memory-mapped writers.** A process that mapped the plugin file for writing before the check can change it despite the sharing mode, also during hashing.
- **Unsaved invalidations across instances.** An invalidation that could not be written is unknown to other service instances, other processes and later sessions. If the old bytes are restored before it is saved, they approve the old approval.
- **Same-user tampering.** The approval store is an ordinary file in your profile. Any program running as you can edit it. It is not signed or encrypted. The store directory is held during an operation, but its ancestors are not, and a short window remains between the last directory check and the rename that publishes an update. Approval detects unnoticed changes to plugins. It does not defend against malware already running as you.
- **Hard links.** Hard-linked plugin files are accepted (changes through another link are still detected by the hash). Hard-linked store and lock files are rejected.
- **Scope of the hash.** It covers only the plugin file. It does not cover modules the script imports, files it reads, the interpreter, or anything the script downloads. An approved script can still change its behaviour through any of those.
- **Not network isolation.** Only what Windows reports as remote (UNC paths, network drives) is rejected. A local-looking volume backed by network storage is not detected.
- In practice, anyone who can write to your plugin directory can usually run code as you anyway, so these risks matter most when that directory's permissions are weaker than expected (see [Plugin directory](#plugin-directory)).

## Plugin execution (implemented)

The execution engine (Phase 4, specified in [execution-engine.md](execution-engine.md)) is the only code that starts plugins. The scheduler (Phase 5), `traywisp run` (Phase 6) and the tray host's command actions (Phase 7, through an internal entry point that keeps the same lease rule) call it.

### Trust checks on every execution path

- `PluginExecutionService.RunAsync` is the single public way to run a plugin. It calls the authoritative trust check (`CheckTrust` semantics, through the internal `CheckTrustForExecution`) **immediately before every launch** and starts a process only when it returns `Approved`. Pending, changed, stale, unavailable, unsafe, store-unavailable and unsupported-platform outcomes, and the service's unsaved invalidations, start nothing. Tests observe process creation to verify this, not only the returned status.
- It launches exactly the `ValidatedFilePath` of that check, never a path rebuilt from the identity, a discovery result or a caller, and associates the run's output with that check's approval identity.
- The internal process runner requires the lease that only an approved check produces. No public member exposes processes, start information, command lines or interpreter arguments. There are no overrides or force-run flags.
- The engine uses the host's long-lived `PluginTrustService`, so unsaved invalidations keep being enforced.

Scheduled runs and hot reload (Phase 5) go through this engine, with the approval generation each run was selected under (see [Scheduling and hot reload](#scheduling-and-hot-reload-implemented)), and so do CLI runs (Phase 6, see [Command-line interface](#command-line-interface-implemented)). Manual and action refreshes from the tray go through the scheduler and therefore through it (Phase 7); the management interface must too (Phase 8). Output-driven actions are checked with the producing output's approval identity when activated ([Output-driven actions](#output-driven-actions-implemented)). If an override is ever added, for example a one-off CLI run of an unapproved plugin, it must be an explicit per-invocation user action and be recorded in diagnostics. Disabling or revoking a plugin must cancel its in-flight runs; the engine supports cancellation, the host must request it.

### Process launch: explicit arguments, not shell command strings

These are two different things, and TrayWisp only does the first:

- **Launching an interpreter directly with explicit arguments.** TrayWisp starts the interpreter executable, such as `pwsh.exe` or `python.exe`, by its fully qualified path, and passes fixed options and the script path as separate arguments (`ProcessStartInfo.ArgumentList`, `UseShellExecute = false`). There is no `cmd.exe`, no PowerShell `-Command` string, no `-ExecutionPolicy Bypass` and no string concatenation. Spaces, quotes and characters such as `&` or `|` in paths are therefore not interpreted by a shell (tested with the argument vector the child actually receives).
- **Evaluating shell command strings.** Passing a constructed string to `cmd.exe /c`, `powershell -Command` or `sh -c` makes the shell parse it, so any untrusted fragment becomes code. TrayWisp does not do this for plugin launches or for output-driven actions.

Caveats:

- On Windows, a process receives one command-line string. .NET serializes the argument list using the standard quoting conventions, and the target program parses it again. PowerShell, Python and Node.js follow the standard rules and receive the intended arguments. `cmd.exe` and batch files parse differently, which is one reason batch execution stays deferred.
- The interpreter executes the script itself. That is the plugin's code, covered by the trust model above, not a shell-injection issue.

Further rules:

- Interpreters are resolved deterministically to validated, fully qualified local paths: an explicitly configured path (no fallback when invalid), PowerShell 7's installation folder, validated PATH directories, the system directory. Relative, empty, remote, device and alias PATH entries, the current directory, plugin-local interpreters, links, app execution aliases and files that are not Windows programs are never used. The resolved path and its source are in every result. **Resolution is not authentication**: PATH directories and installed interpreters are part of your trusted environment.
- Plugins, their metadata and their output can never choose the interpreter or add interpreter options.
- The working directory is the script's directory. The environment is the TrayWisp process's environment minus documented interpreter startup, import-path and profiler variables (`PYTHON*`, `NODE_*`, .NET startup hooks and profilers). This filter is not a sandbox.
- PowerShell execution policy is **not** a security boundary, as Microsoft itself documents. TrayWisp neither relies on it nor bypasses it, and neither tightens nor weakens it: an inherited process-scope policy (`PSExecutionPolicyPreference`) is passed on unchanged, so a restrictive process-level policy still applies to plugins. TrayWisp never passes `-ExecutionPolicy`, never uses `-Command` wrappers and never changes a policy.
- Interpreter candidates are validated in order: syntax, then the drive type, then every directory from the drive root down (no links, not offline or remote), and only then the candidate file, so nothing below an unsafe directory is opened. PATH is cut only between complete entries. Validation narrows races; it is not file system isolation (see [execution-engine.md](execution-engine.md#candidate-validation)).

### Execution timeouts

- Every run has a timeout: 30 s by default, between 1 s and 5 min. It includes the end of both output streams, so a background process that keeps a pipe open cannot make a run wait indefinitely.
- Completion, the deadline, cancellation and failures are decided by the monotonic time at which each was observed, not by when TrayWisp's supervising code resumes: a run that completes after its deadline is never published, and a cancellation observed first is never lost (see [execution-engine.md](execution-engine.md#timeout-and-cancellation)).
- When a run times out, it is terminated (see [Process-tree termination](#process-tree-termination)) and reported (`TW633`). A per-plugin timeout setting is planned with scheduling.

### Bounded output

- Captured stdout is capped at 1 MiB and stderr at its last 64 KiB, by bytes actually read. Exceeding the stdout limit terminates the run and rejects its output.
- Truncated or otherwise incomplete stdout (byte limit, timeout, cancellation, read failure) is passed to the parser with `isTruncated: true`, so it produces no menu and no action. It is never passed as complete input.
- Stdout is decoded strictly (UTF-8, or UTF-16 with a byte order mark). Malformed bytes reject the output instead of becoming different text, arguments or URLs.
- Output is published only for a run that exited with code 0, was captured completely, decoded and parsed. A failed or denied run never exposes a menu or an action.
- The stderr text kept for diagnostics is bounded (100 lines of 500 characters) and sanitized.
- These limits protect the host from memory exhaustion and UI stalls caused by runaway or malicious output. They do not limit what the plugin itself does.

### Cancellation

- Runs accept a cancellation token. Cancellation before the launch prevents it; afterwards, it terminates the run. A cancellation that arrives while the process is being created cannot stop the creation, so the process is then terminated at once.
- The scheduler (Phase 5) requests cancellation of a run when its plugin is disabled, revoked, reapproved, removed or changed, and when the scheduler stops; the same plugin never has overlapping runs, and a global concurrency limit (default 4) bounds the number of runs. Requested cancellation is not completion: a run keeps its slot until the engine has ended it.

### Process-tree termination

Terminating a plugin's process tree is a **best-effort** safeguard, not an unconditional guarantee. When a run is stopped, TrayWisp terminates the run's Windows job object and calls `Process.Kill(entireProcessTree: true)`, then waits a bounded 5 s for the process to exit, its output pipes to close and the job to empty, and reports what it could confirm. A cleanup that cannot be confirmed is reported as `CleanupIncomplete`, because processes may still be running, and no output is published.

A run owns the processes tracked in its job. After the interpreter exits by itself, processes it started that are still in the job are terminated, their exit is confirmed (`TW652`), and an unconfirmed cleanup, including a job that cannot be queried, is `CleanupIncomplete`. Ordinary plugin runs do not support intentional persistent background processes. Kill-on-close is never cleared. Once a process has been started, a failure to set up its supervision (streams, capture, exit monitoring) terminates it and is reported as `SupervisionFailed`; a failed exit monitor is never taken as proof of exit.

The job object (one per run, `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`, no breakaway) catches descendants whose parent has already exited, and terminates the run's processes when it is closed, including if TrayWisp exits abnormally. Limitations:

- The process is assigned to the job **after** `Process.Start` returns. Anything it starts before that is not in the job, so it is neither tracked nor cleaned up after a normal exit. Closing that window needs a native launcher that creates the process inside the job; that is deferred. A post-start job is not complete containment.
- Without a job (assignment failed or unavailable), descendants that released the output pipes are untracked: nothing is confirmed about them.
- If the assignment fails, this is reported and only `Process.Kill(entireProcessTree: true)` applies. That call finds descendants from parent-child relationships that exist at the time, so processes whose parent has exited, or that are created during termination, can be missed.
- Processes started outside the plugin's process tree are not descendants and are not in the job. Examples are tasks started through Task Scheduler, services, COM or WMI, or work handed to an application instance that is already running.
- Processes running elevated or under another account may not be terminable.
- Termination is abrupt. The plugin gets no chance to clean up, so temporary files, locks or partially written files may remain.
- A job does not restrict file, registry or network access, and TrayWisp sets no resource limits.

See [execution-engine.md](execution-engine.md#process-cleanup) for details and the investigation.

### Authorization lease and remaining races

During a run, the checked plugin file and the directories on its path inside the root are kept open, so the file cannot be written, replaced, renamed or deleted, and the directories cannot be renamed or deleted, until the run ends. The trust store is not locked during the run. Memory-mapped writers, imported modules, the interpreter, ancestors of the root and same-user malware are not covered. See [execution-engine.md](execution-engine.md#remaining-time-of-check-to-time-of-use-windows).

### Execution diagnostics

- Each result records the start time, monotonic duration, exit code, termination reason, capture and truncation state, cleanup outcome, the resolved interpreter and a bounded, sanitized stderr tail, with stable codes `TW600`–`TW699` next to the unchanged trust and parser diagnostics.
- Diagnostics never contain environment variable values, credentials, script content, stdout or arbitrary exception messages. The stderr tail can contain whatever a plugin prints, including sensitive data; treat it like the plugin's own output.
- The engine keeps diagnostics in memory and returns them. Since Phase 6 the CLI stores a structured summary of each of its runs locally, without output, standard error or messages (see [Diagnostics storage](#diagnostics-storage-implemented)). Nothing is ever sent.

## Scheduling and hot reload (implemented)

The scheduler (Phase 5, specified in [scheduling.md](scheduling.md)) decides only *when* the engine is asked to run a plugin. It adds no execution path of its own:

- **No new authorization.** Every launch goes through the engine's launch-time trust check and lease. The scheduler's own trust observations (including a cached `Approved`) decide only whether it asks; they never authorize. Every trust check uses the engine's own long-lived trust service, so a scheduler cannot check one store and launch through another, and unsaved invalidations stay effective.
- **Approval generations.** A run is launched only if the current approval is exactly the one it was selected under; a revocation and reapproval in between (even of the same bytes) makes the launch-time check deny it.
- **Publication.** Output is published only for a successful, still-current run after a fresh `CheckTrust` of its approval identity, committed atomically with the check that no invalidation (revocation, reapproval, content change, disabling, removal, uncertainty, shutdown) superseded the run. A failed run, an unavailable store or any trust denial withdraws earlier output; while a plugin's presence, its root or its trust is unresolved (incomplete scan, root unavailable or replaced), its output is withheld until a fresh check confirms it. Actions stay inert, and activating one later still needs `CheckTrust(approval)`.
- **Stale results.** Late completions of cancelled or superseded runs cannot publish, restore, re-enable, reschedule or unblock anything; a run superseded before the engine was called starts nothing. Trust observations are versioned per plugin, so an approval observed before a newer denial was applied can never restore eligibility.
- **Absence is not removal.** Only a complete scan removes a plugin; approvals are never revoked or pruned because a plugin is missing, unsafe or inaccessible, or because the root became unavailable or was replaced (those suspend plugins and cancel their runs; the trust service's check decides). A renamed plugin is a new plugin without the old approval or output.
- **Hints, not facts.** File system notifications only trigger debounced rescans and trust checks; names they report are never opened, launched or trusted. Metadata, timestamps, sizes and notifications never prove that content is unchanged or approved; only the fingerprint does.
- **Incomplete cleanup.** A plugin whose run's process cleanup could not be confirmed is never launched again by that scheduler instance (whatever happens to its approval, enabled state or presence), and each such incident permanently reserves one execution slot. If an incident cannot be recorded, the scheduler launches nothing more. This protection is in memory: a restarted TrayWisp cannot prove those processes ended, so an operator must check.
- **Bounded.** Concurrency, tracked plugins (500), cleanup incidents, watcher hints, diagnostics, run summaries, retained output (32 MiB estimated) and the shutdown wait are bounded; there is no unbounded queue, no task per plugin or notification, and no polling.
- **Within one instance.** The no-overlap and concurrency guarantees hold for one scheduler instance; hosts create one per plugin root.

Limitations: changes made by other processes to the trust store, and changes a watcher missed, are found by periodic reconciliation (30 s by default), not instantly; a run already authorized keeps running until its cancellation takes effect; and the Phase 4 limits (time-of-check windows, post-start job assignment) are unchanged. See [scheduling.md](scheduling.md#remaining-limitations).

## Command-line interface (implemented)

The `traywisp` command line (Phase 6, specified in [cli.md](cli.md)) is an orchestration layer over the services above and adds no execution or trust path of its own:

- **No new authorization.** `run` uses `PluginExecutionService.RunAsync` and its launch-time check; there is no force flag, no automatic approval, no wildcard or implicit plugin selection, no plugin arguments and no shell. `approve` requires the fingerprint the user reviewed and lets the trust service rehash the file before saving; inspection, listing, status and validation never approve. Only the named plugin runs, never a scheduler or other plugins.
- **Output after a fresh check only.** A run's output is shown only after `CheckTrust(result.Approval)` on the same trust service confirms it; otherwise it is withheld from text and JSON alike. Output actions are displayed as inert data, never executed, opened or resolved.
- **Validation first.** The complete command line is validated (exact options, `PluginId`, `ContentFingerprint` and `PluginRoot` syntax, numeric ranges, argument limits) before anything touches the file system; then roots and storage directories are validated read-only in the drive → directory chain → short-name order before they are used. Nothing creates the plugin root. Storage must not overlap the plugin root.
- **Terminal safety.** All untrusted text is escaped for display (control and format characters, bidirectional controls, separators and lone surrogates become `\uXXXX`), shown after fixed labels on single lines and bounded; JSON output is ASCII and has a fixed, versioned schema without exception details. Lookalike characters are not detected.
- **Bounded input.** `validate-output` reads at most 1 MiB + 1 byte from redirected standard input and refuses an interactive console.
- **Read-only diagnosis.** `doctor` starts no script or interpreter, creates nothing and does not read or lock the trust store; it says which conditions it did not check (interpreter authenticity and version, PowerShell execution policy, store content).
- **Cancellation without abandonment.** Ctrl+C cancels through the engine, which terminates the run; the CLI waits for the cleanup result and reports incomplete cleanup prominently.

Limitations: separate CLI invocations are not coordinated by the scheduler's per-instance guarantees (two invocations can run the same plugin concurrently; an incomplete-cleanup block does not carry over to the next invocation), each invocation has its own trust service (so an unsaved invalidation is forgotten when it exits), and the time-of-check windows of the engine are unchanged. See [cli.md](cli.md#cli-runs-and-the-scheduler).

## Diagnostics storage (implemented)

The run history (Phase 6, specified in [diagnostics.md](diagnostics.md)):

- **Local only.** One file under `%LOCALAPPDATA%\TrayWisp\diagnostics` (or the configured data directory). Nothing is uploaded, sent or analysed; there is no telemetry.
- **Summaries, not content.** Statuses, exit codes, durations, byte counts, cleanup outcome, publication decision and diagnostic codes. Never output, labels, actions, standard error, script content, environment variables, credentials, interpreter paths, command lines, messages or the root's path. The plugin identity and a root identifier (a truncated hash, not anonymous) are stored.
- **Bounded and strict.** At most 200 records and 1 MiB, enforced on bytes actually read and before every write, oldest records removed first; strict, versioned, all-or-nothing parsing; an invalid or unsupported file is reported and never overwritten.
- **Safe storage.** Its own lock file (never the approval store's), atomic same-directory replacement, and the trust store's path rules (no links, aliases, remote or case-sensitive directories; single-link regular files).
- **Never an authorization.** A record never permits or blocks a run, and a failed write never changes a run's result or exposes withheld output.

## Desktop tray host (implemented)

The tray host (Phase 7, specified in [desktop-tray.md](desktop-tray.md)) is an orchestration and presentation layer and adds no execution or trust path of its own:

- **One scheduler, one trust service.** It validates its whole configuration first (unsafe folders fail closed; nothing is created), then builds one trust service, one execution service and one scheduler, so every run and every action is checked by the same long-lived trust service. It never creates a second scheduler, watcher, timer or trust cache, never calls the engine for refreshes, and never treats snapshot data (including observed approvals and published output) as authorization. Scheduler faults and halts fail closed.
- **No automatic activation.** Rendering, opening a menu, new output, title changes, Explorer restarts and metadata never activate anything.
- **Untrusted text.** Plugin text reaches only plain-text properties; invisible, reordering and control characters are escaped for identities, paths, URLs and arguments; menu mnemonics are escaped; TrayWisp's own controls are drawn distinctly (glyph, bold) and never produced from output. Lookalike characters are not detected.
- **No plugin images.** Icons are drawn in code; nothing is loaded from plugins, metadata, files or URLs.
- **Single instance per user and session**, without IPC.
- **Bounded:** 64 plugin icons, lazily built and bounded menus, at most four windows (six with plugin management), 127-character tooltips, at most one queued UI delivery, 64 in-memory host diagnostics, one action at a time.
- **Honest shutdown:** one bounded shutdown; cancellation is signalled before any native teardown, and no failed native step can prevent it; outstanding work, unconfirmed cleanup, failed steps and a URL handoff that has not returned (which cannot be cancelled) are reported and give exit code 9.
- **No persistence of actions or output:** the tray writes no run history, and URLs, arguments, output and standard error are never stored. No telemetry.

Limitations: Windows controls icon placement and overflow; `NotifyIcon` does not report registration failures; the single-instance lock does not coordinate CLI runs; the shell-dependent behaviour has not been verified manually yet (see [desktop-tray.md](desktop-tray.md#verification-status)).

## Plugin management (implemented)

The management window (Phase 8, specified in [plugin-management.md](plugin-management.md)) makes consent graphical without weakening it:

- **What you read is what is fingerprinted.** The displayed source and the SHA-256 come from the same reads of the same validated handle; the file is never read again for display. It is shown completely or not at all (1 MiB, line and length limits), decoded strictly, only in encodings its interpreter reads the same way, with invisible, reordering and unusual characters marked unambiguously. Lookalike letters are not detected. Nothing is executed, parsed or loaded to show it, and nothing of it is stored.
- **Explicit approval only.** An acknowledgement that is never preset, then a confirmation naming the identity, folder, exact file, size and full SHA-256, with Cancel as default. `Approve` gets exactly the reviewed fingerprint and rehashes the file under its lock; changed bytes are never approved, and never inspected and approved in their place. No approve-all, no approval by selecting, opening or enabling.
- **One trust service** for the window, the scheduler and the engine; the store is never edited directly. The scheduler is told after every change and applies its own check.
- **Preferences cannot authorize.** They are separate from approvals and can only keep a plugin from running. They apply before a plugin can become due; unreadable preferences disable everything instead of enabling something; a failed save is never reported as saved.
- **The plugin folder is never written to.** Importing and removing files stays manual.
- **Bounded and honest:** one changing operation at a time, bound to the identity that started it; stale results are discarded; partial outcomes and outstanding operations at exit are reported.

## Status bar (implemented)

The status bar (Phase 9, specified in [status-bar.md](status-bar.md)) is another presentation of the tray host's snapshots and adds no execution or trust path:

- **Only published output.** It keeps no output; what the scheduler withdraws disappears with the same snapshot, together with its bindings. A bar that cannot be updated is closed rather than left showing withdrawn output.
- **The same authorization.** Titles and menus carry `OutputActionBinding`s of the exact published item; they go through the one `ActionCoordinator` and the scheduler's checks and confirmations, one external action at a time over tray and bars. A pressed title acts on what was pressed, or is refused as stale; a replacement with the same text is never taken in its place. A click of a menu that TrayWisp has closed, or of a bar that is hidden, misplaced, retired or stopped, is dropped before that, also when it was already queued or the menu could not be closed.
- **Settings are no permission.** `status-bar.json` names identities and looks only, per plugin folder. Adding a widget approves and enables nothing; a returning plugin passes the scheduler's checks. The file is strict, bounded, locked, atomically replaced and never repaired; an edit never overwrites settings it did not start from.
- **Untrusted text stays text.** Titles, badges, tooltips and menu labels are assigned to plain-text properties or drawn as plain text; no markup, access keys, images, font files or URLs are interpreted. A font hint is used only if it is exactly an installed family's name. TrayWisp's own controls have a shape that plugin content never gets.
- **No global effect.** No app bar, no work-area change, no hooks, no injection, no change of other windows. The foreground window is observed by geometry only (no title, process or content), once per second, and nothing about it is kept.

Limitations: a topmost bar covers the edge of other windows and may cover a fullscreen application that is not recognized; monitor identities are not guaranteed by Windows; an approved plugin can print any title, including one that imitates other text.

## Output-driven actions (implemented)

The SwiftBar/xbar text format lets output lines define actions, such as running a program with parameters or opening a URL when a menu item is clicked. The rules (Phase 7, specified in [output-actions.md](output-actions.md)):

- **Requests, not permissions.** Actions are parsed into inert data (Phase 2). Carrying one out needs an explicit click and a binding to the exact published output, run, approval identity, lifecycle revision and menu item that produced it, checked against the scheduler's current state under its lock. Outdated menus (new output, revocation, reapproval, content change, disabling, removal) are rejected; changes of other plugins do not affect a binding.
- **Authoritative trust check at activation**, with the approval the output was published under: `CheckTrust(approval)` after the confirmation for URLs, on the thread of the handoff and immediately before it; the launch-time check with that approval (and its lease) for programs; for refreshes, `CheckTrust(approval)` when the entry is used (or when the external action it follows has ended) and the refresh run's own launch-time check. A denial invalidates the plugin's state at once. A confirmation is never remembered and is not approval.
- **Refreshes** only of the producing plugin, through the scheduler, enqueued atomically with a binding check after the authoritative one, never after a cancelled action, never surviving an invalidation into another approval generation.
- **URLs** only `http`/`https`, without user information, checked again from `Uri.OriginalString` and handed off exactly (never decoded or rewritten) to the registered handler after a confirmation that shows the exact URL. `ShellExecute` is used only for such URLs.
- **Programs** only by an explicit, fully qualified local `.exe` path outside the plugin folder (no `PATH`, scripts, aliases, environment expansion or `terminal=true`), validated without being run, launched directly with `ArgumentList` and no shell after a confirmation that shows the program and every argument separately, supervised by the engine's job-object cleanup with a 30-second limit, its output discarded and never parsed. If a plugin names a shell, that shell interprets its arguments: the plugin's request, within its trust. Validating a path and a PE header does not authenticate a program.
- **Concurrency and cleanup.** One action at a time per host; a program holds the plugin and one execution slot like a run (no overlap, global limit kept); an unconfirmed cleanup blocks the plugin, keeps its slot for the scheduler's lifetime and disables further programs in the host.
- If a plugin copies untrusted data, such as API responses, into its action parameters, TrayWisp cannot tell. That is the plugin author's responsibility.

Remaining races: between a URL's final check and its handoff (one operation, but not atomic), and between a program file's validation and its launch (the program file is not held), as documented in [output-actions.md](output-actions.md#remaining-races).

## Planned safeguards

### Plugin directory

- The default plugin directory is per-user (`%LOCALAPPDATA%\TrayWisp\plugins`, since Phase 6), and you create it yourself. If it, or a plugin in it, is writable by other users, those users can effectively run code as you. *Planned:* TrayWisp will warn about this where it can detect it; `doctor` does not check permissions yet.

## Process isolation limitations

TrayWisp is designed to bound how long plugin runs last and how much output it captures, and to attempt to clean up plugin processes. It does **not** contain what plugins can do:

- **Job Objects**, which TrayWisp uses for each run, terminate the processes assigned to a job. They could also limit CPU, memory and process count; TrayWisp sets no such limits. They do **not** restrict access to files, the registry, the network or other processes running as you.
- **Stronger isolation** exists on Windows: AppContainer, restricted or low-integrity tokens, Windows Sandbox, separate user accounts. It is **not planned** for the initial releases. These mechanisms break many interpreters and the typical things plugins do, such as reading files, calling local tools and accessing the network. Any future opt-in isolation would be documented with its exact guarantees.
- Plugins can start other processes, schedule tasks, install software or persist themselves outside TrayWisp. TrayWisp cannot reliably stop or undo those effects.

## Out of scope for initial releases

- Downloading or auto-updating plugins from the internet. Plugins are files you place in the plugin directory yourself.
- Code signing or reputation checks for plugins.
