using System.Collections.Immutable;

namespace TrayWisp.Core.StatusBar;

/// <summary>The measured widths a bar is laid out from. Device-independent units.</summary>
/// <param name="Width">The width inside the bar's border, padding included.</param>
/// <param name="Host">The natural width of TrayWisp's own control.</param>
/// <param name="Overflow">The width of the overflow control, used only when widgets are collapsed.</param>
/// <param name="Spacing">The space between neighbours.</param>
/// <param name="Left">The natural widths of the left group.</param>
/// <param name="Center">The natural widths of the center group.</param>
/// <param name="Right">The natural widths of the right group.</param>
public sealed record StatusBarLayoutRequest(double Width, double Host, double Overflow, double Spacing, ImmutableArray<double> Left, ImmutableArray<double> Center, ImmutableArray<double> Right)
{
    /// <summary>The space wanted at each end.</summary>
    public double Padding { get; init; }

    /// <summary>The height inside the bar's border.</summary>
    public double Height { get; init; } = double.PositiveInfinity;
}

/// <summary>The place of one control.</summary>
/// <param name="X">Its left edge.</param>
/// <param name="Width">Its width; 0 for a control that is not shown.</param>
public readonly record struct StatusBarSlot(double X, double Width)
{
    /// <summary>A control that is not shown and takes no input.</summary>
    public static StatusBarSlot Hidden => default;

    /// <summary>Whether the control is shown.</summary>
    public bool IsShown => Width > 0;

    /// <summary>The right edge.</summary>
    public double End => X + Width;
}

/// <summary>Where everything in a bar goes.</summary>
public sealed class StatusBarArrangement
{
    internal StatusBarArrangement(StatusBarSlot host, StatusBarSlot overflow, ImmutableArray<StatusBarSlot> left, ImmutableArray<StatusBarSlot> center, ImmutableArray<StatusBarSlot> right, int collapsed)
    {
        Host = host;
        Overflow = overflow;
        Left = left;
        Center = center;
        Right = right;
        Collapsed = collapsed;
    }

    /// <summary>TrayWisp's own control, always at the left end; hidden, with everything else, when there is no room for it.</summary>
    public StatusBarSlot Host { get; }

    /// <summary>The overflow control at the right end; hidden when nothing is collapsed or there is no room for it.</summary>
    public StatusBarSlot Overflow { get; }

    /// <summary>The left group; a collapsed widget is hidden.</summary>
    public ImmutableArray<StatusBarSlot> Left { get; }

    /// <summary>The center group.</summary>
    public ImmutableArray<StatusBarSlot> Center { get; }

    /// <summary>The right group.</summary>
    public ImmutableArray<StatusBarSlot> Right { get; }

    /// <summary>How many widgets are collapsed.</summary>
    public int Collapsed { get; }
}

/// <summary>
/// The deterministic three-group layout of a bar (docs/status-bar.md, "Layout and overflow"). Pure: a function of measured
/// natural widths, which do not depend on its result, so it cannot cause another layout pass.
/// </summary>
public static class StatusBarLayoutPolicy
{
    /// <summary>The most one widget gets, whatever its natural width.</summary>
    public const double MaxWidgetWidth = 360;

    /// <summary>The least one widget is trimmed to (or its natural width, if smaller); below it, widgets are collapsed.</summary>
    public const double MinWidgetWidth = 48;

    /// <summary>The least one title segment is trimmed to; below it, segments are hidden from the end.</summary>
    public const double MinSegmentWidth = 20;

    /// <summary>The least width and height at which TrayWisp's own control is usable: its whole glyph inside its outline.</summary>
    public const int MinHostSize = 16;

    private const double Tolerance = 1e-6;

    /// <summary>
    /// Lays a bar out. The left group follows TrayWisp's control, the right group ends at the right end, and the center
    /// group is centered in the bar unless a neighbour is in the way, in which case it moves just far enough. When the
    /// widgets do not fit, the widest are trimmed first, evenly; when that is not enough, widgets are collapsed into the
    /// overflow control: the center group from its end, then the left group from its end, then the right group from its start.
    /// In a bar too narrow for TrayWisp's own control, the padding is given up first, then the control shrinks to
    /// <see cref="MinHostSize"/>; below that, or in a bar that is too low, everything is hidden: nothing is ever shown without it.
    /// </summary>
    public static StatusBarArrangement Arrange(StatusBarLayoutRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        double natural = Clean(request.Host, double.MaxValue);
        double padding = Padding(request.Width, request.Padding, natural);
        double width = Clean(request.Width, double.MaxValue) - (2 * padding);
        double spacing = Clean(request.Spacing, double.MaxValue);
        double overflowWidth = Clean(request.Overflow, width);
        double host = Math.Min(natural, width);
        if (host + Tolerance < Math.Min(natural, MinHostSize) || double.IsNaN(request.Height) || request.Height + Tolerance < MinHostSize)
        {
            return Nothing(request);
        }

        ImmutableArray<double> left = [.. request.Left.Select(Widget)];
        ImmutableArray<double> center = [.. request.Center.Select(Widget)];
        ImmutableArray<double> right = [.. request.Right.Select(Widget)];
        int total = left.Length + center.Length + right.Length;

        // Kept widgets: the first of the left and center groups and the last of the right group.
        int keepLeft = left.Length;
        int keepCenter = center.Length;
        int keepRight = right.Length;
        ImmutableArray<double> widths;
        while (true)
        {
            int kept = keepLeft + keepCenter + keepRight;
            double reserved = kept < total ? spacing + overflowWidth : 0;
            double available = width - host - reserved - (kept * spacing);
            widths = Fit([.. left[..keepLeft], .. center[..keepCenter], .. right[^keepRight..]], available, MinWidgetWidth);
            if (!widths.IsDefault || kept == 0)
            {
                break;
            }

            if (keepCenter > 0)
            {
                keepCenter--;
            }
            else if (keepLeft > 0)
            {
                keepLeft--;
            }
            else
            {
                keepRight--;
            }
        }

        widths = widths.IsDefault ? [] : widths;
        int collapsed = total - widths.Length;
        StatusBarSlot overflow = collapsed > 0 && overflowWidth > 0 && host + spacing + overflowWidth <= width + Tolerance
            ? new StatusBarSlot(width - overflowWidth, overflowWidth)
            : StatusBarSlot.Hidden;
        double end = overflow.IsShown ? overflow.X - spacing : width;

        var leftSlots = ImmutableArray.CreateBuilder<StatusBarSlot>(left.Length);
        double x = host;
        for (int i = 0; i < left.Length; i++)
        {
            if (i >= keepLeft)
            {
                leftSlots.Add(StatusBarSlot.Hidden);
                continue;
            }

            x += spacing;
            leftSlots.Add(new StatusBarSlot(x, widths[i]));
            x += widths[i];
        }

        double[] rightWidths = [.. widths.Skip(keepLeft + keepCenter)];
        double rightStart = end - rightWidths.Sum() - (spacing * Math.Max(0, rightWidths.Length - 1));
        var rightSlots = ImmutableArray.CreateBuilder<StatusBarSlot>(right.Length);
        double at = rightStart;
        for (int i = 0; i < right.Length; i++)
        {
            int index = i - (right.Length - keepRight);
            if (index < 0)
            {
                rightSlots.Add(StatusBarSlot.Hidden);
                continue;
            }

            rightSlots.Add(new StatusBarSlot(at, rightWidths[index]));
            at += rightWidths[index] + spacing;
        }

        double[] centerWidths = [.. widths.Skip(keepLeft).Take(keepCenter)];
        double centerWidth = centerWidths.Sum() + (spacing * Math.Max(0, centerWidths.Length - 1));
        double lowest = x + spacing;
        double highest = (rightWidths.Length > 0 ? rightStart - spacing : end) - centerWidth;
        double start = Math.Max(lowest, Math.Min((width - centerWidth) / 2, highest));
        var centerSlots = ImmutableArray.CreateBuilder<StatusBarSlot>(center.Length);
        for (int i = 0; i < center.Length; i++)
        {
            if (i >= keepCenter)
            {
                centerSlots.Add(StatusBarSlot.Hidden);
                continue;
            }

            centerSlots.Add(new StatusBarSlot(start, centerWidths[i]));
            start += centerWidths[i] + spacing;
        }

        StatusBarSlot Shift(StatusBarSlot slot) => slot.IsShown ? slot with { X = slot.X + padding } : StatusBarSlot.Hidden;
        return new StatusBarArrangement(
            Shift(new StatusBarSlot(0, host)),
            Shift(overflow),
            [.. leftSlots.Select(Shift)],
            [.. centerSlots.Select(Shift)],
            [.. rightSlots.Select(Shift)],
            collapsed);
    }

    /// <summary>
    /// The space left at each end of a bar of this width: the wanted padding, or less where TrayWisp's own control needs it.
    /// </summary>
    public static double Padding(double width, double padding, double host) =>
        Math.Min(Clean(padding, double.MaxValue), Math.Max(0, (Clean(width, double.MaxValue) - Clean(host, double.MaxValue)) / 2));

    /// <summary>
    /// The widths of adjacent title segments within one widget: the widest are trimmed first, and segments that do not fit
    /// at <see cref="MinSegmentWidth"/> are hidden (width 0) from the end.
    /// </summary>
    public static ImmutableArray<double> Distribute(ImmutableArray<double> natural, double spacing, double available)
    {
        ImmutableArray<double> clean = [.. natural.Select(value => Clean(value, MaxWidgetWidth))];
        spacing = Clean(spacing, double.MaxValue);
        available = Clean(available, double.MaxValue);
        for (int kept = clean.Length; kept > 0; kept--)
        {
            ImmutableArray<double> widths = Fit(clean[..kept], available - ((kept - 1) * spacing), MinSegmentWidth);
            if (!widths.IsDefault)
            {
                return [.. widths, .. Enumerable.Repeat(0d, clean.Length - kept)];
            }
        }

        // Not even one segment at its minimum: the first one gets what there is.
        return clean.IsEmpty ? [] : [available, .. Enumerable.Repeat(0d, clean.Length - 1)];
    }

    private static StatusBarArrangement Nothing(StatusBarLayoutRequest request)
    {
        static ImmutableArray<StatusBarSlot> Hidden(ImmutableArray<double> widgets) => [.. widgets.Select(_ => StatusBarSlot.Hidden)];
        return new StatusBarArrangement(
            StatusBarSlot.Hidden,
            StatusBarSlot.Hidden,
            Hidden(request.Left),
            Hidden(request.Center),
            Hidden(request.Right),
            request.Left.Length + request.Center.Length + request.Right.Length);
    }

    // The natural widths, the widest of them limited to one common cap that uses up what is available; default when the widths
    // do not fit even at their minimum.
    private static ImmutableArray<double> Fit(ImmutableArray<double> natural, double available, double minimum)
    {
        if (natural.Sum() <= available + Tolerance)
        {
            return natural;
        }

        if (natural.Sum(value => Math.Min(value, minimum)) > available + Tolerance)
        {
            return default;
        }

        double remaining = available;
        double[] sorted = [.. natural.Order()];
        double cap = minimum;
        for (int i = 0; i < sorted.Length; i++)
        {
            double share = remaining / (sorted.Length - i);
            if (sorted[i] > share)
            {
                cap = Math.Max(minimum, share);
                break;
            }

            remaining -= sorted[i];
        }

        return [.. natural.Select(value => Math.Min(value, cap))];
    }

    private static double Widget(double natural) => Math.Max(1, Clean(natural, MaxWidgetWidth));

    private static double Clean(double value, double max) => double.IsNaN(value) || value < 0 ? 0 : Math.Min(value, max);
}
