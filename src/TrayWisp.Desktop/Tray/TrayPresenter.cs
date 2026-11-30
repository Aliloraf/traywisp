using System.Collections.Immutable;
using System.Globalization;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Runtime.Scheduling;

namespace TrayWisp.Desktop.Tray;

// Pure mapping from scheduler snapshots to what the notification area shows: icons, tooltips, menus, information windows
// and confirmations (docs/desktop-tray.md). No native objects, no I/O, no clock: everything here is unit-tested.
internal static class TrayPresenter
{
    // At most this many plugin icons (plus the host icon). Further plugins are listed in the host menu.
    public const int MaxPluginIcons = 64;

    // NotifyIcon.Text holds at most 127 characters (the 128-character szTip of NOTIFYICONDATA, with its terminator).
    public const int MaxToolTipLength = 127;

    // Plugins per page of the host menu's list of plugins without an icon.
    public const int OverflowPageSize = 25;

    // Most plugin-output entries in one plugin menu, across all levels, and per level. The parser allows 2,048 nodes.
    public const int MaxMenuEntries = 512;

    public const int MaxEntriesPerLevel = 100;

    // Longest label and tooltip shown (UTF-16 code units, after escaping).
    public const int MaxLabelLength = 200;

    public const int MaxEntryToolTipLength = 256;

    // Longest identity in a menu header or tooltip (shortened in the middle; the information window shows it in full).
    public const int MaxMenuIdentityLength = 96;

    public const int MaxToolTipIdentityLength = 48;

    public static TrayView Present(PluginSchedulerSnapshot snapshot, HostState host)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ImmutableArray<ScheduledPlugin> plugins = snapshot.Plugins;
        ImmutableArray<PluginIconView> icons = [.. plugins.Take(MaxPluginIcons).Select(PluginIcon)];
        ImmutableArray<PluginId> overflow = [.. plugins.Skip(MaxPluginIcons).Select(plugin => plugin.Id)];
        (IconVisual visual, string status) = HostStatus(snapshot, host);
        string toolTip = DisplayText.Truncate($"TrayWisp\n{status}\n{Counts(snapshot)}", MaxToolTipLength);
        return new TrayView(visual, toolTip, icons, overflow);
    }

    public static PluginIconView PluginIcon(ScheduledPlugin plugin) => new(plugin.Id, Visual(plugin), ToolTip(plugin));

    public static IconVisual Visual(ScheduledPlugin plugin) => plugin.Status switch
    {
        PluginScheduleStatus.Idle => IconVisual.Normal,
        PluginScheduleStatus.Queued or PluginScheduleStatus.Running or PluginScheduleStatus.AwaitingTrustCheck => IconVisual.Active,
        PluginScheduleStatus.Failed or PluginScheduleStatus.CleanupBlocked => IconVisual.Failed,
        PluginScheduleStatus.PendingApproval => IconVisual.Pending,
        _ => IconVisual.Unavailable,
    };

    // Fixed host text: never plugin-controlled.
    public static string StatusText(ScheduledPlugin plugin)
    {
        string status = plugin.Status switch
        {
            PluginScheduleStatus.Idle when plugin.Output is null => "No output yet",
            PluginScheduleStatus.Idle when IsEmpty(plugin.Output.Output) => "Up to date (no output)",
            PluginScheduleStatus.Idle => "Up to date",
            PluginScheduleStatus.Queued => "Waiting to run",
            PluginScheduleStatus.Running when plugin.Activity == PluginActivity.Cancelling => "Stopping",
            PluginScheduleStatus.Running when plugin.ActionRunning => "Running an output action",
            PluginScheduleStatus.Running => "Running",
            PluginScheduleStatus.Failed when plugin.ConsecutiveFailures > 1 => string.Create(CultureInfo.InvariantCulture, $"Last {plugin.ConsecutiveFailures} runs failed"),
            PluginScheduleStatus.Failed => "Last run failed",
            PluginScheduleStatus.CleanupBlocked => "Blocked: process cleanup unconfirmed",
            PluginScheduleStatus.UnsupportedLanguage => "Not runnable: unsupported language",
            PluginScheduleStatus.Disabled => "Disabled",
            PluginScheduleStatus.Uncertain => "Unavailable: not confirmed by the latest scan",
            PluginScheduleStatus.AwaitingTrustCheck => "Checking approval",
            PluginScheduleStatus.PendingApproval => "Approval required",
            _ => "Unavailable: cannot be verified",
        };
        return status;
    }

    // Line 1: the first title, else the metadata title, else the file name. Line 2: the status. Line 3: the identity, when
    // line 1 is not already the identity, so that two plugins with the same title stay distinguishable.
    public static string ToolTip(ScheduledPlugin plugin)
    {
        string status = StatusText(plugin);
        string identity = DisplayText.TruncateMiddle(DisplayText.Identity(plugin.Id.Value), MaxToolTipIdentityLength);
        (string name, bool isIdentity) = DisplayName(plugin);
        string suffix = isIdentity ? "\n" + status : "\n" + status + "\n" + identity;
        int budget = Math.Max(MaxToolTipLength - suffix.Length, 8);
        string text = (isIdentity ? DisplayText.TruncateMiddle(name, budget) : DisplayText.Truncate(name, budget)) + suffix;
        return DisplayText.Truncate(text, MaxToolTipLength);
    }

    // The name a plugin is shown by: untrusted display text, never an authenticated identity.
    public static (string Name, bool IsIdentity) DisplayName(ScheduledPlugin plugin)
    {
        if (plugin.Output?.Output.Titles is { IsEmpty: false } titles)
        {
            string title = DisplayText.Label(titles[0].Item.ToDisplayText()).Trim();
            if (title.Length > 0)
            {
                return (title + VisualSuffix(title, titles[0].Visual), false);
            }
        }

        string? metadata = plugin.Descriptor.Metadata.Title is { } value ? DisplayText.Label(value).Trim() : null;
        if (!string.IsNullOrEmpty(metadata))
        {
            return (metadata, false);
        }

        return (DisplayText.Identity(plugin.Id.Value), true);
    }

    // A title's visual in words, as display text, where nothing can be drawn. Bounded by the visual's own limits.
    public static string VisualText(OutputVisual? visual, bool includeIcon = true) => visual is null ? string.Empty : DisplayText.Label(visual.ToDescription(includeIcon));

    // The value of a title's visual, unless the title says it already ("CPU 24%" with a progress of 24).
    private static string VisualSuffix(string title, OutputVisual? visual)
    {
        string value = visual is null ? string.Empty : DisplayText.Label(visual.ToShortText()).Trim();
        return value.Length == 0 || ContainsWord(title, value) ? string.Empty : $" ({value})";
    }

    private static bool ContainsWord(string text, string word)
    {
        bool IsPart(int index) => index >= 0 && index < text.Length && char.IsLetterOrDigit(text[index]);
        for (int index = text.IndexOf(word, StringComparison.Ordinal); index >= 0; index = text.IndexOf(word, index + 1, StringComparison.Ordinal))
        {
            if (!IsPart(index - 1) && !IsPart(index + word.Length))
            {
                return true;
            }
        }

        return false;
    }

    // Plugin menus -----------------------------------------------------------------------------------------------------

    public static MenuModel PluginMenu(PluginId id, ScheduledPlugin? plugin)
    {
        var entries = ImmutableArray.CreateBuilder<MenuEntry>();
        entries.Add(MenuEntry.Host("Plugin: " + DisplayText.TruncateMiddle(DisplayText.Identity(id.Value), MaxMenuIdentityLength), enabled: false, emphasized: true));
        if (plugin is null)
        {
            entries.Add(MenuEntry.Host("This plugin is no longer tracked.", enabled: false));
            return new MenuModel(entries.ToImmutable());
        }

        entries.Add(MenuEntry.Separator(MenuOrigin.Host));
        if (plugin.Output is { } output)
        {
            ImmutableArray<MenuEntry> fromOutput = OutputEntries(plugin, output.Output);
            if (fromOutput.IsEmpty)
            {
                entries.Add(MenuEntry.Host("(The plugin printed no menu.)", enabled: false));
            }
            else
            {
                entries.AddRange(fromOutput);
            }
        }
        else
        {
            entries.Add(MenuEntry.Host("(No output available.)", enabled: false));
        }

        entries.Add(MenuEntry.Separator(MenuOrigin.Host));
        entries.AddRange(PluginControls(plugin));
        return new MenuModel(entries.ToImmutable());
    }

    // TrayWisp's controls for one plugin, also used in the host menu for plugins without an icon.
    public static ImmutableArray<MenuEntry> PluginControls(ScheduledPlugin plugin)
    {
        var entries = ImmutableArray.CreateBuilder<MenuEntry>();
        entries.Add(MenuEntry.Host("Status: " + StatusText(plugin), enabled: false, emphasized: true));
        bool refreshable = plugin.Eligibility == PluginEligibility.Eligible;
        entries.Add(MenuEntry.Host("Refresh now", new HostMenuCommand(HostCommandKind.RefreshPlugin, plugin.Id), enabled: refreshable, emphasized: true));
        entries.Add(MenuEntry.Host("Manage this plugin\u2026", new HostMenuCommand(HostCommandKind.ShowManagement, plugin.Id), emphasized: true));
        entries.Add(MenuEntry.Host("Plugin information\u2026", new HostMenuCommand(HostCommandKind.ShowPluginInfo, plugin.Id), emphasized: true));
        if (plugin.Eligibility == PluginEligibility.PendingApproval)
        {
            entries.Add(MenuEntry.Host("How to approve this plugin\u2026", new HostMenuCommand(HostCommandKind.ShowApprovalHelp, plugin.Id), emphasized: true));
        }

        return entries.ToImmutable();
    }

    // The plugin's titles shown in the dropdown, then its menu, in parser order and nesting, within the entry budgets.
    public static ImmutableArray<MenuEntry> OutputEntries(ScheduledPlugin plugin, PluginOutput output)
    {
        int budget = MaxMenuEntries;
        var nodes = new List<MenuNode?>();
        ImmutableArray<OutputTitle> titles = [.. output.Titles.Where(title => title.ShowInDropdown)];
        nodes.AddRange(titles.Select(title => title.Item));
        if (!titles.IsEmpty && !output.Items.IsEmpty)
        {
            nodes.Add(null);
        }

        nodes.AddRange(output.Items);
        return Level(plugin, nodes, titles, ref budget);
    }

    // The first nodes are those of the titles, in order.
    private static ImmutableArray<MenuEntry> Level(ScheduledPlugin plugin, IReadOnlyList<MenuNode?> nodes, ImmutableArray<OutputTitle> titles, ref int budget)
    {
        var entries = ImmutableArray.CreateBuilder<MenuEntry>();
        int shown = 0;
        int index = 0;
        for (; index < nodes.Count; index++)
        {
            if (shown == MaxEntriesPerLevel || budget == 0)
            {
                break;
            }

            MenuNode? node = nodes[index];
            budget--;
            shown++;
            if (node is not MenuItem item)
            {
                // A separator (or the one between titles and the menu).
                entries.Add(MenuEntry.Separator(MenuOrigin.Plugin));
                continue;
            }

            entries.Add(Entry(plugin, item, index < titles.Length ? titles[index].Visual : null, ref budget));
        }

        int omitted = nodes.Count - index;
        if (omitted > 0)
        {
            entries.Add(MenuEntry.Host(string.Create(CultureInfo.InvariantCulture, $"\u2026 {omitted} more entr{(omitted == 1 ? "y" : "ies")} not shown (TrayWisp limit)"), enabled: false));
        }

        return entries.ToImmutable();
    }

    private static MenuEntry Entry(ScheduledPlugin plugin, MenuItem item, OutputVisual? visual, ref int budget)
    {
        string text = DisplayText.Truncate(DisplayText.Label(item.ToDisplayText()), MaxLabelLength);
        if (text.Trim().Length == 0)
        {
            text = "(blank)";
        }

        // Menus draw no visuals: a title's value is in its tooltip instead.
        string visualText = VisualText(visual, includeIcon: false);
        string? toolTip = item.Format.Tooltip is { } tip ? DisplayText.Truncate(visualText.Length == 0 ? DisplayText.Label(tip) : visualText + "\n" + DisplayText.Label(tip), MaxEntryToolTipLength)
            : visualText.Length == 0 ? null : DisplayText.Truncate(visualText, MaxEntryToolTipLength);
        if (!item.Children.IsEmpty)
        {
            ImmutableArray<MenuEntry> children = Level(plugin, item.Children, [], ref budget);
            return MenuEntry.Item(text, MenuOrigin.Plugin, enabled: !item.IsDisabled, isChecked: item.IsChecked, toolTip: toolTip, children: children);
        }

        if (item.Action is not { } action || item.IsDisabled)
        {
            return MenuEntry.Item(text, MenuOrigin.Plugin, enabled: !item.IsDisabled, isChecked: item.IsChecked, toolTip: toolTip);
        }

        if (Unsupported(action) is { } reason)
        {
            // Shown so that the menu keeps the plugin's structure, but never activatable.
            return MenuEntry.Item(text, MenuOrigin.Plugin, enabled: false, isChecked: item.IsChecked, toolTip: "TrayWisp cannot carry out this entry's action: " + reason);
        }

        OutputActionBinding? binding = OutputActionBinding.Create(plugin, item);
        return MenuEntry.Item(text, MenuOrigin.Plugin, binding is null ? null : new OutputActionCommand(binding), enabled: binding is not null, isChecked: item.IsChecked, toolTip: toolTip);
    }

    // Why an action can never be carried out, from its form alone; null when it may be (after confirmation and checks).
    public static string? Unsupported(OutputAction action) => action switch
    {
        CommandAction { RunInTerminal: true } => "running a program in a terminal (terminal=true) is not supported.",
        CommandAction command when !OutputActionPolicy.IsSupportedExecutablePath(command.Executable, out _) => "only programs given by their full local path to an .exe file can be run.",
        UrlAction url when !OutputActionPolicy.IsSupportedUrl(url, out string? problem) => problem,
        _ => null,
    };

    // The host menu -------------------------------------------------------------------------------------------------------

    public static MenuModel HostMenu(PluginSchedulerSnapshot snapshot, HostState host, TrayView view)
    {
        var entries = ImmutableArray.CreateBuilder<MenuEntry>();
        entries.Add(MenuEntry.Host("TrayWisp " + DisplayText.Text(host.Version), enabled: false, emphasized: true));
        entries.Add(MenuEntry.Host("Status: " + HostStatus(snapshot, host).Status, enabled: false));
        entries.Add(MenuEntry.Host(Counts(snapshot), enabled: false));
        if (snapshot.Discovery.CompletedScans > 0 && !snapshot.Discovery.RootAvailable)
        {
            entries.Add(MenuEntry.Host("Plugin folder unavailable; TrayWisp keeps retrying", enabled: false));
        }

        if (snapshot.Discovery.UntrackedPlugins > 0)
        {
            entries.Add(MenuEntry.Host(string.Create(CultureInfo.InvariantCulture, $"{snapshot.Discovery.UntrackedPlugins} plugin(s) not tracked (limit {PluginScheduler.MaxTrackedPlugins})"), enabled: false));
        }

        if (!snapshot.CleanupBlocks.IsEmpty)
        {
            entries.Add(MenuEntry.Host(string.Create(CultureInfo.InvariantCulture, $"{snapshot.CleanupBlocks.Length} unconfirmed cleanup(s): processes may still be running"), enabled: false));
        }

        entries.Add(MenuEntry.Host("Plugin folder: " + DisplayText.TruncateMiddle(DisplayText.Identity(host.Root), MaxMenuIdentityLength), enabled: false));
        entries.Add(MenuEntry.Separator(MenuOrigin.Host));
        entries.Add(MenuEntry.Host("Manage plugins\u2026", new HostMenuCommand(HostCommandKind.ShowManagement), enabled: !host.IsStopping, emphasized: true, toolTip: "Review, approve, revoke, enable, disable and run plugins."));
        if (host.StatusBar is { } bar)
        {
            entries.Add(MenuEntry.Host("Status bar settings\u2026", new HostMenuCommand(HostCommandKind.ShowStatusBarSettings), enabled: !host.IsStopping, emphasized: true, toolTip: bar.Text));
            entries.Add(MenuEntry.Host(bar.IsEnabled ? "Hide status bar" : "Show status bar", new HostMenuCommand(HostCommandKind.ToggleStatusBar), enabled: !host.IsStopping && bar.CanToggle, emphasized: true, toolTip: bar.Text));
        }

        entries.Add(MenuEntry.Host("Reconcile now", new HostMenuCommand(HostCommandKind.Reconcile), enabled: host.IsRunning, emphasized: true, toolTip: "Scan the plugin folder and check every approval now."));
        if (!view.Overflow.IsEmpty)
        {
            entries.Add(MenuEntry.Host(
                string.Create(CultureInfo.InvariantCulture, $"More plugins ({view.Overflow.Length} without an icon)"),
                children: OverflowPages(snapshot, view.Overflow),
                emphasized: true));
        }

        entries.Add(MenuEntry.Host("Approval help\u2026", new HostMenuCommand(HostCommandKind.ShowApprovalHelp), emphasized: true));
        entries.Add(MenuEntry.Host("About and status\u2026", new HostMenuCommand(HostCommandKind.ShowStatus), emphasized: true));
        entries.Add(MenuEntry.Separator(MenuOrigin.Host));
        entries.Add(MenuEntry.Host("Exit TrayWisp", new HostMenuCommand(HostCommandKind.Exit), emphasized: true));
        return new MenuModel(entries.ToImmutable());
    }

    // Pages of plugins without an icon, each plugin with TrayWisp's controls only (no plugin output).
    private static ImmutableArray<MenuEntry> OverflowPages(PluginSchedulerSnapshot snapshot, ImmutableArray<PluginId> overflow)
    {
        var pages = ImmutableArray.CreateBuilder<MenuEntry>();
        for (int start = 0; start < overflow.Length; start += OverflowPageSize)
        {
            int end = Math.Min(start + OverflowPageSize, overflow.Length);
            ImmutableArray<MenuEntry> plugins = [.. overflow[start..end].Select(id => snapshot.Find(id) is { } plugin
                ? MenuEntry.Host(DisplayText.TruncateMiddle(DisplayText.Identity(id.Value), MaxMenuIdentityLength), children: PluginControls(plugin))
                : MenuEntry.Host(DisplayText.TruncateMiddle(DisplayText.Identity(id.Value), MaxMenuIdentityLength), enabled: false))];
            pages.Add(MenuEntry.Host(string.Create(CultureInfo.InvariantCulture, $"Plugins {MaxPluginIcons + start + 1}\u2013{MaxPluginIcons + end}"), children: plugins));
        }

        return pages.ToImmutable();
    }

    public static (IconVisual Visual, string Status) HostStatus(PluginSchedulerSnapshot snapshot, HostState host)
    {
        if (host.IsStopping)
        {
            return (IconVisual.Host, "Exiting");
        }

        return snapshot.Lifecycle switch
        {
            SchedulerLifecycle.Faulted => (IconVisual.HostWarning, "Stopped by an internal error: restart TrayWisp"),
            _ when snapshot.ExecutionHalted => (IconVisual.HostWarning, "Plugins halted: unconfirmed cleanups"),
            SchedulerLifecycle.NotStarted => (IconVisual.Host, "Starting"),
            SchedulerLifecycle.Running when snapshot.Discovery.CompletedScans == 0 => (IconVisual.Host, "Starting"),
            SchedulerLifecycle.Running when !snapshot.Discovery.RootAvailable => (IconVisual.HostWarning, "Plugin folder unavailable"),
            SchedulerLifecycle.Running => (IconVisual.Host, "Running"),
            _ => (IconVisual.HostWarning, "Stopped"),
        };
    }

    public static string Counts(PluginSchedulerSnapshot snapshot)
    {
        ImmutableArray<ScheduledPlugin> plugins = snapshot.Plugins;
        int pending = plugins.Count(plugin => plugin.Eligibility == PluginEligibility.PendingApproval);
        int busy = plugins.Count(plugin => plugin.Activity != PluginActivity.None);
        int problems = plugins.Count(plugin => plugin.Status is PluginScheduleStatus.Failed or PluginScheduleStatus.CleanupBlocked or PluginScheduleStatus.Unavailable or PluginScheduleStatus.Uncertain);
        return string.Create(CultureInfo.InvariantCulture, $"Plugins: {plugins.Length} \u00B7 {pending} pending approval \u00B7 {busy} running or queued \u00B7 {problems} with problems");
    }

    private static bool IsEmpty(PluginOutput output) => output.Titles.IsEmpty && output.Items.IsEmpty;

    // Windows ---------------------------------------------------------------------------------------------------------------

    // Says which moment an information window shows: it is a snapshot that never updates.
    public static (string Label, string Value) SnapshotField(PluginSchedulerSnapshot snapshot) =>
        ("Snapshot (does not update)", string.Create(CultureInfo.CurrentCulture, $"state at {snapshot.CreatedAtUtc.ToLocalTime():G}, revision {snapshot.Revision}; open this window again for the current state"));

    public static InfoContent PluginInformation(PluginId id, PluginSchedulerSnapshot snapshot, HostState host)
    {
        ScheduledPlugin? plugin = snapshot.Find(id);
        var fields = ImmutableArray.CreateBuilder<(string, string)>();
        fields.Add(("Plugin identity", DisplayText.Identity(id.Value)));
        fields.Add(("Plugin folder", DisplayText.Identity(host.Root)));
        fields.Add(SnapshotField(snapshot));
        if (plugin is null)
        {
            return new InfoContent("TrayWisp plugin information", fields.ToImmutable(), ["At the time of this snapshot, the plugin was no longer tracked."]);
        }

        fields.Add(("Status", StatusText(plugin)));
        fields.Add(("Eligibility", plugin.Eligibility.ToString()));
        fields.Add(("Approval check", plugin.ObservedTrustStatus?.ToString() ?? "not made yet"));
        fields.Add(("Refresh", plugin.RefreshInterval is { } interval ? "every " + interval : "manual only"));
        fields.Add(("Language", plugin.Descriptor.FileName.Language.ToString()));
        if (plugin.Descriptor.Metadata.Title is { } title)
        {
            fields.Add(("Metadata title (untrusted)", DisplayText.Label(title)));
        }

        if (plugin.LastRun is { } run)
        {
            fields.Add(("Last run", string.Create(CultureInfo.InvariantCulture, $"{run.Disposition}, {run.ExecutionStatus?.ToString() ?? "not started"}, cleanup {run.CleanupStatus}, {run.Duration.TotalSeconds:0.0} s")));
            string codes = string.Join(", ", run.ExecutionDiagnostics.Select(d => $"TW{(int)d.Code}")
                .Concat(run.TrustDiagnostics.Select(d => $"TW{(int)d.Code}"))
                .Concat(run.OutputDiagnostics.Select(d => $"TW{(int)d.Code}"))
                .Concat(run.SchedulerDiagnostics.Select(d => $"TW{(int)d.Code}"))
                .Distinct());
            fields.Add(("Last run diagnostics", codes.Length == 0 ? "none" : codes));
        }

        return new InfoContent(
            "TrayWisp plugin information",
            fields.ToImmutable(),
            [
                "Titles and menu entries come from the plugin's output and its metadata; they do not identify the plugin. The plugin identity above is its path in the plugin folder.",
                "Diagnostic codes are listed in docs/diagnostics.md, docs/execution-engine.md, docs/scheduling.md and docs/desktop-tray.md. Use the traywisp command line (status, run, logs) for details.",
            ]);
    }

    public static InfoContent ApprovalHelp(PluginId? id, HostState host)
    {
        string operand = id is not null && IsPlainPowerShellOperand(id.Value) ? "'" + id.Value + "'" : "'PLUGIN_ID'";
        string root = host.RootIsDefault ? string.Empty : (IsPlainPowerShellOperand(host.Root) ? " --root '" + host.Root + "'" : " --root 'PLUGIN_FOLDER'");
        string data = host.DataDirectoryIsDefault ? string.Empty : (IsPlainPowerShellOperand(host.DataDirectory) ? " --data-dir '" + host.DataDirectory + "'" : " --data-dir 'DATA_FOLDER'");
        var fields = ImmutableArray.CreateBuilder<(string, string)>();
        if (id is not null)
        {
            fields.Add(("Plugin identity", DisplayText.Identity(id.Value)));
        }

        fields.Add(("Plugin folder", DisplayText.Identity(host.Root)));
        return new InfoContent(
            "TrayWisp approval help",
            fields.ToImmutable(),
            [
                "TrayWisp never runs a plugin you have not approved. Choose Manage plugins in the TrayWisp menu to read a plugin's source and approve it there. With the traywisp command line instead:",
                "1. Show the plugin's fingerprint and the exact file it covers:",
                $"   traywisp inspect{root}{data} -- {operand}",
                "2. Read that file. Approval lets it run as you, with all of your access: it is consent, not a sandbox.",
                "3. Approve exactly the fingerprint you reviewed (copy it from inspect; TrayWisp never fills it in for you):",
                $"   traywisp approve --sha256 FINGERPRINT{root}{data} -- {operand}",
                "4. Choose Reconcile now in the TrayWisp menu, or wait for the next periodic check (every 30 seconds).",
                "To stop a plugin from running, use: traywisp revoke -- " + operand + " and then Reconcile now.",
            ]);
    }

    public static InfoContent HostStatusInformation(PluginSchedulerSnapshot snapshot, HostState host, ImmutableArray<DesktopDiagnostic> diagnostics)
    {
        var fields = ImmutableArray.CreateBuilder<(string, string)>();
        fields.Add(("Version", DisplayText.Text(host.Version)));
        fields.Add(SnapshotField(snapshot));
        fields.Add(("Status", HostStatus(snapshot, host).Status));
        fields.Add(("Plugin folder", DisplayText.Identity(host.Root)));
        fields.Add(("Approval store", DisplayText.Identity(host.TrustStorePath)));
        fields.Add(("Diagnostics folder (not written by the tray)", DisplayText.Identity(host.DiagnosticsDirectory)));
        fields.Add(("Plugins", Counts(snapshot)));
        fields.Add(("Plugin icons", string.Create(CultureInfo.InvariantCulture, $"{Math.Min(snapshot.Plugins.Length, MaxPluginIcons)} of at most {MaxPluginIcons}")));
        fields.Add(("Execution slots", string.Create(CultureInfo.InvariantCulture, $"{snapshot.AvailableSlots} free of {snapshot.MaxConcurrency}")));
        if (host.StatusBar is { } bar)
        {
            fields.Add(("Status bar", bar.Text));
            fields.Add(("Status bar settings", DisplayText.Identity(host.StatusBarPath)));
        }

        fields.Add(("Unconfirmed cleanups", snapshot.CleanupBlocks.Length.ToString(CultureInfo.InvariantCulture)));
        fields.Add(("Last scan", snapshot.Discovery.LastScanCompletedAtUtc is { } scanned ? scanned.ToLocalTime().ToString("G", CultureInfo.CurrentCulture) + (snapshot.Discovery.LastScanComplete ? "" : " (incomplete)") : "not yet"));
        var paragraphs = ImmutableArray.CreateBuilder<string>();
        paragraphs.Add("TrayWisp shows an icon, a tooltip and a menu per plugin. Windows decides where icons appear; new icons may be in the overflow area until you choose to show them.");
        paragraphs.Add("Recent scheduler diagnostics:");
        foreach (SchedulerDiagnostic diagnostic in snapshot.Diagnostics.TakeLast(16))
        {
            paragraphs.Add($"  TW{(int)diagnostic.Code} {diagnostic.Severity}: {DisplayText.Truncate(DisplayText.Text(diagnostic.Message), 400)}");
        }

        paragraphs.Add("Recent host diagnostics:");
        foreach (DesktopDiagnostic diagnostic in diagnostics.TakeLast(16))
        {
            paragraphs.Add($"  {diagnostic.CodeText} {diagnostic.Severity}: {DisplayText.Truncate(DisplayText.Text(diagnostic.Message), 400)}");
        }

        return new InfoContent("About TrayWisp", fields.ToImmutable(), paragraphs.ToImmutable());
    }

    // Confirmations -----------------------------------------------------------------------------------------------------

    public static ConfirmationContent UrlConfirmation(OutputActionBinding binding, UrlAction action, HostState host)
    {
        var fields = ImmutableArray.CreateBuilder<(string, string)>();
        fields.Add(("Plugin", DisplayText.Identity(binding.PluginId.Value)));
        fields.Add(("Plugin folder", DisplayText.Identity(host.Root)));
        fields.Add(("Menu entry (from the plugin)", DisplayText.Truncate(DisplayText.Label(binding.Item.ToDisplayText()), MaxLabelLength)));
        fields.Add(("URL", DisplayText.Identity(action.Url.OriginalString)));
        var notes = ImmutableArray.CreateBuilder<string>();
        notes.Add("The URL is handed to your default web browser exactly as shown. TrayWisp does not check where it leads.");
        notes.Add(action.RefreshesPlugin ? "After the handoff, the plugin will be refreshed (refresh=true)." : "The plugin is not refreshed afterwards.");
        return new ConfirmationContent("TrayWisp: open a link for a plugin?", "TrayWisp is acting on behalf of a plugin. Open this link?", fields.ToImmutable(), false, [], notes.ToImmutable(), "Open link");
    }

    public static ConfirmationContent CommandConfirmation(OutputActionBinding binding, CommandAction action, HostState host, TimeSpan timeout)
    {
        var fields = ImmutableArray.CreateBuilder<(string, string)>();
        fields.Add(("Plugin", DisplayText.Identity(binding.PluginId.Value)));
        fields.Add(("Plugin folder", DisplayText.Identity(host.Root)));
        fields.Add(("Menu entry (from the plugin)", DisplayText.Truncate(DisplayText.Label(binding.Item.ToDisplayText()), MaxLabelLength)));
        fields.Add(("Program", DisplayText.Identity(action.Executable)));
        var notes = ImmutableArray.CreateBuilder<string>();
        notes.Add("The program runs as you, with all of your access. TrayWisp does not sandbox it.");
        notes.Add("The arguments are passed separately, exactly as listed, without a shell. If the program is itself a shell or an interpreter, it may treat its arguments as commands.");
        notes.Add(string.Create(CultureInfo.InvariantCulture, $"It runs in the background without a window and is stopped after {timeout.TotalSeconds:0} seconds. Its output is discarded."));
        notes.Add(action.RefreshesPlugin ? "If it succeeds, the plugin will be refreshed (refresh=true)." : "The plugin is not refreshed afterwards.");
        return new ConfirmationContent(
            "TrayWisp: run a program for a plugin?",
            "TrayWisp is acting on behalf of a plugin. Run this program?",
            fields.ToImmutable(),
            true,
            [.. action.Arguments.Select(DisplayText.Identity)],
            notes.ToImmutable(),
            "Run program");
    }

    // A value that can be shown inside single quotes in a PowerShell command line without being misread: printable ASCII,
    // no quote, not starting with '-'.
    private static bool IsPlainPowerShellOperand(string value) => value.Length > 0 && value[0] != '-' && value.All(c => c is >= ' ' and <= '~' && c != '\'');
}

// What the presenter needs to know about the host.
internal sealed record HostState(string Version, string Root, bool RootIsDefault, string DataDirectory, bool DataDirectoryIsDefault, string TrustStorePath, string DiagnosticsDirectory)
{
    // The folder of the plugin preferences (written only when the user enables or disables a plugin), and their file.
    public string SettingsDirectory { get; init; } = string.Empty;

    public string PreferencesPath { get; init; } = string.Empty;

    public string StatusBarPath { get; init; } = string.Empty;

    // The status bar as it is now; null when the host has none.
    public StatusBarState? StatusBar { get; init; }

    public bool IsRunning { get; init; } = true;

    public bool IsStopping { get; init; }
}

// The status bar, for the host menu and the status window. Text is fixed text.
internal sealed record StatusBarState(string Text, bool IsEnabled, bool CanToggle);
