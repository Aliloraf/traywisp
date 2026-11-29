using System.Collections.Immutable;
using System.Globalization;
using TrayWisp.Core.Execution;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Core.Trust;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Diagnostics;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.Trust;

namespace TrayWisp.Desktop.Management;

// Pure mapping from scheduler snapshots, reviews and diagnostics to what the management window shows (docs/plugin-management.md).
// No native objects, no I/O, no clock. Every untrusted value passes DisplayText; every status is fixed host text.
internal static class ManagementPresenter
{
    // Longest search text (UTF-16 code units); the rest is ignored.
    public const int MaxSearchLength = 128;

    // Longest title in the list, and longest identity in the list (shortened in the middle; details show both in full).
    public const int MaxTitleLength = 120;

    public const int MaxRowIdentityLength = 160;

    // Longest diagnostic message shown.
    public const int MaxMessageLength = 600;

    public const int MaxFieldLength = 2000;

    // The list ---------------------------------------------------------------------------------------------------------

    // The rows of a snapshot (at most the 500 tracked plugins) that match the filter and the search, in a deterministic order
    // with the identity as tie-breaker. Reads the snapshot only; nothing here affects scheduling.
    public static ImmutableArray<PluginRow> Rows(PluginSchedulerSnapshot snapshot, ManagementFilter filter, string search, ManagementSort sort)
    {
        string query = NormalizeSearch(search);
        IEnumerable<ScheduledPlugin> plugins = snapshot.Plugins.Where(plugin => Matches(plugin, filter) && MatchesSearch(plugin, query));
        IOrderedEnumerable<ScheduledPlugin> ordered = sort switch
        {
            ManagementSort.Name => plugins.OrderBy(Title, StringComparer.OrdinalIgnoreCase).ThenBy(plugin => plugin.Id),
            ManagementSort.Status => plugins.OrderBy(StatusRank).ThenBy(plugin => plugin.Id),
            _ => plugins.OrderBy(plugin => plugin.Id),
        };
        return [.. ordered.Select(Row)];
    }

    public static string NormalizeSearch(string? search)
    {
        string text = search ?? string.Empty;
        return (text.Length > MaxSearchLength ? text[..MaxSearchLength] : text).Trim();
    }

    public static bool Matches(ScheduledPlugin plugin, ManagementFilter filter) => filter switch
    {
        ManagementFilter.Approved => IsApproved(plugin),
        ManagementFilter.NotApproved => !IsApproved(plugin),
        ManagementFilter.Disabled => !plugin.IsEnabled,
        ManagementFilter.Active => IsActive(plugin),
        ManagementFilter.Problems => HasProblem(plugin),
        _ => true,
    };

    // Case-insensitive, ordinal (as identities are compared), over the identity, the metadata title, author and description,
    // and the language.
    public static bool MatchesSearch(ScheduledPlugin plugin, string query)
    {
        if (query.Length == 0)
        {
            return true;
        }

        PluginMetadata metadata = plugin.Descriptor.Metadata;
        return Contains(plugin.Id.Value) || Contains(metadata.Title) || Contains(metadata.Author) || Contains(metadata.Description) || Contains(Language(plugin));
        bool Contains(string? value) => value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
    }

    public static PluginRow Row(ScheduledPlugin plugin)
    {
        string identity = DisplayText.Identity(plugin.Id.Value);
        return new PluginRow(
            plugin.Id,
            DisplayText.Truncate(Title(plugin), MaxTitleLength),
            DisplayText.TruncateMiddle(identity, MaxRowIdentityLength),
            identity,
            Language(plugin),
            Refresh(plugin),
            EnabledLabel(plugin),
            ApprovalLabel(plugin),
            ActivityLabel(plugin),
            LastRunLabel(plugin));
    }

    // The metadata title, else the file name's name part: untrusted display text, never an identity. Plugin output is not used.
    public static string Title(ScheduledPlugin plugin)
    {
        string title = DisplayText.Label(plugin.Descriptor.Metadata.Title).Trim();
        return title.Length > 0 ? title : DisplayText.Identity(plugin.Id.FileName);
    }

    public static string Language(ScheduledPlugin plugin) => plugin.Descriptor.FileName.Language.ToString();

    public static string Refresh(ScheduledPlugin plugin) => plugin.RefreshInterval is { } interval ? "every " + interval : "manual only";

    // Statuses ------------------------------------------------------------------------------------------------------------

    public static bool IsRunnable(ScheduledPlugin plugin) => plugin.Descriptor.FileName.ExecutionSupport == PluginExecutionSupport.Supported;

    // Observed, not authorizing: the latest applied check approved the plugin, and no newer check is pending.
    public static bool IsApproved(ScheduledPlugin plugin) => IsRunnable(plugin) && plugin.ObservedTrustStatus == PluginTrustStatus.Approved && !plugin.TrustCheckPending;

    public static bool IsActive(ScheduledPlugin plugin) => plugin.Activity != PluginActivity.None || plugin.ManualRefreshPending;

    public static bool HasProblem(ScheduledPlugin plugin) =>
        !IsRunnable(plugin)
        || plugin.Presence == PluginPresence.Uncertain
        || plugin.Eligibility is PluginEligibility.CleanupBlocked or PluginEligibility.Unavailable
        || plugin.ObservedTrustStatus is PluginTrustStatus.PluginUnavailable or PluginTrustStatus.UnsafePath or PluginTrustStatus.StoreUnavailable
        || LastRunFailed(plugin);

    public static StatusLabel EnabledLabel(ScheduledPlugin plugin) =>
        plugin.IsEnabled ? new StatusLabel("Enabled", StatusTone.Neutral) : new StatusLabel("Disabled", StatusTone.Attention);

    public static StatusLabel ApprovalLabel(ScheduledPlugin plugin) => plugin switch
    {
        _ when !IsRunnable(plugin) => new StatusLabel("Not runnable", StatusTone.Neutral),
        { TrustCheckPending: true } => new StatusLabel("Checking approval", StatusTone.Active),
        { ObservedTrustStatus: null } => new StatusLabel("Not checked yet", StatusTone.Neutral),
        _ => plugin.ObservedTrustStatus switch
        {
            PluginTrustStatus.Approved => new StatusLabel("Approved", StatusTone.Good),
            PluginTrustStatus.PendingApproval => new StatusLabel("Approval required", StatusTone.Attention),
            PluginTrustStatus.ContentChanged => new StatusLabel("Changed: approval required", StatusTone.Attention),
            PluginTrustStatus.StaleApproval => new StatusLabel("Approval replaced", StatusTone.Attention),
            PluginTrustStatus.UnsafePath => new StatusLabel("Unsafe path", StatusTone.Bad),
            PluginTrustStatus.StoreUnavailable => new StatusLabel("Approval store unavailable", StatusTone.Bad),
            _ => new StatusLabel("Cannot be verified", StatusTone.Bad),
        },
    };

    public static StatusLabel ActivityLabel(ScheduledPlugin plugin) => plugin switch
    {
        { Activity: PluginActivity.Cancelling } => new StatusLabel("Stopping", StatusTone.Active),
        { Activity: PluginActivity.Running, ActionRunning: true } => new StatusLabel("Running an action", StatusTone.Active),
        { Activity: PluginActivity.Running } => new StatusLabel("Running", StatusTone.Active),
        { Activity: PluginActivity.Queued } or { ManualRefreshPending: true } => new StatusLabel("Queued", StatusTone.Active),
        { Eligibility: PluginEligibility.CleanupBlocked } => new StatusLabel("Blocked: cleanup unconfirmed", StatusTone.Bad),
        { Presence: PluginPresence.Uncertain } => new StatusLabel("Suspended: not confirmed by the latest scan", StatusTone.Bad),
        _ => new StatusLabel("Not running", StatusTone.Neutral),
    };

    public static bool LastRunFailed(ScheduledPlugin plugin) =>
        plugin.LastRun?.Disposition is PluginRunDisposition.Failed or PluginRunDisposition.NotPublished or PluginRunDisposition.Faulted;

    // The last completed run only. It says nothing about whether the plugin may run now.
    public static StatusLabel LastRunLabel(ScheduledPlugin plugin)
    {
        if (plugin.LastRun is not { } run)
        {
            return new StatusLabel("No run yet", StatusTone.Neutral);
        }

        return run.Disposition switch
        {
            _ when PluginSchedulingPolicy.IsCleanupUnresolved(run.ExecutionStatus ?? PluginExecutionStatus.Succeeded, run.CleanupStatus) => new StatusLabel("Last run: cleanup unconfirmed", StatusTone.Bad),
            PluginRunDisposition.Published => new StatusLabel("Last run succeeded", StatusTone.Good),
            PluginRunDisposition.Superseded => new StatusLabel("Last run superseded", StatusTone.Neutral),
            PluginRunDisposition.NotPublished => new StatusLabel("Last run: output withheld", StatusTone.Bad),
            PluginRunDisposition.Faulted => new StatusLabel("Last run: internal failure", StatusTone.Bad),
            _ => new StatusLabel(
                run.ExecutionStatus switch
                {
                    PluginExecutionStatus.TimedOut => "Last run timed out",
                    PluginExecutionStatus.Cancelled => "Last run cancelled",
                    PluginExecutionStatus.NonZeroExitCode when run.ExitCode is { } code => string.Create(CultureInfo.InvariantCulture, $"Last run failed (exit code {code})"),
                    PluginExecutionStatus.TrustDenied => "Last run denied: not approved",
                    _ => "Last run failed",
                },
                StatusTone.Bad),
        };
    }

    public static string EligibilityText(ScheduledPlugin plugin) => plugin.Eligibility switch
    {
        PluginEligibility.Eligible => "can run (checked again at every launch)",
        PluginEligibility.CleanupBlocked => "blocked: an earlier run's processes could not be confirmed ended; only restarting TrayWisp after checking them clears this",
        PluginEligibility.UnsupportedLanguage => "cannot run: this version does not run this language",
        PluginEligibility.Disabled => "does not run: disabled",
        PluginEligibility.Uncertain => "does not run: not confirmed by the latest scan",
        PluginEligibility.AwaitingTrustCheck => "waiting for the scheduler's approval check",
        PluginEligibility.PendingApproval => "does not run: approval required",
        _ => "does not run: it cannot be verified",
    };

    // Problems first, then what needs a decision, then activity, then the rest.
    private static int StatusRank(ScheduledPlugin plugin) => plugin switch
    {
        { Eligibility: PluginEligibility.CleanupBlocked } => 0,
        _ when HasProblem(plugin) => 1,
        _ when IsActive(plugin) => 3,
        _ when !plugin.IsEnabled => 5,
        _ when !IsApproved(plugin) => 2,
        _ => 4,
    };

    // Summary and host state ----------------------------------------------------------------------------------------------

    public static ImmutableArray<SummaryFigure> Summary(PluginSchedulerSnapshot snapshot)
    {
        ImmutableArray<ScheduledPlugin> plugins = snapshot.Plugins;
        int untracked = snapshot.Discovery.UntrackedPlugins;
        int approved = plugins.Count(IsApproved);
        int running = plugins.Count(plugin => plugin.Activity is PluginActivity.Running or PluginActivity.Cancelling);
        int active = plugins.Count(IsActive);
        int problems = plugins.Count(HasProblem);
        int disabled = plugins.Count(plugin => !plugin.IsEnabled);
        return
        [
            new SummaryFigure("Tracked plugins", Number(plugins.Length), untracked > 0 ? $"{Number(untracked)} more not tracked" : disabled > 0 ? $"{Number(disabled)} disabled" : "in the plugin folder", untracked > 0 ? StatusTone.Attention : StatusTone.Neutral),
            new SummaryFigure("Approved", Number(approved), "at the last check", StatusTone.Good),
            new SummaryFigure("Not approved", Number(plugins.Length - approved), "never run", plugins.Length - approved > 0 ? StatusTone.Attention : StatusTone.Neutral),
            new SummaryFigure("Running or queued", Number(active), $"{Number(running)} running, {Number(snapshot.AvailableSlots)} of {Number(snapshot.MaxConcurrency)} slots free", active > 0 ? StatusTone.Active : StatusTone.Neutral),
            new SummaryFigure("Problems", Number(problems), problems > 0 ? "see the Problems filter" : "none", problems > 0 ? StatusTone.Bad : StatusTone.Neutral),
            new SummaryFigure("Cleanup blocks", Number(snapshot.CleanupBlocks.Length), snapshot.CleanupBlocks.IsEmpty ? "none" : "processes may remain", snapshot.CleanupBlocks.IsEmpty ? StatusTone.Neutral : StatusTone.Bad),
        ];
    }

    public static ImmutableArray<FilterFigure> Filters(PluginSchedulerSnapshot snapshot) =>
        [.. Enum.GetValues<ManagementFilter>().Select(filter => new FilterFigure(filter, FilterLabel(filter), snapshot.Plugins.Count(plugin => Matches(plugin, filter))))];

    public static string FilterLabel(ManagementFilter filter) => filter switch
    {
        ManagementFilter.Approved => "Approved",
        ManagementFilter.NotApproved => "Not approved",
        ManagementFilter.Disabled => "Disabled",
        ManagementFilter.Active => "Running or queued",
        ManagementFilter.Problems => "Problems",
        _ => "All",
    };

    // Conditions that affect every plugin, most important first. Empty when there is nothing to say.
    public static ImmutableArray<string> Conditions(PluginSchedulerSnapshot snapshot, HostState host, string? preferencesProblem, ImmutableArray<string> sessionConditions = default)
    {
        var conditions = ImmutableArray.CreateBuilder<string>();
        switch (snapshot.Lifecycle)
        {
            case SchedulerLifecycle.Faulted:
                conditions.Add("TrayWisp stopped running plugins after an internal error. Exit and restart TrayWisp.");
                break;
            case SchedulerLifecycle.NotStarted:
                conditions.Add("TrayWisp is starting.");
                break;
            case SchedulerLifecycle.Stopping or SchedulerLifecycle.Stopped:
                conditions.Add("TrayWisp is exiting.");
                break;
            default:
                if (snapshot.ExecutionHalted)
                {
                    conditions.Add("TrayWisp launches nothing more: too many process cleanups could not be confirmed. Check for leftover processes, then restart TrayWisp.");
                }

                break;
        }

        if (preferencesProblem is not null)
        {
            conditions.Add(preferencesProblem);
        }

        if (!sessionConditions.IsDefault)
        {
            conditions.AddRange(sessionConditions);
        }

        if (snapshot.Discovery.CompletedScans > 0 || snapshot.Lifecycle == SchedulerLifecycle.Running)
        {
            if (!snapshot.Discovery.RootAvailable && snapshot.Discovery.Reconciling && snapshot.Discovery.CompletedScans == 0)
            {
                conditions.Add("The plugin folder is being scanned for the first time.");
            }
            else if (!snapshot.Discovery.RootAvailable)
            {
                conditions.Add($"The plugin folder {DisplayText.Identity(host.Root)} is missing or cannot be used. Plugins are suspended, and TrayWisp keeps retrying. It never creates the folder: create it yourself (see Files).");
            }
            else if (!snapshot.Discovery.LastScanComplete)
            {
                conditions.Add("The latest scan of the plugin folder was incomplete. Plugins missing from it are kept but suspended; the scan is retried.");
            }
        }

        if (snapshot.Discovery.UntrackedPlugins > 0)
        {
            conditions.Add(string.Create(CultureInfo.InvariantCulture, $"The folder holds at least {snapshot.Discovery.UntrackedPlugins} plugin(s) more than the {PluginScheduler.MaxTrackedPlugins} TrayWisp tracks. They are not listed and never run."));
        }

        return conditions.ToImmutable();
    }

    public static string EmptyText(PluginSchedulerSnapshot snapshot, ManagementFilter filter, string search, int shown)
    {
        if (shown > 0)
        {
            return string.Empty;
        }

        if (!snapshot.Plugins.IsEmpty)
        {
            return NormalizeSearch(search).Length > 0 || filter != ManagementFilter.All
                ? "No plugin matches the search and the filter."
                : "No plugins.";
        }

        if (snapshot.Discovery.CompletedScans == 0)
        {
            return snapshot.Discovery.RootAvailable || snapshot.Discovery.Reconciling ? "Looking for plugins." : "The plugin folder has not been scanned.";
        }

        return snapshot.Discovery.RootAvailable ? "The plugin folder holds no plugins. Open Files to see how to add one." : "The plugin folder is not available.";
    }

    // Details -------------------------------------------------------------------------------------------------------------

    public static PluginDetails Details(PluginId id, ScheduledPlugin? plugin, HostState host, bool unsavedDisable, bool unknownDisable = false)
    {
        string identity = DisplayText.Identity(id.Value);
        var fields = ImmutableArray.CreateBuilder<DetailField>();
        if (plugin is null)
        {
            var none = new StatusLabel("Not tracked", StatusTone.Neutral);
            fields.Add(new DetailField("Plugin identity", identity));
            fields.Add(new DetailField("Plugin folder", DisplayText.Identity(host.Root)));
            fields.Add(new DetailField("State", "This plugin is not tracked any more: it was removed or renamed, or is not listed. Nothing else was selected in its place. A stored approval, if any, can still be revoked."));
            return new PluginDetails(identity, identity, false, none, none, none, none, fields.ToImmutable(), []);
        }

        PluginMetadata metadata = plugin.Descriptor.Metadata;
        fields.Add(new DetailField("Plugin identity", identity));
        fields.Add(new DetailField("Plugin folder", DisplayText.Identity(host.Root)));
        fields.Add(new DetailField("Execution", EligibilityText(plugin)));
        fields.Add(new DetailField("Preference", plugin.IsEnabled
            ? "enabled (says nothing about approval)"
            : unsavedDisable ? "disabled for this session only: it is not saved"
            : unknownDisable ? "disabled; whether this is saved is not known (too many unsaved changes)"
            : "disabled (an approval, if any, is kept)"));
        fields.Add(new DetailField("Approval, as last observed", ApprovalText(plugin)));
        fields.Add(new DetailField("Presence", plugin.Presence == PluginPresence.Present ? "listed by the latest scan" : "uncertain: not confirmed by the latest scan"));
        fields.Add(new DetailField("Language", Language(plugin) + (IsRunnable(plugin) ? string.Empty : " (not run by this version)")));
        fields.Add(new DetailField("Refresh", Refresh(plugin)));
        fields.Add(new DetailField("Next scheduled refresh", plugin.NextRefreshUtc is { } next ? Time(next) : plugin.RefreshInterval is null ? "none: manual only" : "none now"));
        Metadata("Title", metadata.Title);
        Metadata("Version", metadata.Version);
        Metadata("Author", metadata.Author);
        Metadata("Description", metadata.Description);
        Metadata("Dependencies", metadata.Dependencies);
        return new PluginDetails(
            DisplayText.Truncate(Title(plugin), MaxTitleLength),
            identity,
            true,
            EnabledLabel(plugin),
            ApprovalLabel(plugin),
            ActivityLabel(plugin),
            LastRunLabel(plugin),
            fields.ToImmutable(),
            LastRun(plugin));

        void Metadata(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                fields.Add(new DetailField(name + " (from the file, unverified)", DisplayText.Truncate(DisplayText.Label(value), MaxFieldLength)));
            }
        }
    }

    private static string ApprovalText(ScheduledPlugin plugin)
    {
        string observed = ApprovalLabel(plugin).Text + (plugin.TrustObservedAtUtc is { } at ? ", observed " + Time(at) : string.Empty);
        return IsRunnable(plugin) ? observed + ". Not a permission: TrayWisp checks again before every run." : observed;
    }

    private static ImmutableArray<DetailField> LastRun(ScheduledPlugin plugin)
    {
        if (plugin.LastRun is not { } run)
        {
            return [new DetailField("Last run", "none in this session")];
        }

        string codes = string.Join(", ", run.ExecutionDiagnostics.Select(d => $"TW{(int)d.Code}")
            .Concat(run.TrustDiagnostics.Select(d => $"TW{(int)d.Code}"))
            .Concat(run.OutputDiagnostics.Select(d => $"TW{(int)d.Code}"))
            .Concat(run.SchedulerDiagnostics.Select(d => $"TW{(int)d.Code}"))
            .Distinct());
        return
        [
            new DetailField("Outcome", $"{LastRunLabel(plugin).Text} ({run.ExecutionStatus?.ToString() ?? "not started"}, {run.Disposition})"),
            new DetailField("Trigger", run.Trigger == RefreshTrigger.Manual ? "manual" : "automatic"),
            new DetailField("Started", Time(run.StartedAtUtc)),
            new DetailField("Completed", Time(run.CompletedAtUtc)),
            new DetailField("Duration", string.Create(CultureInfo.InvariantCulture, $"{run.Duration.TotalSeconds:0.0} s")),
            new DetailField("Exit code", run.ExitCode is { } code ? code.ToString(CultureInfo.InvariantCulture) : "none"),
            new DetailField("Process cleanup", CleanupText(run.CleanupStatus)),
            new DetailField("Consecutive failures", Number(plugin.ConsecutiveFailures)),
            new DetailField("Diagnostic codes", codes.Length == 0 ? "none" : codes + (run.DiagnosticsTruncated ? " (more were dropped)" : string.Empty)),
        ];
    }

    private static string CleanupText(ProcessCleanupStatus status) => status switch
    {
        ProcessCleanupStatus.NotStarted => "nothing was started",
        ProcessCleanupStatus.Exited => "the process exited",
        ProcessCleanupStatus.Terminated => "the process was terminated",
        ProcessCleanupStatus.DescendantsTerminated => "the process exited; processes it left were terminated",
        _ => "NOT confirmed: processes may still be running",
    };

    // Source review and approval ------------------------------------------------------------------------------------------

    public static ReviewDisplay Review(PluginId id, PluginSourceReview review, HostState host)
    {
        bool runnable = PluginFileNameParser.Parse(id.FileName).FileName?.ExecutionSupport == PluginExecutionSupport.Supported;
        bool reviewable = review is { Status: PluginSourceReviewStatus.Reviewable, Text: not null, Plugin: not null, ValidatedFilePath: not null };
        var fields = ImmutableArray.CreateBuilder<DetailField>();
        fields.Add(new DetailField("Plugin identity", DisplayText.Identity(id.Value)));
        fields.Add(new DetailField("Plugin folder", DisplayText.Identity(host.Root)));
        if (review.ValidatedFilePath is { } path)
        {
            fields.Add(new DetailField("Exact file", DisplayText.Identity(path)));
        }

        if (review.Plugin is { } plugin)
        {
            fields.Add(new DetailField("Size", string.Create(CultureInfo.InvariantCulture, $"{plugin.ContentLength} bytes")));
            fields.Add(new DetailField("SHA-256 of the original bytes", plugin.Fingerprint.Value));
        }

        if (review.Encoding is { } encoding)
        {
            fields.Add(new DetailField("Encoding", EncodingText(encoding)));
        }

        var notes = ImmutableArray.CreateBuilder<string>();
        if (reviewable && review.Text is { } text)
        {
            fields.Add(new DetailField("Lines", string.Create(CultureInfo.InvariantCulture, $"{text.LineCount}, longest {text.LongestLine} characters")));
            notes.Add("This is the complete file that was read, and the SHA-256 below is of exactly these bytes. Long lines are wrapped.");
            if (text.MarkedCharacters > 0)
            {
                notes.Add(string.Create(CultureInfo.InvariantCulture, $"Attention: {text.MarkedCharacters} invisible, reordering or unusual character(s) are shown as marks like {PluginSourceText.MarkStart}U+202E{PluginSourceText.MarkEnd} instead of themselves. They can make code look like something else."));
            }

            if (text.HasRightToLeftText)
            {
                notes.Add("Attention: the file contains letters written from right to left. Text around them can be displayed in another order than it runs in.");
            }

            notes.Add("Lookalike letters of different scripts are not detected. The file was not run, loaded or checked in any way.");
            if (!runnable)
            {
                notes.Add("This version of TrayWisp does not run this language, so it cannot be approved here.");
            }
        }
        else
        {
            foreach (TrustDiagnostic diagnostic in review.Diagnostics)
            {
                notes.Add($"TW{(int)diagnostic.Code}: {DisplayText.Truncate(DisplayText.Text(diagnostic.Message), MaxMessageLength)}");
            }

            notes.Add(review.Status is PluginSourceReviewStatus.TooLarge or PluginSourceReviewStatus.NotReviewable
                ? "It cannot be approved in this window, because it cannot be shown completely and faithfully. The traywisp command line (inspect, then approve with the exact fingerprint) remains available."
                : "Nothing was approved or changed. Try again when the cause is gone.");
        }

        return new ReviewDisplay(
            id,
            review.Plugin?.Fingerprint,
            reviewable && runnable,
            reviewable ? "Read the complete source before you approve it." : "The source cannot be shown.",
            reviewable ? review.Text!.DisplayText : string.Empty,
            fields.ToImmutable(),
            notes.ToImmutable());
    }

    public static string EncodingText(PluginSourceEncoding encoding) => encoding switch
    {
        PluginSourceEncoding.Utf8 => "UTF-8 without a byte order mark",
        PluginSourceEncoding.Utf8WithByteOrderMark => "UTF-8 with a byte order mark",
        PluginSourceEncoding.Utf16LittleEndian => "UTF-16 little-endian with a byte order mark",
        _ => "UTF-16 big-endian with a byte order mark",
    };

    public static ConfirmationContent ApprovalConfirmation(PluginSourceReview review, ScheduledPlugin? plugin, HostState host)
    {
        PluginFingerprint reviewed = review.Plugin!;
        PluginId id = reviewed.Key.Id;
        var notes = ImmutableArray.CreateBuilder<string>();
        notes.Add("An approved script runs with your Windows permissions: it can read, change and send whatever you can. Approval is consent. TrayWisp is not a sandbox and did not check what the script does.");
        notes.Add("Only exactly these bytes are approved. If the file has changed since you reviewed it, nothing is approved and you have to review it again.");
        if (plugin is { IsEnabled: false })
        {
            notes.Add("This plugin is disabled and stays disabled: it does not run until you enable it.");
        }
        else if (plugin?.RefreshInterval is { } interval)
        {
            notes.Add($"This plugin is enabled: TrayWisp will run it by itself, soon after its own check confirms the approval, and then every {interval}.");
        }
        else
        {
            notes.Add("This plugin has no refresh interval: it runs only when you ask for it.");
        }

        return new ConfirmationContent(
            "TrayWisp: approve a plugin?",
            "Allow this exact file to run as you?",
            [
                ("Plugin identity", DisplayText.Identity(id.Value)),
                ("Plugin folder", DisplayText.Identity(host.Root)),
                ("Exact file", DisplayText.Identity(review.ValidatedFilePath!)),
                ("Size", string.Create(CultureInfo.InvariantCulture, $"{reviewed.ContentLength} bytes")),
                ("SHA-256", reviewed.Fingerprint.Value),
            ],
            false,
            [],
            notes.ToImmutable(),
            "Approve");
    }

    public static ConfirmationContent RevocationConfirmation(PluginId id, HostState host) => new(
        "TrayWisp: revoke an approval?",
        "Revoke the approval of this plugin?",
        [
            ("Plugin identity", DisplayText.Identity(id.Value)),
            ("Plugin folder", DisplayText.Identity(host.Root)),
        ],
        false,
        [],
        [
            "Whatever approval this plugin identity has when you confirm is removed, also one made meanwhile by the command line.",
            "Its output is withdrawn, pending work is dropped, and a run or program of it that is in progress is asked to stop. Processes already started are not guaranteed to have ended.",
            "It does not run again until you review and approve it again. The file itself is not changed or deleted.",
        ],
        "Revoke");

    // Diagnostics ---------------------------------------------------------------------------------------------------------

    public static ImmutableArray<DiagnosticLine> SchedulerDiagnostics(PluginSchedulerSnapshot snapshot) =>
        [.. snapshot.Diagnostics.Select(diagnostic => new DiagnosticLine($"TW{(int)diagnostic.Code}", diagnostic.Severity.ToString(), string.Empty, Message(diagnostic.Message))).Reverse()];

    public static ImmutableArray<DiagnosticLine> DiscoveryDiagnostics(PluginSchedulerSnapshot snapshot) =>
        [.. snapshot.Discovery.Diagnostics.Select(diagnostic => new DiagnosticLine($"TW{(int)diagnostic.Code}", diagnostic.Severity.ToString(), string.Empty, Message(diagnostic.Message)))];

    public static ImmutableArray<DiagnosticLine> HostDiagnostics(ImmutableArray<DesktopDiagnostic> diagnostics) =>
        [.. diagnostics.Select(diagnostic => new DiagnosticLine(diagnostic.CodeText, diagnostic.Severity.ToString(), Time(diagnostic.AtUtc), Message(diagnostic.Message))).Reverse()];

    // The structured diagnostics of one plugin: its discovery diagnostics and those of its last run (bounded by the scheduler).
    public static ImmutableArray<DiagnosticLine> PluginDiagnostics(ScheduledPlugin? plugin)
    {
        if (plugin is null)
        {
            return [];
        }

        var lines = ImmutableArray.CreateBuilder<DiagnosticLine>();
        foreach (PluginDiagnostic diagnostic in plugin.Descriptor.Diagnostics)
        {
            lines.Add(new DiagnosticLine($"TW{(int)diagnostic.Code}", diagnostic.Severity.ToString(), string.Empty, Message(diagnostic.Message)));
        }

        if (plugin.LastRun is { } run)
        {
            string when = Time(run.CompletedAtUtc);
            lines.AddRange(run.ExecutionDiagnostics.Select(d => new DiagnosticLine($"TW{(int)d.Code}", d.Severity.ToString(), when, Message(d.Message))));
            lines.AddRange(run.TrustDiagnostics.Select(d => new DiagnosticLine($"TW{(int)d.Code}", d.Severity.ToString(), when, Message(d.Message))));
            lines.AddRange(run.OutputDiagnostics.Select(d => new DiagnosticLine($"TW{(int)d.Code}", d.Severity.ToString(), when, Message(d.Message))));
            lines.AddRange(run.SchedulerDiagnostics.Select(d => new DiagnosticLine($"TW{(int)d.Code}", d.Severity.ToString(), when, Message(d.Message))));
        }

        return lines.ToImmutable();
    }

    // The CLI's run history, newest first, restricted to this host's plugin root (and optionally to one plugin).
    public static ImmutableArray<HistoryLine> History(ImmutableArray<PluginRunRecord> records, HostState host, PluginId? only) =>
        [.. records.Reverse().Where(record => record.IsForRoot(host.Root) && (only is null || record.PluginId == only)).Select(record => new HistoryLine(
            Time(record.RecordedAtUtc),
            DisplayText.TruncateMiddle(DisplayText.Identity(record.PluginId.Value), MaxRowIdentityLength),
            record.Status.ToString(),
            string.Create(CultureInfo.InvariantCulture, $"exit code {(record.ExitCode is { } code ? code.ToString(CultureInfo.InvariantCulture) : "none")}, {record.ElapsedMilliseconds} ms, cleanup {record.CleanupStatus}, output {record.Publication}")
                + (record.Diagnostics.IsEmpty ? string.Empty : ", " + string.Join(" ", record.Diagnostics))))];

    public static string HistoryStatus(RunHistoryReadResult result, int shown)
    {
        string detail = result.Diagnostics.IsEmpty ? string.Empty : $" TW{(int)result.Diagnostics[0].Code}: {Message(result.Diagnostics[0].Message)}";
        return result.Status switch
        {
            RunHistoryReadStatus.NoHistory => "No run history exists: the traywisp command line has recorded no run yet.",
            RunHistoryReadStatus.Empty => "The run history is empty.",
            RunHistoryReadStatus.Loaded => string.Create(CultureInfo.InvariantCulture, $"{shown} of {result.TotalRecords} record(s) belong to this plugin folder (and the selection)."),
            RunHistoryReadStatus.Corrupt => "The run history file is not valid. It was not changed." + detail,
            RunHistoryReadStatus.UnsupportedVersion => "The run history was written by another version of TrayWisp. It was not changed." + detail,
            _ => "The run history could not be read." + detail,
        };
    }

    // Adding and removing plugin files is done by the user, in File Explorer (docs/plugin-management.md, "Plugin files").
    public static ImmutableArray<string> FileHelp(PluginId? id, HostState host)
    {
        string root = DisplayText.Identity(host.Root);
        var lines = ImmutableArray.CreateBuilder<string>();
        lines.Add("TrayWisp never creates, changes, renames or deletes anything in the plugin folder. Use File Explorer.");
        lines.Add("Plugin folder: " + root);
        lines.Add("To add a plugin:");
        lines.Add("1. If the plugin folder does not exist, create it. It must be an ordinary local folder.");
        lines.Add("2. A file with the name and exactly the bytes of a plugin you approved and removed earlier would still be approved. Revoke such an approval when you remove a plugin, or later with: traywisp revoke.");
        lines.Add("3. Copy one .ps1, .py or .js file into the folder, named name.interval.extension (for example clock.1m.ps1), or name.extension to run it only manually. Copying with File Explorer keeps the mark Windows puts on downloaded files.");
        lines.Add("4. Choose Rescan, select the plugin, review its source, and approve it. A plugin whose exact content is not approved never runs.");
        lines.Add("To remove a plugin:");
        lines.Add("1. Disable it, and wait until it is shown as not running. A cleanup block stays: check for leftover processes yourself.");
        lines.Add("2. Revoke its approval. If that fails, do not delete the file yet.");
        lines.Add(id is null
            ? "3. Delete the plugin's file in File Explorer, and choose Rescan."
            : $"3. Delete the file {DisplayText.Identity(id.Value)} in the plugin folder in File Explorer, and choose Rescan.");
        lines.Add("Removing a plugin does not undo what it did: files, settings, scheduled tasks or processes it created remain.");
        return lines.ToImmutable();
    }

    public static string Time(DateTimeOffset value) => value.ToLocalTime().ToString("G", CultureInfo.CurrentCulture);

    private static string Number(int value) => value.ToString(CultureInfo.CurrentCulture);

    private static string Message(string message) => DisplayText.Truncate(DisplayText.Text(message), MaxMessageLength);
}
