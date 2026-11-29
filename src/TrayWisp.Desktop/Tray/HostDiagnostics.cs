using System.Collections.Immutable;
using System.Globalization;
using TrayWisp.Core.Plugins;

namespace TrayWisp.Desktop.Tray;

// Desktop host diagnostics, TW900-TW999 (docs/desktop-tray.md, "Diagnostics") and TW1000-TW1049 (the status bar,
// docs/status-bar.md, "Diagnostics"). Execution (TW600-TW699), trust
// (TW500-TW599) and scheduler (TW700-TW799) diagnostics keep their own codes.
internal enum DesktopDiagnosticCode
{
    // Host lifecycle: TW900-TW909.
    StartupArgumentsInvalid = 900,
    ConfigurationInvalid = 901,
    AlreadyRunning = 902,
    PreviousInstanceAbandoned = 903,
    PluginRootUnavailable = 904,
    SchedulerFaulted = 905,
    ExecutionHalted = 906,
    StartupFailed = 907,
    SnapshotObserverFailed = 908,

    // Native notification area: TW910-TW919.
    IconCreationFailed = 910,
    IconUpdateFailed = 911,
    IconBudgetExceeded = 912,
    NotificationAreaRestarted = 913,
    IconRemovalFailed = 914,

    // Action bindings: TW920-TW929.
    ActionStale = 920,
    ActionBusy = 921,
    ActionHostStopping = 922,
    ActionRejected = 923,

    // Trust at activation: TW930.
    ActionTrustDenied = 930,

    // Management: approval and revocation: TW931-TW934.
    PluginApproved = 931,
    PluginNotApproved = 932,
    PluginRevoked = 933,
    PluginNotRevoked = 934,

    // Management: source review: TW935.
    SourceNotReviewed = 935,

    // Management: an explicit approval check: TW936.
    ApprovalChecked = 936,

    // Targets and confirmation: TW940-TW949.
    ActionUnsupportedTarget = 940,
    ActionUnsupportedTerminal = 941,
    ActionCancelledByUser = 945,

    // URL handoff: TW950-TW959.
    UrlHandedOff = 950,
    UrlHandoffFailed = 951,

    // Command actions: TW960-TW969.
    CommandSucceeded = 960,
    CommandFailed = 961,
    CommandTimedOut = 962,
    CommandCancelled = 963,
    CommandStartFailed = 964,

    // Incomplete action cleanup: TW970-TW974.
    CommandCleanupIncomplete = 970,

    // Refresh requests: TW975-TW979.
    RefreshRequested = 975,
    RefreshRejected = 976,

    // Shutdown: TW980-TW989.
    ShutdownIncomplete = 980,
    ShutdownFailed = 981,
    UrlHandoffOutstanding = 982,
    ShutdownStepFailed = 983,

    // Management work outstanding at shutdown: TW984.
    ManagementOutstanding = 984,

    // Windows: TW990-TW991.
    WindowCloseFailed = 990,
    ManagementWindowFailed = 991,

    // Management operations and preferences: TW992-TW998.
    ManagementRejected = 992,
    ManagementFailed = 993,
    PreferencesUnavailable = 994,
    PreferenceSaved = 995,
    PreferenceNotSaved = 996,
    PreferencesReloaded = 997,
    EnablementLimitReached = 998,

    // Bounds: TW999.
    DiagnosticLimitReached = 999,

    // Status bar: settings: TW1000-TW1009.
    StatusBarSettingsUnavailable = 1000,
    StatusBarSaved = 1001,
    StatusBarNotSaved = 1002,
    StatusBarConflict = 1003,
    StatusBarReloaded = 1004,
    StatusBarRejected = 1005,
    StatusBarSaveFailed = 1006,

    // Status bar: monitors and display: TW1010-TW1019.
    StatusBarMonitorUnavailable = 1010,
    StatusBarMonitorLimit = 1011,
    StatusBarDisplayFailed = 1012,
    StatusBarDpiUnaware = 1013,
    StatusBarForegroundFailed = 1014,

    // Status bar: windows and menus: TW1020-TW1029.
    StatusBarWindowFailed = 1020,
    StatusBarPlacementFailed = 1021,
    StatusBarCloseFailed = 1022,
    StatusBarMenuFailed = 1023,
    StatusBarSettingsWindowFailed = 1024,
    StatusBarMenuCloseFailed = 1025,

    // Status bar: content: TW1030-TW1039.
    StatusBarTitlesOmitted = 1030,
    StatusBarFormatIgnored = 1031,

    // Status bar: shutdown: TW1040.
    StatusBarOutstanding = 1040,
}

internal enum DesktopDiagnosticSeverity
{
    Info,
    Warning,
    Error,
}

// One host diagnostic. The message is fixed text plus display-escaped identities; it never contains URLs, program paths,
// arguments, plugin output, standard error, environment values or exception messages.
internal sealed record DesktopDiagnostic(DateTimeOffset AtUtc, DesktopDiagnosticSeverity Severity, DesktopDiagnosticCode Code, string Message, PluginId? Plugin = null)
{
    public string CodeText => $"TW{(int)Code}";
}

// The most recent host diagnostics, in memory only (never written to disk or sent anywhere), bounded.
internal sealed class HostDiagnostics(TimeProvider time)
{
    public const int Capacity = 64;

    private readonly object _gate = new();
    private readonly Queue<DesktopDiagnostic> _items = new();
    private long _dropped;

    public DesktopDiagnostic Add(DesktopDiagnosticSeverity severity, DesktopDiagnosticCode code, string message, PluginId? plugin = null)
    {
        var diagnostic = new DesktopDiagnostic(time.GetUtcNow(), severity, code, message, plugin);
        lock (_gate)
        {
            while (_items.Count >= Capacity)
            {
                _items.Dequeue();
                _dropped++;
            }

            _items.Enqueue(diagnostic);
        }

        return diagnostic;
    }

    // Oldest first, preceded by a TW999 summary when older entries were dropped.
    public ImmutableArray<DesktopDiagnostic> Snapshot()
    {
        lock (_gate)
        {
            return _dropped == 0
                ? [.. _items]
                : [new DesktopDiagnostic(_items.Peek().AtUtc, DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.DiagnosticLimitReached, string.Create(CultureInfo.InvariantCulture, $"{_dropped} earlier host diagnostic(s) were dropped.")), .. _items];
        }
    }
}
