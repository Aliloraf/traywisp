using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace TrayWisp.Core.Output;

/// <summary>
/// The built-in icons a title can show. Each is drawn by TrayWisp itself; none is loaded from a file, an address or the
/// output, and none has a meaning of its own (a <see cref="Check"/> or <see cref="Warning"/> is the plugin's statement, not
/// TrayWisp's). Names in the output are the lower-case names of these members.
/// </summary>
public enum OutputIcon
{
    /// <summary><c>cpu</c>: a processor.</summary>
    Cpu,

    /// <summary><c>memory</c>: a memory module.</summary>
    Memory,

    /// <summary><c>battery</c>: a battery.</summary>
    Battery,

    /// <summary><c>charging</c>: a battery that is being charged.</summary>
    Charging,

    /// <summary><c>clock</c>: a clock face.</summary>
    Clock,

    /// <summary><c>calendar</c>: a calendar page.</summary>
    Calendar,

    /// <summary><c>network</c>: connected nodes.</summary>
    Network,

    /// <summary><c>wifi</c>: a wireless signal.</summary>
    Wifi,

    /// <summary><c>disk</c>: a drive.</summary>
    Disk,

    /// <summary><c>temperature</c>: a thermometer.</summary>
    Temperature,

    /// <summary><c>activity</c>: a pulse line.</summary>
    Activity,

    /// <summary><c>notification</c>: a bell.</summary>
    Notification,

    /// <summary><c>warning</c>: a triangle with an exclamation mark.</summary>
    Warning,

    /// <summary><c>check</c>: a check mark.</summary>
    Check,
}

/// <summary>The names of the built-in icons, as the output writes them.</summary>
public static class OutputIcons
{
    private static readonly FrozenDictionary<string, OutputIcon> ByName =
        Enum.GetValues<OutputIcon>().ToFrozenDictionary(icon => Enum.GetName(icon)!.ToLowerInvariant(), StringComparer.Ordinal);

    /// <summary>Every icon name, in the order of <see cref="OutputIcon"/>.</summary>
    public static ImmutableArray<string> Names { get; } = [.. Enum.GetValues<OutputIcon>().Select(GetName)];

    /// <summary>The name of <paramref name="icon"/>, for example <c>cpu</c>.</summary>
    public static string GetName(OutputIcon icon) => Enum.GetName(icon)!.ToLowerInvariant();

    /// <summary>Exactly one of <see cref="Names"/>, case-sensitively; nothing else.</summary>
    internal static bool TryParse(string name, out OutputIcon icon) => ByName.TryGetValue(name, out icon);
}

/// <summary>
/// What a title shows beside its label: a built-in icon, and at most one of a progress indicator, a badge and a sparkline.
/// Immutable, inert presentation data, bounded by its constructor. It never replaces the label, carries no action and is
/// only created by the JSON output protocol (docs/json-output-protocol.md); titles of the text format have none.
/// </summary>
public sealed class OutputVisual
{
    /// <summary>The longest badge, in UTF-16 code units.</summary>
    public const int MaxBadgeLength = 24;

    /// <summary>The fewest samples of a sparkline.</summary>
    public const int MinSparklineSamples = 2;

    /// <summary>The most samples of a sparkline.</summary>
    public const int MaxSparklineSamples = 64;

    /// <summary>The smallest progress and sample value.</summary>
    public const double MinValue = 0;

    /// <summary>The largest progress and sample value.</summary>
    public const double MaxValue = 100;

    internal OutputVisual(OutputIcon? icon, double? progress, string? badge, ImmutableArray<double> sparkline)
    {
        sparkline = sparkline.IsDefault ? [] : sparkline;
        int values = (progress is null ? 0 : 1) + (badge is null ? 0 : 1) + (sparkline.IsEmpty ? 0 : 1);
        if (values > 1 || (values == 0 && icon is null))
        {
            throw new ArgumentException("A visual has an icon, or one of progress, badge and sparkline, or both.", nameof(icon));
        }

        if (icon is { } known && !Enum.IsDefined(known))
        {
            throw new ArgumentOutOfRangeException(nameof(icon));
        }

        if (progress is { } percentage && !IsValidValue(percentage))
        {
            throw new ArgumentOutOfRangeException(nameof(progress));
        }

        if (badge is not null && !IsValidBadge(badge))
        {
            throw new ArgumentException("The badge is empty, too long or contains unsafe characters.", nameof(badge));
        }

        if (!sparkline.IsEmpty && (sparkline.Length is < MinSparklineSamples or > MaxSparklineSamples || !sparkline.All(IsValidValue)))
        {
            throw new ArgumentException("A sparkline has 2 to 64 values from 0 to 100.", nameof(sparkline));
        }

        Icon = icon;
        Progress = progress;
        Badge = badge;
        Sparkline = sparkline;
    }

    /// <summary>The built-in icon, or <see langword="null"/>.</summary>
    public OutputIcon? Icon { get; }

    /// <summary>A percentage from <see cref="MinValue"/> to <see cref="MaxValue"/>, or <see langword="null"/>.</summary>
    public double? Progress { get; }

    /// <summary>
    /// A short plain text, or <see langword="null"/>: visible, at most <see cref="MaxBadgeLength"/> code units, without control
    /// characters, line separators, lone surrogates and bidirectional controls.
    /// </summary>
    public string? Badge { get; }

    /// <summary>
    /// <see cref="MinSparklineSamples"/> to <see cref="MaxSparklineSamples"/> values from <see cref="MinValue"/> to
    /// <see cref="MaxValue"/>, oldest first; empty when there is no sparkline.
    /// </summary>
    public ImmutableArray<double> Sparkline { get; }

    /// <summary>
    /// The visual in words, for surfaces that cannot draw it, for example <c>icon cpu, progress 24%</c>,
    /// <c>badge "3"</c> or <c>sparkline of 8 values (0 to 100): latest 24, lowest 3, highest 61</c>. Contains the badge as
    /// written: display it like any other untrusted text.
    /// </summary>
    /// <param name="includeIcon">Whether the icon is named too.</param>
    public string ToDescription(bool includeIcon = true)
    {
        var text = new StringBuilder();
        if (includeIcon && Icon is { } icon)
        {
            text.Append("icon ").Append(OutputIcons.GetName(icon));
        }

        string value = ValueDescription();
        return value.Length == 0 ? text.ToString() : text.Append(text.Length == 0 ? string.Empty : ", ").Append(value).ToString();
    }

    /// <summary>
    /// The value alone, as short as possible, for a label's surroundings: <c>24%</c>, the badge, or the sparkline's latest
    /// value (<c>latest 24</c>). Empty when there is only an icon.
    /// </summary>
    public string ToShortText() =>
        Progress is { } progress ? Number(progress) + "%"
        : Badge ?? (Sparkline.IsEmpty ? string.Empty : "latest " + Number(Sparkline[^1]));

    /// <summary>Whether both show the same. Never an identity: the titles they belong to can differ in everything else.</summary>
    public static bool LookSame(OutputVisual? first, OutputVisual? second) =>
        ReferenceEquals(first, second)
        || (first is not null
            && second is not null
            && first.Icon == second.Icon
            && first.Progress == second.Progress
            && string.Equals(first.Badge, second.Badge, StringComparison.Ordinal)
            && first.Sparkline.SequenceEqual(second.Sparkline));

    internal static bool IsValidValue(double value) => value is >= MinValue and <= MaxValue;

    internal static bool IsValidBadge(string value) => value.Length <= MaxBadgeLength && OutputText.IsSafeValue(value) && !OutputText.IsInvisible(value);

    private static string Number(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private string ValueDescription() =>
        Progress is { } progress ? $"progress {Number(progress)}%"
        : Badge is not null ? $"badge \"{Badge}\""
        : Sparkline.IsEmpty ? string.Empty
        : string.Create(CultureInfo.InvariantCulture, $"sparkline of {Sparkline.Length} values (0 to 100): latest {Number(Sparkline[^1])}, lowest {Number(Sparkline.Min())}, highest {Number(Sparkline.Max())}");
}
