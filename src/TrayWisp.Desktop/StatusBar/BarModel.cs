using System.Collections.Immutable;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.StatusBar;
using TrayWisp.Desktop.Tray;
using TrayWisp.Desktop.Ui;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.StatusBar;

namespace TrayWisp.Desktop.StatusBar;

// What a widget is, for display. Never a trust state: whether a plugin may run or act is decided by the scheduler.
internal enum BarWidgetState
{
    // The titles of the output the scheduler publishes now.
    Output,

    // Published output without a title (or whose titles exceed the bar's limit): reachable through its menu.
    NoTitle,

    // Not tracked: the plugin does not exist (now). Its place in the layout is kept.
    Missing,
    PendingApproval,
    Disabled,
    AwaitingTrustCheck,

    // Running or queued, with nothing published yet.
    Busy,

    // Eligible, with nothing published and nothing failed.
    NoOutput,
    Failed,
    CleanupBlocked,
    UnsupportedLanguage,
    Unavailable,

    // The scheduler has not started, is stopping or has stopped.
    Stopped,

    // The scheduler launches nothing more (faulted or halted).
    Halted,
}

// One displayed title: display text, the formatting that is applied, and the exact output item it shows. Binding is the title's
// own action, bound to the publication the text comes from; null when a click opens the plugin's menu instead. Visual is what is
// drawn beside the text, and VisualText the same in words, as display text: decoration of this title, with no action of its own.
internal sealed record BarSegment(string Text, string ToolTip, bool IsEnabled, OutputColor? Color, double? FontSize, string? FontFamily, OutputActionBinding? Binding, OutputVisual? Visual = null, string VisualText = "");

// One widget. Segments are empty for a placeholder, which shows Placeholder and has no action.
internal sealed record BarWidgetView(PluginId Id, BarWidgetState State, ImmutableArray<BarSegment> Segments, string Placeholder, string ToolTip, string AutomationName)
{
    public bool IsPlaceholder => Segments.IsEmpty;
}

// What every bar shows. Shared by all bar windows; nothing in it depends on a monitor.
internal sealed class BarView(ImmutableArray<BarWidgetView> left, ImmutableArray<BarWidgetView> center, ImmutableArray<BarWidgetView> right, int omittedTitles, int ignoredFormats, string hostToolTip)
{
    public static BarView Empty { get; } = new([], [], [], 0, 0, "TrayWisp");

    public ImmutableArray<BarWidgetView> Left { get; } = left;

    public ImmutableArray<BarWidgetView> Center { get; } = center;

    public ImmutableArray<BarWidgetView> Right { get; } = right;

    // Titles not shown because of the limits per widget and per bar.
    public int OmittedTitles { get; } = omittedTitles;

    // Title formatting hints that are not applied (fonts that are not installed, unreadable colours).
    public int IgnoredFormats { get; } = ignoredFormats;

    public string HostToolTip { get; } = hostToolTip;

    public IEnumerable<BarWidgetView> All => Left.Concat(Center).Concat(Right);
}

// The system's theme, and its colours in high contrast.
internal sealed record BarTheme(ThemeKind Kind, OutputColor Background, OutputColor Foreground, OutputColor Highlight);

// The resolved look of the bar. High contrast replaces every configured colour and the transparency.
internal sealed record BarStyle(
    StatusBarEdge Edge,
    bool IsDark,
    bool IsHighContrast,
    OutputColor Background,
    OutputColor Foreground,
    OutputColor Muted,
    OutputColor Separator,
    OutputColor Accent,
    OutputColor Hover,
    OutputColor Pressed,
    double BackgroundOpacity,
    string FontFamily,
    int FontSize,
    int Height,
    int Padding,
    int Spacing,
    int CornerRadius,
    bool ShowSeparators)
{
    public static readonly OutputColor DarkBackground = new(0x20, 0x23, 0x29);
    public static readonly OutputColor DarkForeground = new(0xE5, 0xE7, 0xEB);
    public static readonly OutputColor LightBackground = new(0xF4, 0xF5, 0xF9);
    public static readonly OutputColor LightForeground = new(0x1B, 0x1F, 0x2A);

    // isInstalled decides whether a family name is one of the installed ones; any other name falls back to the default.
    public static BarStyle Resolve(StatusBarConfiguration configuration, BarTheme theme, Func<string, bool> isInstalled)
    {
        StatusBarAppearance look = configuration.Appearance;
        bool highContrast = theme.Kind == ThemeKind.HighContrast;
        bool dark = look.Theme == StatusBarTheme.Dark || (look.Theme == StatusBarTheme.System && theme.Kind == ThemeKind.Dark);
        OutputColor background = dark ? DarkBackground : LightBackground;
        OutputColor foreground = dark ? DarkForeground : LightForeground;
        if (highContrast)
        {
            background = theme.Background;
            foreground = theme.Foreground;
        }
        else if (look is { Background: { } customBackground, Foreground: { } customForeground })
        {
            background = customBackground;
            foreground = customForeground;
        }

        dark = StatusBarContrast.IsDark(background);
        OutputColor accent = highContrast ? theme.Foreground : dark ? new OutputColor(0xB9, 0xAA, 0xF6) : new OutputColor(0x5B, 0x45, 0xB0);
        return new BarStyle(
            configuration.Edge,
            dark,
            highContrast,
            background,
            foreground,
            highContrast ? foreground : Readable(Mix(background, foreground, 0.72), background, foreground),
            highContrast ? foreground : Mix(background, foreground, 0.22),
            Readable(accent, background, foreground),
            highContrast ? theme.Highlight : Mix(background, foreground, 0.14),
            highContrast ? theme.Highlight : Mix(background, foreground, 0.24),
            highContrast ? 1 : look.BackgroundOpacityPercent / 100.0,
            isInstalled(look.FontFamily) ? look.FontFamily : StatusBarAppearance.DefaultFontFamily,
            look.FontSize,
            look.Height,
            look.HorizontalPadding,
            look.WidgetSpacing,
            look.CornerRadius,
            look.ShowSeparators);
    }

    private static OutputColor Readable(OutputColor color, OutputColor background, OutputColor fallback) =>
        StatusBarContrast.Ratio(color, background) >= StatusBarContrast.MinimumRatio ? color : fallback;

    private static OutputColor Mix(OutputColor from, OutputColor to, double amount)
    {
        byte Channel(byte a, byte b) => (byte)Math.Round(a + ((b - a) * amount), MidpointRounding.AwayFromZero);
        return new OutputColor(Channel(from.Red, to.Red), Channel(from.Green, to.Green), Channel(from.Blue, to.Blue));
    }
}

// What the user did on a bar. Delivered on the UI thread, only while the window is active.
internal abstract record BarInput;

// TrayWisp's own control.
internal sealed record BarHostInput : BarInput;

// The overflow control, with the widgets collapsed in that window, in layout order.
internal sealed record BarOverflowInput(ImmutableArray<PluginId> Collapsed) : BarInput;

// A widget. Segment is the exact segment that was pressed, also when the bar shows newer output meanwhile; null for a placeholder.
internal sealed record BarWidgetInput(PluginId Id, BarSegment? Segment, bool WantsMenu) : BarInput;

// Opens a widget's menu (from the overflow menu). Handled by the controller, never by the tray host.
internal sealed class BarWidgetMenuCommand(PluginId plugin) : MenuCommand
{
    public PluginId Plugin { get; } = plugin;
}

// Where a menu opens.
internal enum BarAnchorKind
{
    Host,
    Overflow,
    Widget,
}

internal sealed record BarAnchor(BarAnchorKind Kind, PluginId? Plugin = null)
{
    public static BarAnchor Host { get; } = new(BarAnchorKind.Host);

    public static BarAnchor Overflow { get; } = new(BarAnchorKind.Overflow);

    public static BarAnchor Widget(PluginId id) => new(BarAnchorKind.Widget, id);
}

// One native bar window. Implemented in WPF; tests use a fake. Every member is called on the UI thread.
internal interface IBarWindow
{
    // Raised when the window has closed, by Close or otherwise. A closed window is never used again.
    event Action? Closed;

    // Raised when its DPI or frame may no longer be the one that was placed.
    event Action? GeometryChanged;

    event Action<BarInput>? Input;

    // Its frame in physical pixels, when known.
    StatusBarRect? Bounds { get; }

    // Moves the window, without activating it or changing its z-order.
    void Place(StatusBarRect frame);

    void Apply(BarView view, BarStyle style, bool alwaysOnTop);

    // Shows the window without activating it.
    void Show();

    void Hide();

    // Opens the window's one menu. command is called for a click, before or after the menu has ended, but never for a menu that
    // CloseMenu or Deactivate made inert; closed is called once, when the menu has ended. When it throws, part of the menu may
    // exist: CloseMenu tells.
    void OpenMenu(BarAnchor anchor, MenuModel menu, Action<MenuCommand> command, Action closed);

    // Makes the menu inert at once, whatever else happens. Returns only when the window has no menu any more; throws while one may
    // still exist, and can then be called again, also after the window has closed.
    void CloseMenu();

    // Shows nothing of plugins and ignores all input from now on, whatever else fails. A menu becomes inert, and is closed by
    // CloseMenu.
    void Deactivate();

    // Returns only when the window has ended (at most one Closed was raised); throws while it may still exist.
    void Close();
}

// The status bar settings window. Every member is called on the UI thread.
internal interface IStatusBarSettingsWindow
{
    event Action? Closed;

    void Present();

    // Returns only when the window has ended; throws while it may still exist.
    void Close();
}

// Monitors, system theme, fonts and windows. Every member is called on the UI thread and raises its events there.
internal interface IBarPlatform
{
    // Monitors, work areas or the primary monitor may have changed.
    event Action? DisplaysChanged;

    // The system theme, high contrast or the set of known fonts may have changed.
    event Action? AppearanceChanged;

    bool IsPerMonitorAware { get; }

    // Starts or stops the display notifications. Both may be called repeatedly; what fails stays owned for another call.
    void StartNotifications();

    void StopNotifications();

    StatusBarMonitorInventory GetMonitors();

    // The foreground window's geometry, or null when there is none or it cannot be observed.
    StatusBarForeground? GetForeground();

    BarTheme GetTheme();

    // The installed font families, by name; empty until they are known (AppearanceChanged follows).
    ImmutableArray<string> GetFonts();

    IBarWindow CreateWindow();

    IStatusBarSettingsWindow CreateSettingsWindow(StatusBarSettingsViewModel viewModel);
}

// The status bar settings of the host's plugin root. Both members block and are called on the thread pool only.
internal interface IStatusBarStore
{
    StatusBarReadResult Read(CancellationToken cancellationToken);

    StatusBarWriteResult Save(StatusBarConfiguration configuration, StatusBarRevision expected, CancellationToken cancellationToken);
}

internal sealed class HostStatusBarStore(StatusBarStore store, string root) : IStatusBarStore
{
    public StatusBarReadResult Read(CancellationToken cancellationToken) => store.Read(root, cancellationToken);

    public StatusBarWriteResult Save(StatusBarConfiguration configuration, StatusBarRevision expected, CancellationToken cancellationToken) => store.Save(root, configuration, expected, cancellationToken);
}

// What the host needs to offer the status bar. Initial is what was read at startup.
internal sealed record StatusBarSetup(IStatusBarStore Store, IBarPlatform Platform, StatusBarReadResult Initial);

// What the tray menu and the management window show of the status bar.
internal interface IStatusBarEntry
{
    string Status { get; }

    // Why the settings are unknown, or null.
    string? Problem { get; }

    void OpenSettings();
}
