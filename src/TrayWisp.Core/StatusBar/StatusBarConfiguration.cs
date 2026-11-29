using System.Collections.Immutable;
using System.Globalization;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Trust;

namespace TrayWisp.Core.StatusBar;

/// <summary>The screen edge the status bar is placed at.</summary>
public enum StatusBarEdge
{
    /// <summary>The top of the monitor's work area.</summary>
    Top,

    /// <summary>The bottom of the monitor's work area (above a taskbar at the bottom).</summary>
    Bottom,
}

/// <summary>The appearance of the status bar.</summary>
public enum StatusBarTheme
{
    /// <summary>Follows the system's app mode.</summary>
    System,

    /// <summary>Light.</summary>
    Light,

    /// <summary>Dark.</summary>
    Dark,
}

/// <summary>Which monitors show the status bar.</summary>
public enum StatusBarMonitorMode
{
    /// <summary>The primary monitor, whichever that is.</summary>
    Primary,

    /// <summary>One monitor, named by its identity.</summary>
    Selected,

    /// <summary>Every monitor, up to <see cref="StatusBarMonitorPolicy.MaxBars"/>.</summary>
    All,
}

/// <summary>A group of widgets.</summary>
public enum StatusBarGroup
{
    /// <summary>Aligned left, after TrayWisp's own control.</summary>
    Left,

    /// <summary>Centered relative to the bar.</summary>
    Center,

    /// <summary>Aligned right.</summary>
    Right,
}

/// <summary>The part of a configuration a <see cref="StatusBarProblem"/> is about.</summary>
public enum StatusBarSetting
{
    /// <summary>The position.</summary>
    Position,

    /// <summary>The monitor selection.</summary>
    Monitors,

    /// <summary>The theme.</summary>
    Theme,

    /// <summary>The background and foreground colours.</summary>
    Colors,

    /// <summary>The font family.</summary>
    FontFamily,

    /// <summary>The font size.</summary>
    FontSize,

    /// <summary>The height.</summary>
    Height,

    /// <summary>The horizontal padding.</summary>
    HorizontalPadding,

    /// <summary>The spacing between widgets.</summary>
    WidgetSpacing,

    /// <summary>The corner radius.</summary>
    CornerRadius,

    /// <summary>The distance from the screen edge.</summary>
    Margin,

    /// <summary>The background opacity.</summary>
    BackgroundOpacity,

    /// <summary>The widgets.</summary>
    Layout,
}

/// <summary>Why a configuration is not acceptable. Fixed text.</summary>
/// <param name="Setting">The setting.</param>
/// <param name="Message">English text that holds no configured value.</param>
public sealed record StatusBarProblem(StatusBarSetting Setting, string Message);

/// <summary>Which monitors show the status bar.</summary>
/// <param name="Mode">The mode.</param>
/// <param name="MonitorId">The monitor's identity for <see cref="StatusBarMonitorMode.Selected"/>; otherwise <see langword="null"/>.</param>
public sealed record StatusBarMonitorSelection(StatusBarMonitorMode Mode, string? MonitorId)
{
    /// <summary>Longest monitor identity, in UTF-16 code units.</summary>
    public const int MaxMonitorIdLength = 512;

    /// <summary>The primary monitor.</summary>
    public static StatusBarMonitorSelection Primary { get; } = new(StatusBarMonitorMode.Primary, null);

    /// <summary>Every monitor.</summary>
    public static StatusBarMonitorSelection All { get; } = new(StatusBarMonitorMode.All, null);

    /// <summary>One monitor.</summary>
    public static StatusBarMonitorSelection Selected(string monitorId) => new(StatusBarMonitorMode.Selected, monitorId);

    /// <summary>Whether a monitor identity can be stored: printable ASCII, not empty, at most <see cref="MaxMonitorIdLength"/>.</summary>
    public static bool IsValidMonitorId(string? monitorId) =>
        monitorId is { Length: > 0 and <= MaxMonitorIdLength } && monitorId.All(c => c is > ' ' and <= '~');
}

/// <summary>The look of the status bar. Lengths are whole device-independent units (1/96 inch).</summary>
public sealed record StatusBarAppearance
{
    /// <summary>The default font family.</summary>
    public const string DefaultFontFamily = "Segoe UI";

    /// <summary>Longest font family name, in UTF-16 code units.</summary>
    public const int MaxFontFamilyLength = 64;

    /// <summary>Smallest <see cref="FontSize"/>.</summary>
    public const int MinFontSize = 10;

    /// <summary>Largest <see cref="FontSize"/>.</summary>
    public const int MaxFontSize = 24;

    /// <summary>Smallest <see cref="Height"/>.</summary>
    public const int MinHeight = 24;

    /// <summary>Largest <see cref="Height"/>.</summary>
    public const int MaxHeight = 80;

    /// <summary>Largest <see cref="HorizontalPadding"/>.</summary>
    public const int MaxPadding = 32;

    /// <summary>Largest <see cref="WidgetSpacing"/>.</summary>
    public const int MaxSpacing = 32;

    /// <summary>Largest <see cref="CornerRadius"/>.</summary>
    public const int MaxCornerRadius = 20;

    /// <summary>Largest <see cref="Margin"/>.</summary>
    public const int MaxMargin = 32;

    /// <summary>Smallest <see cref="BackgroundOpacityPercent"/>.</summary>
    public const int MinOpacityPercent = 50;

    /// <summary>Largest <see cref="BackgroundOpacityPercent"/>.</summary>
    public const int MaxOpacityPercent = 100;

    /// <summary>The line height a font size needs, as a multiple of it.</summary>
    public const double LineHeightFactor = 1.4;

    /// <summary>The default appearance.</summary>
    public static StatusBarAppearance Default { get; } = new();

    /// <summary>The theme.</summary>
    public StatusBarTheme Theme { get; init; }

    /// <summary>The background, or <see langword="null"/> for the theme's. Set together with <see cref="Foreground"/> or not at all.</summary>
    public OutputColor? Background { get; init; }

    /// <summary>The text colour, or <see langword="null"/> for the theme's.</summary>
    public OutputColor? Foreground { get; init; }

    /// <summary>The name of an installed font family. A name that is not installed is replaced by the default when drawing.</summary>
    public string FontFamily { get; init; } = DefaultFontFamily;

    /// <summary>The font size.</summary>
    public int FontSize { get; init; } = 13;

    /// <summary>The height of the bar.</summary>
    public int Height { get; init; } = 36;

    /// <summary>The space at the left and right end of the bar.</summary>
    public int HorizontalPadding { get; init; } = 10;

    /// <summary>The space between widgets.</summary>
    public int WidgetSpacing { get; init; } = 8;

    /// <summary>The radius of the bar's corners.</summary>
    public int CornerRadius { get; init; } = 8;

    /// <summary>The distance between the bar and the edges of the work area.</summary>
    public int Margin { get; init; } = 6;

    /// <summary>The opacity of the background only; text is always opaque.</summary>
    public int BackgroundOpacityPercent { get; init; } = 95;

    /// <summary>Whether a subtle line separates the widgets of a group.</summary>
    public bool ShowSeparators { get; init; } = true;

    /// <summary>
    /// Whether the value is a plain font family name: no path, URI, fragment, list or composite syntax, no control, format
    /// or separator characters, no surrounding spaces, well-formed, bounded.
    /// </summary>
    public static bool IsValidFontFamily(string? name)
    {
        if (name is not { Length: > 0 and <= MaxFontFamilyLength } || !Utf16Text.IsWellFormed(name) || name[0] == ' ' || name[^1] == ' ')
        {
            return false;
        }

        foreach (System.Text.Rune rune in name.EnumerateRunes())
        {
            bool accepted = System.Text.Rune.GetUnicodeCategory(rune) switch
            {
                UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse
                    or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator => false,
                UnicodeCategory.SpaceSeparator => rune.Value == ' ',
                _ => !UnicodeVisibility.IsDefaultIgnorableOrBlank(rune.Value) && !",#/\\:;<>\"%?*|{}".Contains(rune.ToString(), StringComparison.Ordinal),
            };
            if (!accepted)
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>The widgets of the status bar: plugin identities in three ordered groups.</summary>
/// <remarks>An identity in a layout approves, enables and runs nothing, and stays there while its plugin does not exist.</remarks>
public sealed class StatusBarLayout : IEquatable<StatusBarLayout>
{
    /// <summary>Most widgets, over all groups.</summary>
    public const int MaxWidgets = 64;

    /// <summary>Creates a layout. <see cref="Validate"/> says whether it is acceptable.</summary>
    public StatusBarLayout(ImmutableArray<PluginId> left, ImmutableArray<PluginId> center, ImmutableArray<PluginId> right)
    {
        Left = left.IsDefault ? [] : left;
        Center = center.IsDefault ? [] : center;
        Right = right.IsDefault ? [] : right;
    }

    /// <summary>No widgets.</summary>
    public static StatusBarLayout Empty { get; } = new([], [], []);

    /// <summary>The left group, from the left.</summary>
    public ImmutableArray<PluginId> Left { get; }

    /// <summary>The center group, from the left.</summary>
    public ImmutableArray<PluginId> Center { get; }

    /// <summary>The right group, from the left.</summary>
    public ImmutableArray<PluginId> Right { get; }

    /// <summary>The number of widgets.</summary>
    public int Count => Left.Length + Center.Length + Right.Length;

    /// <summary>Every widget: left, center, right.</summary>
    public IEnumerable<PluginId> All => Left.Concat(Center).Concat(Right);

    /// <summary>The widgets of a group.</summary>
    public ImmutableArray<PluginId> this[StatusBarGroup group] => group switch
    {
        StatusBarGroup.Left => Left,
        StatusBarGroup.Center => Center,
        _ => Right,
    };

    /// <summary>The group and position of a widget, or <see langword="null"/>.</summary>
    public (StatusBarGroup Group, int Index)? Find(PluginId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        foreach (StatusBarGroup group in new[] { StatusBarGroup.Left, StatusBarGroup.Center, StatusBarGroup.Right })
        {
            int index = this[group].IndexOf(id);
            if (index >= 0)
            {
                return (group, index);
            }
        }

        return null;
    }

    /// <summary>Adds a widget at the end of a group. Unchanged when it is already in the layout or the layout is full.</summary>
    public StatusBarLayout Add(PluginId id, StatusBarGroup group) =>
        Find(id) is not null || Count >= MaxWidgets ? this : With(group, this[group].Add(id));

    /// <summary>Removes a widget. The plugin itself is not affected.</summary>
    public StatusBarLayout Remove(PluginId id) =>
        Find(id) is { } position ? With(position.Group, this[position.Group].RemoveAt(position.Index)) : this;

    /// <summary>Moves a widget to the end of a group.</summary>
    public StatusBarLayout MoveTo(PluginId id, StatusBarGroup group) =>
        Find(id) is { } position && position.Group != group ? Remove(id).Add(this[position.Group][position.Index], group) : this;

    /// <summary>Moves a widget within its group; a position outside the group leaves it unchanged.</summary>
    public StatusBarLayout MoveBy(PluginId id, int offset)
    {
        if (Find(id) is not { } position)
        {
            return this;
        }

        ImmutableArray<PluginId> group = this[position.Group];
        long target = (long)position.Index + offset;
        return offset == 0 || target < 0 || target >= group.Length
            ? this
            : With(position.Group, group.RemoveAt(position.Index).Insert((int)target, group[position.Index]));
    }

    /// <summary>Whether the layout is acceptable: at most <see cref="MaxWidgets"/> supported identities, each once (ignoring case).</summary>
    public StatusBarProblem? Validate()
    {
        if (Count > MaxWidgets)
        {
            return new StatusBarProblem(StatusBarSetting.Layout, string.Create(CultureInfo.InvariantCulture, $"The layout has more than {MaxWidgets} widgets."));
        }

        var seen = new HashSet<PluginId>();
        foreach (PluginId id in All)
        {
            if (!PluginTrustKey.IsSupportedPluginId(id))
            {
                return new StatusBarProblem(StatusBarSetting.Layout, "The layout names an identity that no plugin can have.");
            }

            if (!seen.Add(id))
            {
                return new StatusBarProblem(StatusBarSetting.Layout, "The layout names a plugin more than once (ignoring case).");
            }
        }

        return null;
    }

    /// <inheritdoc />
    public bool Equals(StatusBarLayout? other) =>
        other is not null && Left.SequenceEqual(other.Left) && Center.SequenceEqual(other.Center) && Right.SequenceEqual(other.Right);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as StatusBarLayout);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = default(HashCode);
        hash.Add(Left.Length);
        hash.Add(Center.Length);
        foreach (PluginId id in All)
        {
            hash.Add(id);
        }

        return hash.ToHashCode();
    }

    private StatusBarLayout With(StatusBarGroup group, ImmutableArray<PluginId> ids) => group switch
    {
        StatusBarGroup.Left => new StatusBarLayout(ids, Center, Right),
        StatusBarGroup.Center => new StatusBarLayout(Left, ids, Right),
        _ => new StatusBarLayout(Left, Center, ids),
    };
}

/// <summary>
/// The status bar of one plugin root. Immutable. It decides what is shown where, and nothing else: it is never an
/// authorization, and it holds no plugin output, approvals, fingerprints or actions.
/// </summary>
/// <remarks>The bar is a floating window. Reserving screen space (an app bar) is not implemented; see docs/status-bar.md.</remarks>
public sealed record StatusBarConfiguration
{
    /// <summary>The configuration that applies when none is stored: disabled.</summary>
    public static StatusBarConfiguration Default { get; } = new();

    /// <summary>Whether the bar is shown.</summary>
    public bool IsEnabled { get; init; }

    /// <summary>The screen edge.</summary>
    public StatusBarEdge Edge { get; init; } = StatusBarEdge.Bottom;

    /// <summary>Whether the bar stays above ordinary windows (it then hides while a window is fullscreen on its monitor).</summary>
    public bool AlwaysOnTop { get; init; } = true;

    /// <summary>The monitors.</summary>
    public StatusBarMonitorSelection Monitors { get; init; } = StatusBarMonitorSelection.Primary;

    /// <summary>The look.</summary>
    public StatusBarAppearance Appearance { get; init; } = StatusBarAppearance.Default;

    /// <summary>The widgets.</summary>
    public StatusBarLayout Layout { get; init; } = StatusBarLayout.Empty;

    /// <summary>Every reason why the configuration is not acceptable; empty when it is.</summary>
    public ImmutableArray<StatusBarProblem> Validate()
    {
        var problems = ImmutableArray.CreateBuilder<StatusBarProblem>();
        void Add(StatusBarSetting setting, string message) => problems.Add(new StatusBarProblem(setting, message));
        void Range(StatusBarSetting setting, string name, int value, int min, int max)
        {
            if (value < min || value > max)
            {
                Add(setting, string.Create(CultureInfo.InvariantCulture, $"The {name} must be a whole number from {min} to {max}."));
            }
        }

        if (!Enum.IsDefined(Edge))
        {
            Add(StatusBarSetting.Position, "The position must be top or bottom.");
        }

        if (!Enum.IsDefined(Monitors.Mode) || (Monitors.Mode == StatusBarMonitorMode.Selected ? !StatusBarMonitorSelection.IsValidMonitorId(Monitors.MonitorId) : Monitors.MonitorId is not null))
        {
            Add(StatusBarSetting.Monitors, "Choose the primary monitor, one existing monitor, or all monitors.");
        }

        StatusBarAppearance look = Appearance;
        if (!Enum.IsDefined(look.Theme))
        {
            Add(StatusBarSetting.Theme, "The theme must be system, light or dark.");
        }

        if (look.Background is null != look.Foreground is null)
        {
            Add(StatusBarSetting.Colors, "Set both the background and the text colour, or neither.");
        }
        else if (look is { Background: { } background, Foreground: { } foreground } && StatusBarContrast.Ratio(background, foreground) < StatusBarContrast.MinimumRatio)
        {
            Add(StatusBarSetting.Colors, "The text colour is too close to the background to be readable (a contrast of at least 4.5:1 is needed).");
        }

        if (!StatusBarAppearance.IsValidFontFamily(look.FontFamily))
        {
            Add(StatusBarSetting.FontFamily, "The font must be the plain name of a font family.");
        }

        Range(StatusBarSetting.FontSize, "font size", look.FontSize, StatusBarAppearance.MinFontSize, StatusBarAppearance.MaxFontSize);
        Range(StatusBarSetting.Height, "height", look.Height, StatusBarAppearance.MinHeight, StatusBarAppearance.MaxHeight);
        Range(StatusBarSetting.HorizontalPadding, "horizontal padding", look.HorizontalPadding, 0, StatusBarAppearance.MaxPadding);
        Range(StatusBarSetting.WidgetSpacing, "widget spacing", look.WidgetSpacing, 0, StatusBarAppearance.MaxSpacing);
        Range(StatusBarSetting.CornerRadius, "corner radius", look.CornerRadius, 0, StatusBarAppearance.MaxCornerRadius);
        Range(StatusBarSetting.Margin, "distance from the edge", look.Margin, 0, StatusBarAppearance.MaxMargin);
        Range(StatusBarSetting.BackgroundOpacity, "background opacity (percent)", look.BackgroundOpacityPercent, StatusBarAppearance.MinOpacityPercent, StatusBarAppearance.MaxOpacityPercent);
        if (problems.Count == 0 && look.FontSize * StatusBarAppearance.LineHeightFactor > look.Height)
        {
            Add(StatusBarSetting.FontSize, "The font size does not fit the height (the height must be at least 1.4 times the font size).");
        }

        if (problems.Count == 0 && look.CornerRadius * 2 > look.Height)
        {
            Add(StatusBarSetting.CornerRadius, "The corner radius must be at most half of the height.");
        }

        if (Layout.Validate() is { } problem)
        {
            problems.Add(problem);
        }

        return problems.ToImmutable();
    }
}

/// <summary>
/// Contrast of text colours, as defined by WCAG 2: of the two nominal colours. The contrast on a screen is another one where the
/// background is transparent, hovered or pressed, and is not known.
/// </summary>
public static class StatusBarContrast
{
    /// <summary>The contrast below which a configured or hinted text colour is not used: 4.5:1, that of ordinary text.</summary>
    public const double MinimumRatio = 4.5;

    /// <summary>The contrast ratio of two colours, from 1 to 21.</summary>
    public static double Ratio(OutputColor first, OutputColor second)
    {
        double a = Luminance(first);
        double b = Luminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    /// <summary>Whether light text is readable on the colour better than dark text.</summary>
    public static bool IsDark(OutputColor background) => Ratio(background, new OutputColor(255, 255, 255)) >= Ratio(background, new OutputColor(0, 0, 0));

    /// <summary>Parses <c>#RRGGBB</c> (hexadecimal digits in either case); nothing else.</summary>
    public static bool TryParse(string? text, out OutputColor color)
    {
        color = default;
        return text is { Length: 7 } && text[0] == '#' && OutputColor.TryParse(text, out color);
    }

    private static double Luminance(OutputColor color)
    {
        static double Channel(byte value)
        {
            double c = value / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(color.Red)) + (0.7152 * Channel(color.Green)) + (0.0722 * Channel(color.Blue));
    }
}
