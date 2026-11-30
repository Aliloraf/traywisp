using System.Collections.Immutable;
using System.Globalization;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Core.StatusBar;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Scheduling;

namespace TrayWisp.Desktop.StatusBar;

// Pure mapping from the scheduler's snapshot and the layout to what the bars show (docs/status-bar.md). It keeps nothing:
// what the snapshot does not publish is not shown, and every action is bound here, anew, to the publication it is shown from.
// No native objects, no I/O, no clock.
internal static class BarPresenter
{
    // Titles shown per widget, and over all widgets of the bar.
    public const int MaxTitlesPerWidget = 16;

    public const int MaxTitles = 128;

    public const int MaxLabelLength = TrayPresenter.MaxLabelLength;

    public const int MaxToolTipLength = TrayPresenter.MaxEntryToolTipLength;

    public const int MaxPlaceholderIdentityLength = 40;

    // Longest identity in a tooltip and in the overflow menu.
    private const int MaxToolTipIdentityLength = 120;

    public static BarView Present(PluginSchedulerSnapshot snapshot, HostState host, StatusBarConfiguration configuration, BarStyle style, Func<string, bool> isInstalled)
    {
        var budget = new Budget { Titles = MaxTitles };
        ImmutableArray<BarWidgetView> Group(ImmutableArray<PluginId> ids) =>
            [.. ids.Take(StatusBarLayout.MaxWidgets).Select(id => Widget(id, snapshot, style, isInstalled, budget))];

        ImmutableArray<BarWidgetView> left = Group(configuration.Layout.Left);
        ImmutableArray<BarWidgetView> center = Group(configuration.Layout.Center);
        ImmutableArray<BarWidgetView> right = Group(configuration.Layout.Right);
        string hostToolTip = DisplayText.Truncate("TrayWisp\n" + TrayPresenter.HostStatus(snapshot, host).Status + "\n" + TrayPresenter.Counts(snapshot), MaxToolTipLength);
        return new BarView(left, center, right, budget.Omitted, budget.Ignored, hostToolTip);
    }

    // Fictional widgets in the draft's layout: labels made from the identities, no output, no actions.
    public static BarView Preview(StatusBarConfiguration configuration)
    {
        int sample = 0;
        ImmutableArray<BarWidgetView> Group(ImmutableArray<PluginId> ids) =>
        [
            .. ids.Take(StatusBarLayout.MaxWidgets).Select(id =>
            {
                sample++;
                string text = string.Create(CultureInfo.InvariantCulture, $"Sample {sample}");
                string toolTip = DisplayText.Truncate("Sample text for " + Identity(id, MaxToolTipIdentityLength), MaxToolTipLength);
                return new BarWidgetView(id, BarWidgetState.Output, [new BarSegment(text, toolTip, true, null, null, null, null)], string.Empty, toolTip, toolTip);
            }),
        ];

        return new BarView(Group(configuration.Layout.Left), Group(configuration.Layout.Center), Group(configuration.Layout.Right), 0, 0, "TrayWisp");
    }

    public static BarWidgetState State(ScheduledPlugin? plugin, PluginSchedulerSnapshot snapshot)
    {
        if (snapshot.Lifecycle == SchedulerLifecycle.Faulted || snapshot.ExecutionHalted)
        {
            return BarWidgetState.Halted;
        }

        if (snapshot.Lifecycle != SchedulerLifecycle.Running)
        {
            return BarWidgetState.Stopped;
        }

        if (plugin is null)
        {
            return BarWidgetState.Missing;
        }

        return plugin.Eligibility switch
        {
            PluginEligibility.Eligible when plugin.Output is { } output => output.Output.Titles.IsEmpty ? BarWidgetState.NoTitle : BarWidgetState.Output,
            PluginEligibility.Eligible when plugin.Status is PluginScheduleStatus.Queued or PluginScheduleStatus.Running => BarWidgetState.Busy,
            PluginEligibility.Eligible when plugin.Status == PluginScheduleStatus.Failed => BarWidgetState.Failed,
            PluginEligibility.Eligible => BarWidgetState.NoOutput,
            PluginEligibility.CleanupBlocked => BarWidgetState.CleanupBlocked,
            PluginEligibility.UnsupportedLanguage => BarWidgetState.UnsupportedLanguage,
            PluginEligibility.Disabled => BarWidgetState.Disabled,
            PluginEligibility.AwaitingTrustCheck => BarWidgetState.AwaitingTrustCheck,
            PluginEligibility.PendingApproval => BarWidgetState.PendingApproval,
            _ => BarWidgetState.Unavailable,
        };
    }

    // Fixed text: never plugin-controlled.
    public static string StateText(BarWidgetState state) => state switch
    {
        BarWidgetState.Output => "up to date",
        BarWidgetState.NoTitle => "no title",
        BarWidgetState.Missing => "not found",
        BarWidgetState.PendingApproval => "approval required",
        BarWidgetState.Disabled => "disabled",
        BarWidgetState.AwaitingTrustCheck => "checking approval",
        BarWidgetState.Busy => "running",
        BarWidgetState.NoOutput => "no output yet",
        BarWidgetState.Failed => "last run failed",
        BarWidgetState.CleanupBlocked => "blocked: cleanup unconfirmed",
        BarWidgetState.UnsupportedLanguage => "unsupported language",
        BarWidgetState.Stopped => "TrayWisp is not running plugins",
        BarWidgetState.Halted => "TrayWisp halted",
        _ => "unavailable",
    };

    // The overflow control's menu: the collapsed widgets, in layout order, each named by its identity.
    public static MenuModel OverflowMenu(ImmutableArray<PluginId> collapsed, PluginSchedulerSnapshot snapshot)
    {
        var entries = ImmutableArray.CreateBuilder<MenuEntry>();
        entries.Add(MenuEntry.Host(string.Create(CultureInfo.InvariantCulture, $"{collapsed.Length} widget(s) do not fit"), enabled: false, emphasized: true));
        entries.Add(MenuEntry.Separator(MenuOrigin.Host));
        foreach (PluginId id in collapsed.Take(StatusBarLayout.MaxWidgets))
        {
            string text = Identity(id, TrayPresenter.MaxMenuIdentityLength) + ": " + StateText(State(snapshot.Find(id), snapshot));
            entries.Add(MenuEntry.Host(text, new BarWidgetMenuCommand(id), toolTip: DisplayText.Truncate(DisplayText.Identity(id.Value), MaxToolTipLength)));
        }

        return new MenuModel(entries.ToImmutable());
    }

    public static string Identity(PluginId id, int maxLength) => DisplayText.TruncateMiddle(DisplayText.Identity(id.Value), maxLength);

    private static BarWidgetView Widget(PluginId id, PluginSchedulerSnapshot snapshot, BarStyle style, Func<string, bool> isInstalled, Budget budget)
    {
        ScheduledPlugin? plugin = snapshot.Find(id);
        BarWidgetState state = State(plugin, snapshot);
        ImmutableArray<BarSegment> segments = [];
        int omitted = 0;
        if (state == BarWidgetState.Output)
        {
            segments = Segments(plugin!, plugin!.Output!.Output.Titles, style, isInstalled, budget, out omitted);
            if (segments.IsEmpty)
            {
                state = BarWidgetState.NoTitle;
            }
        }

        string identity = Identity(id, MaxToolTipIdentityLength);
        string status = state == BarWidgetState.Output ? TrayPresenter.StatusText(plugin!) : Capitalize(StateText(state));
        string more = omitted > 0 ? string.Create(CultureInfo.InvariantCulture, $"\n{omitted} more title(s) not shown") : string.Empty;
        string toolTip = DisplayText.Truncate($"{identity}\n{status}{more}", MaxToolTipLength);
        string placeholder = segments.IsEmpty ? DisplayText.Truncate(Identity(id, MaxPlaceholderIdentityLength) + ": " + StateText(state), MaxLabelLength) : string.Empty;
        return new BarWidgetView(id, state, segments, placeholder, toolTip, $"Widget of plugin {identity}: {status}");
    }

    private static ImmutableArray<BarSegment> Segments(ScheduledPlugin plugin, ImmutableArray<OutputTitle> titles, BarStyle style, Func<string, bool> isInstalled, Budget budget, out int omitted)
    {
        // Bounded before anything is created.
        int count = Math.Min(Math.Min(titles.Length, MaxTitlesPerWidget), budget.Titles);
        budget.Titles -= count;
        omitted = titles.Length - count;
        budget.Omitted += omitted;
        string identity = Identity(plugin.Id, MaxToolTipIdentityLength);
        string more = omitted > 0 ? string.Create(CultureInfo.InvariantCulture, $"\n{omitted} more title(s) not shown") : string.Empty;
        var segments = ImmutableArray.CreateBuilder<BarSegment>(count);
        for (int i = 0; i < count; i++)
        {
            MenuItem item = titles[i].Item;
            string text = DisplayText.Truncate(DisplayText.Label(item.ToDisplayText()), MaxLabelLength);
            OutputActionBinding? binding = null;
            string note = string.Empty;
            if (item.Action is { } action && !item.IsDisabled)
            {
                if (TrayPresenter.Unsupported(action) is { } reason)
                {
                    note = "\nTrayWisp cannot carry out its action: " + reason;
                }
                else
                {
                    binding = OutputActionBinding.Create(plugin, item);
                }
            }

            // TrayWisp's own lines first and in full, then the plugin's text: it cannot push them out or imitate them above.
            string own = identity + more + note;
            OutputVisual? visual = titles[i].Visual;
            string tip = string.Join('\n', new[] { TrayPresenter.VisualText(visual, includeIcon: false), DisplayText.Label(item.Format.Tooltip) }.Where(line => line.Length > 0));
            tip = tip.Length == 0 ? string.Empty : "\n—\n" + tip;
            segments.Add(new BarSegment(
                text.Trim().Length == 0 ? "(blank)" : text,
                DisplayText.Truncate(own + tip, MaxToolTipLength),
                !item.IsDisabled,
                Color(item.Format.Color, style, budget),
                Size(item.Format.Size, style),
                Font(item.Format.Font, isInstalled, budget),
                binding,
                visual,
                TrayPresenter.VisualText(visual)));
        }

        return segments.MoveToImmutable();
    }

    // A colour hint is used only where it is readable on the bar, and never in high contrast.
    private static OutputColor? Color(TextColor? hint, BarStyle style, Budget budget)
    {
        if (hint is null || style.IsHighContrast)
        {
            return null;
        }

        OutputColor color = style.IsDark ? hint.Dark : hint.Light;
        if (StatusBarContrast.Ratio(color, style.Background) >= StatusBarContrast.MinimumRatio)
        {
            return color;
        }

        budget.Ignored++;
        return null;
    }

    // A size hint (points) is limited to the bar's own range and to what fits its height.
    private static double? Size(double? points, BarStyle style) =>
        points is { } value && double.IsFinite(value)
            ? Math.Clamp(value * 96 / 72, StatusBarAppearance.MinFontSize, Math.Max(StatusBarAppearance.MinFontSize, Math.Min(StatusBarAppearance.MaxFontSize, style.Height / StatusBarAppearance.LineHeightFactor)))
            : null;

    // A font hint is used only when it is exactly the name of an installed family; it is never interpreted in any other way.
    private static string? Font(string? hint, Func<string, bool> isInstalled, Budget budget)
    {
        if (hint is null)
        {
            return null;
        }

        if (StatusBarAppearance.IsValidFontFamily(hint) && isInstalled(hint))
        {
            return hint;
        }

        budget.Ignored++;
        return null;
    }

    private static string Capitalize(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    private sealed class Budget
    {
        public int Titles { get; set; }

        public int Omitted { get; set; }

        public int Ignored { get; set; }
    }
}
