using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace TrayWisp.Desktop.Ui;

internal enum ThemeKind
{
    Light,
    Dark,
    HighContrast,
}

// The management window's colours: one fixed light and one fixed dark palette, chosen by the system's app mode, and the system's
// own colours in high contrast. Not a setting, and nothing plugin-controlled. Every status is also text; the contrast of every
// text pair is tested.
internal static class ManagementTheme
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    // Text colours with the backgrounds they are used on.
    internal static IReadOnlyList<(string Text, string Background)> TextPairs { get; } =
    [
        ("Tw.Text", "Tw.Window"), ("Tw.Text", "Tw.Surface"), ("Tw.Text", "Tw.SurfaceAlt"), ("Tw.Text", "Tw.Selection"),
        ("Tw.TextMuted", "Tw.Window"), ("Tw.TextMuted", "Tw.Surface"), ("Tw.TextMuted", "Tw.SurfaceAlt"), ("Tw.TextMuted", "Tw.Selection"),
        ("Tw.AccentText", "Tw.Accent"), ("Tw.Accent", "Tw.Surface"),
        ("Tw.Good", "Tw.GoodBack"), ("Tw.Active", "Tw.ActiveBack"), ("Tw.Attention", "Tw.AttentionBack"), ("Tw.Bad", "Tw.BadBack"), ("Tw.Neutral", "Tw.NeutralBack"),
        ("Tw.Bad", "Tw.Surface"), ("Tw.Attention", "Tw.Surface"),
    ];

    private static readonly (string Key, uint Light, uint Dark)[] Colors =
    [
        ("Tw.Window", 0xF4F5F9, 0x1B1D24),
        ("Tw.Surface", 0xFFFFFF, 0x242731),
        ("Tw.SurfaceAlt", 0xECEFF5, 0x2E323E),
        ("Tw.Border", 0xD5D9E2, 0x3C414F),
        ("Tw.ControlBorder", 0x7C8496, 0x868EA2),
        ("Tw.Text", 0x1B1F2A, 0xF0F2F7),
        ("Tw.TextMuted", 0x545B6B, 0xB9C0CE),
        ("Tw.Accent", 0x5B45B0, 0xB9AAF6),
        ("Tw.AccentText", 0xFFFFFF, 0x1B1430),
        ("Tw.Selection", 0xE8E3F7, 0x3A3357),
        ("Tw.Focus", 0x1B1F2A, 0xF0F2F7),
        ("Tw.Good", 0x0B6053, 0x7FDCC8),
        ("Tw.GoodBack", 0xDDF3EE, 0x16372F),
        ("Tw.Active", 0x0F559F, 0x9AC7FB),
        ("Tw.ActiveBack", 0xDFECFA, 0x18304D),
        ("Tw.Attention", 0x7D4300, 0xF5C46E),
        ("Tw.AttentionBack", 0xFCEBD3, 0x40300F),
        ("Tw.Bad", 0x9B1C1C, 0xFFA6A6),
        ("Tw.BadBack", 0xFBE1E1, 0x4A1F1F),
        ("Tw.Neutral", 0x454C5B, 0xC9CFDB),
        ("Tw.NeutralBack", 0xE6E9F0, 0x333845),
    ];

    internal static IEnumerable<string> Keys => Colors.Select(color => color.Key);

    // High contrast first; otherwise the user's app mode, light when it is not known. Reads only; never throws.
    public static ThemeKind Detect()
    {
        if (SystemParameters.HighContrast)
        {
            return ThemeKind.HighContrast;
        }

        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(PersonalizeKey, writable: false);
            return key?.GetValue("AppsUseLightTheme") is 0 ? ThemeKind.Dark : ThemeKind.Light;
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            return ThemeKind.Light;
        }
    }

    public static void Apply(ResourceDictionary resources, ThemeKind kind)
    {
        foreach ((string key, uint light, uint dark) in Colors)
        {
            resources[key] = kind switch
            {
                ThemeKind.HighContrast => SystemBrush(key),
                ThemeKind.Dark => Brush(dark),
                _ => Brush(light),
            };
        }
    }

    private static SolidColorBrush Brush(uint rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush SystemBrush(string key) => key switch
    {
        "Tw.Focus" => SystemColors.HighlightBrush,
        "Tw.Accent" or "Tw.Border" or "Tw.ControlBorder" or "Tw.Text" or "Tw.TextMuted" or "Tw.Good" or "Tw.Active" or "Tw.Attention" or "Tw.Bad" or "Tw.Neutral" => SystemColors.WindowTextBrush,
        _ => SystemColors.WindowBrush,
    };
}
