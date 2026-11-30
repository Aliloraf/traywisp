using System.Collections.Immutable;

namespace TrayWisp.Core.StatusBar;

/// <summary>Which decorations of a title segment are shown.</summary>
/// <param name="Icon">The built-in icon.</param>
/// <param name="Value">The progress indicator, badge or sparkline.</param>
public readonly record struct StatusBarDecorations(bool Icon, bool Value);

/// <summary>The natural widths of a title segment, or of a widget.</summary>
/// <param name="Label">With the labels only.</param>
/// <param name="Icon">With the labels and the icons; the same as <paramref name="Label"/> without one.</param>
/// <param name="Full">With everything.</param>
public readonly record struct StatusBarNaturalWidths(double Label, double Icon, double Full);

/// <summary>
/// How decorations share the width with the labels (docs/status-bar.md, "Visuals"). Pure. Decorations only ever get what the
/// labels leave: no label gets less than it would without any of them, and nothing is hidden or collapsed for one, so that a
/// bar without room for them is laid out as if there were none. A label that needs more than
/// <see cref="StatusBarLayoutPolicy.MaxWidgetWidth"/> is trimmed in any case; that keeps no other label's decorations away.
/// </summary>
public static class StatusBarDecorationPolicy
{
    /// <summary>Width and height of an icon, and the height decorations need.</summary>
    public const double IconSize = 14;

    /// <summary>The space between a decoration and the label.</summary>
    public const double Gap = 5;

    /// <summary>Width of a progress indicator.</summary>
    public const double ProgressWidth = 40;

    /// <summary>Height of a progress indicator.</summary>
    public const double ProgressHeight = 6;

    /// <summary>Width of a sparkline, however many samples it has.</summary>
    public const double SparklineWidth = 48;

    /// <summary>The widest badge; a longer text is trimmed.</summary>
    public const double MaxBadgeWidth = 72;

    private const double Tolerance = 0.01;

    // What rounding a width to device pixels can take of it (half of one). A natural width is measured with more room than that,
    // so a decoration may get this much less than it asks for. Nothing else does: the widths never add up to more than there is.
    private const double RoundingTolerance = 0.5;

    /// <summary>
    /// The widths neighbours are laid out with: everything, where it fits; otherwise the labels, and, as far as they leave
    /// room, first the icons and then the other decorations, each from the first neighbour on. The labels alone when not even
    /// they fit; what happens to them then is <see cref="StatusBarLayoutPolicy"/>'s decision.
    /// </summary>
    /// <param name="natural">The natural widths, in order.</param>
    /// <param name="available">The width for all of them, without the space between them.</param>
    public static ImmutableArray<double> Widths(ImmutableArray<StatusBarNaturalWidths> natural, double available)
    {
        double[] widths = [.. natural.Select(item => item.Label)];
        double room = available - widths.Sum();
        foreach (Func<StatusBarNaturalWidths, double> wanted in new Func<StatusBarNaturalWidths, double>[] { static item => item.Icon, static item => item.Full })
        {
            for (int i = 0; i < widths.Length; i++)
            {
                double more = wanted(natural[i]) - widths[i];
                if (more > 0 && room > 0 && more <= room + RoundingTolerance)
                {
                    more = Math.Min(more, room);
                    widths[i] += more;
                    room -= more;
                }
            }
        }

        return [.. widths];
    }

    /// <summary>
    /// What is shown: both decorations where they fit beside the whole label; otherwise the icon alone; otherwise none.
    /// </summary>
    /// <param name="width">The width inside the segment.</param>
    /// <param name="height">The height inside the segment.</param>
    /// <param name="label">The label's natural width.</param>
    /// <param name="icon">The icon's width with its gap; 0 without one.</param>
    /// <param name="value">The value's width with its gap; 0 without one.</param>
    public static StatusBarDecorations Fit(double width, double height, double label, double icon, double value)
    {
        if (double.IsNaN(width) || double.IsNaN(height) || height + Tolerance < IconSize)
        {
            return default;
        }

        bool Fits(double decorations) => label + decorations <= width + Tolerance;
        return Fits(icon + value) ? new StatusBarDecorations(icon > 0, value > 0)
            : Fits(icon) ? new StatusBarDecorations(icon > 0, false)
            : default;
    }
}
