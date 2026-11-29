using System.Collections.Immutable;

namespace TrayWisp.Core.StatusBar;

/// <summary>A rectangle in physical pixels of the virtual desktop. Coordinates can be negative.</summary>
/// <param name="Left">The left edge.</param>
/// <param name="Top">The top edge.</param>
/// <param name="Right">The right edge (exclusive).</param>
/// <param name="Bottom">The bottom edge (exclusive).</param>
public readonly record struct StatusBarRect(int Left, int Top, int Right, int Bottom)
{
    /// <summary>The width; negative for an inverted rectangle.</summary>
    public long Width => (long)Right - Left;

    /// <summary>The height; negative for an inverted rectangle.</summary>
    public long Height => (long)Bottom - Top;

    /// <summary>Whether nothing lies inside.</summary>
    public bool IsEmpty => Width <= 0 || Height <= 0;

    /// <summary>Whether <paramref name="other"/> lies completely inside.</summary>
    public bool Contains(StatusBarRect other) => Left <= other.Left && Top <= other.Top && Right >= other.Right && Bottom >= other.Bottom;
}

/// <summary>One observed monitor.</summary>
/// <param name="Id">
/// The display's identity: its device interface name where Windows reports one, otherwise its display device name. Not
/// guaranteed to survive another port, driver or graphics adapter. Never a monitor handle or a friendly name.
/// </param>
/// <param name="DeviceName">The display device name, such as <c>\\.\DISPLAY1</c>.</param>
/// <param name="Name">A friendly name. For display only.</param>
/// <param name="Bounds">The monitor's rectangle.</param>
/// <param name="WorkArea">The part not covered by the taskbar and other app bars.</param>
/// <param name="Dpi">The effective DPI (96 is 100%).</param>
/// <param name="IsPrimary">Whether it is the primary monitor.</param>
public sealed record StatusBarMonitor(string Id, string DeviceName, string Name, StatusBarRect Bounds, StatusBarRect WorkArea, int Dpi, bool IsPrimary);

/// <summary>A monitor that shows a bar, with the key its window is owned under.</summary>
/// <param name="Key">The monitor's identity, or identity and device name when several monitors report one identity.</param>
/// <param name="Monitor">The monitor.</param>
public sealed record StatusBarTarget(string Key, StatusBarMonitor Monitor);

/// <summary>Why a selection shows no bar, or fewer bars than selected.</summary>
public enum StatusBarSelectionProblem
{
    /// <summary>None.</summary>
    None,

    /// <summary>There is no monitor, or no primary monitor.</summary>
    NoMonitor,

    /// <summary>The selected monitor is not connected. No other monitor is used in its place.</summary>
    Unavailable,

    /// <summary>Several monitors report the selected identity. None of them is guessed.</summary>
    Ambiguous,

    /// <summary>More monitors than <see cref="StatusBarMonitorPolicy.MaxBars"/> are selected; the first ones show the bar.</summary>
    Limited,
}

/// <summary>The monitors a selection resolves to.</summary>
/// <param name="Targets">In selection order, at most <see cref="StatusBarMonitorPolicy.MaxBars"/>.</param>
/// <param name="Problem">Why there are none or fewer.</param>
/// <param name="Omitted">How many selected monitors show no bar because of the limit.</param>
public sealed record StatusBarSelectionResult(ImmutableArray<StatusBarTarget> Targets, StatusBarSelectionProblem Problem, int Omitted);

/// <summary>The observed monitors, bounded and in selection order.</summary>
public sealed class StatusBarMonitorInventory
{
    private StatusBarMonitorInventory(ImmutableArray<StatusBarMonitor> monitors, int omitted)
    {
        Monitors = monitors;
        Omitted = omitted;
    }

    /// <summary>No monitor.</summary>
    public static StatusBarMonitorInventory Empty { get; } = new([], 0);

    /// <summary>
    /// The monitors: the primary one first, then from left to right, from top to bottom, then by device name and identity.
    /// </summary>
    public ImmutableArray<StatusBarMonitor> Monitors { get; }

    /// <summary>Monitors beyond <see cref="StatusBarMonitorPolicy.MaxMonitors"/>, which are not observed.</summary>
    public int Omitted { get; }

    /// <summary>
    /// Creates an inventory. Monitors with an empty rectangle, an implausible DPI or an identity that cannot be stored are
    /// not usable and left out; duplicate reports of one device are one monitor.
    /// </summary>
    public static StatusBarMonitorInventory Create(IEnumerable<StatusBarMonitor> monitors)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        var usable = new List<StatusBarMonitor>();
        var devices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int omitted = 0;
        foreach (StatusBarMonitor monitor in monitors)
        {
            if (monitor.Bounds.IsEmpty || monitor.WorkArea.IsEmpty || monitor.Dpi is < StatusBarGeometry.MinDpi or > StatusBarGeometry.MaxDpi
                || !StatusBarMonitorSelection.IsValidMonitorId(monitor.Id) || !StatusBarMonitorSelection.IsValidMonitorId(monitor.DeviceName) || devices.Contains(monitor.DeviceName))
            {
                continue;
            }

            if (usable.Count == StatusBarMonitorPolicy.MaxMonitors)
            {
                omitted++;
                continue;
            }

            devices.Add(monitor.DeviceName);
            usable.Add(monitor);
        }

        return new StatusBarMonitorInventory(
            [.. usable.OrderByDescending(monitor => monitor.IsPrimary)
                .ThenBy(monitor => monitor.Bounds.Left)
                .ThenBy(monitor => monitor.Bounds.Top)
                .ThenBy(monitor => monitor.DeviceName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(monitor => monitor.Id, StringComparer.OrdinalIgnoreCase)],
            omitted);
    }

    /// <summary>Monitors reporting this identity.</summary>
    public int CountOf(string id) => Monitors.Count(monitor => string.Equals(monitor.Id, id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Which monitors show a bar. Pure.</summary>
public static class StatusBarMonitorPolicy
{
    /// <summary>Most bars at the same time.</summary>
    public const int MaxBars = 8;

    /// <summary>Most observed monitors.</summary>
    public const int MaxMonitors = 32;

    /// <summary>Resolves a selection. Never falls back to another monitor.</summary>
    public static StatusBarSelectionResult Select(StatusBarMonitorInventory inventory, StatusBarMonitorSelection selection)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        ArgumentNullException.ThrowIfNull(selection);
        StatusBarTarget Target(StatusBarMonitor monitor) =>
            new((inventory.CountOf(monitor.Id) > 1 ? monitor.Id + "|" + monitor.DeviceName : monitor.Id).ToUpperInvariant(), monitor);

        switch (selection.Mode)
        {
            case StatusBarMonitorMode.Primary:
                return inventory.Monitors.FirstOrDefault(monitor => monitor.IsPrimary) is { } primary
                    ? new StatusBarSelectionResult([Target(primary)], StatusBarSelectionProblem.None, 0)
                    : new StatusBarSelectionResult([], StatusBarSelectionProblem.NoMonitor, 0);
            case StatusBarMonitorMode.Selected:
                ImmutableArray<StatusBarMonitor> matches = [.. inventory.Monitors.Where(monitor => string.Equals(monitor.Id, selection.MonitorId, StringComparison.OrdinalIgnoreCase))];
                return matches.Length switch
                {
                    1 => new StatusBarSelectionResult([Target(matches[0])], StatusBarSelectionProblem.None, 0),
                    0 => new StatusBarSelectionResult([], StatusBarSelectionProblem.Unavailable, 0),
                    _ => new StatusBarSelectionResult([], StatusBarSelectionProblem.Ambiguous, 0),
                };
            default:
                int omitted = Math.Max(0, inventory.Monitors.Length - MaxBars) + inventory.Omitted;
                StatusBarSelectionProblem problem = inventory.Monitors.IsEmpty ? StatusBarSelectionProblem.NoMonitor : omitted > 0 ? StatusBarSelectionProblem.Limited : StatusBarSelectionProblem.None;
                return new StatusBarSelectionResult([.. inventory.Monitors.Take(MaxBars).Select(Target)], problem, omitted);
        }
    }
}

/// <summary>Where a floating bar is placed. Pure; the only conversion from device-independent units to pixels of a bar's frame.</summary>
public static class StatusBarGeometry
{
    /// <summary>The DPI of 100% scaling.</summary>
    public const int BaseDpi = 96;

    /// <summary>Smallest plausible DPI.</summary>
    public const int MinDpi = 48;

    /// <summary>Largest plausible DPI (1000%).</summary>
    public const int MaxDpi = 960;

    /// <summary>
    /// The smallest width and height of a bar, in device-independent units: TrayWisp's own control at its smallest
    /// (<see cref="StatusBarLayoutPolicy.MinHostSize"/>), the high-contrast border around it, and what rounding to pixels takes.
    /// </summary>
    public const int MinSize = StatusBarLayoutPolicy.MinHostSize + 4;

    /// <summary>Converts device-independent units to pixels, rounding halves away from zero.</summary>
    public static int ToPixels(int units, int dpi) => (int)Math.Round((double)units * dpi / BaseDpi, MidpointRounding.AwayFromZero);

    /// <summary>
    /// The bar's rectangle in physical pixels: inside the work area at the edge, with the margin around it, its full width.
    /// <see langword="null"/> when the work area is smaller than <see cref="MinSize"/> in either direction: a bar that cannot
    /// show its own control is not shown at all. The work area is never changed.
    /// </summary>
    public static StatusBarRect? Place(StatusBarRect workArea, int dpi, StatusBarEdge edge, int height, int margin)
    {
        if (workArea.IsEmpty || dpi is < MinDpi or > MaxDpi)
        {
            return null;
        }

        long inset = Math.Max(0, ToPixels(margin, dpi));
        long size = Math.Max(1, ToPixels(height, dpi));

        // Too small for the margin: without it. Too small for the height: as much as there is, down to the smallest bar. Rounded up,
        // so that a bar never has less than that.
        long least = (((long)MinSize * dpi) + BaseDpi - 1) / BaseDpi;
        if (workArea.Width < (2 * inset) + least || workArea.Height <= size + inset)
        {
            inset = 0;
        }

        size = Math.Min(size, workArea.Height);
        if (workArea.Width < least || size < least)
        {
            return null;
        }

        long top = edge == StatusBarEdge.Top ? workArea.Top + inset : workArea.Bottom - inset - size;
        return new StatusBarRect((int)(workArea.Left + inset), (int)top, (int)(workArea.Right - inset), (int)(top + size));
    }
}

/// <summary>What is known about the foreground window, for geometry decisions only: no title, process or content.</summary>
/// <param name="Bounds">Its rectangle in physical pixels.</param>
/// <param name="IsVisible">It is visible, not minimized and not cloaked.</param>
/// <param name="IsFramedMaximized">It is maximized and has a caption or sizing frame, so it is an ordinary maximized window.</param>
/// <param name="IsShell">It is the desktop or the taskbar.</param>
/// <param name="IsOwn">It belongs to this process.</param>
public readonly record struct StatusBarForeground(StatusBarRect Bounds, bool IsVisible, bool IsFramedMaximized, bool IsShell, bool IsOwn);

/// <summary>Whether a window is treated as fullscreen on a monitor. Conservative; see docs/status-bar.md.</summary>
public static class StatusBarFullscreenPolicy
{
    /// <summary>
    /// Whether the observation says anything: an unknown foreground window, and one of TrayWisp's own (its menus and
    /// windows), leave the previous decision unchanged.
    /// </summary>
    public static bool IsConclusive(StatusBarForeground? foreground) => foreground is { IsOwn: false };

    /// <summary>Whether the foreground window covers the whole monitor without being an ordinary maximized window or the shell.</summary>
    public static bool Covers(StatusBarForeground foreground, StatusBarRect monitor) =>
        foreground is { IsVisible: true, IsFramedMaximized: false, IsShell: false, IsOwn: false } && !monitor.IsEmpty && foreground.Bounds.Contains(monitor);
}
