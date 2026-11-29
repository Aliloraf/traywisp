using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Unicode;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.StatusBar;
using TrayWisp.Core.Trust;
using TrayWisp.Runtime.Diagnostics;

namespace TrayWisp.Runtime.StatusBar;

// Strict reader and deterministic writer of the status bar settings (docs/status-bar.md, "Settings file"). All or nothing:
// every byte of the file must be valid, or none of it is used. Every object has exactly its documented properties, once each.
// Malformed Unicode fails closed, as in PreferenceSerializer: invalid UTF-8 is rejected before parsing, and escaped unpaired
// surrogates are only ever decoded through the guarded helpers.
internal static class StatusBarSerializer
{
    public const int SchemaVersion = 1;
    public const int MaxDepth = 8;

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        MaxDepth = MaxDepth,
    };

    public static byte[] Serialize(IReadOnlyDictionary<PluginRoot, StatusBarConfiguration> bars) =>
        Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", SchemaVersion);
            writer.WriteStartArray("bars");
            foreach ((PluginRoot root, StatusBarConfiguration bar) in bars.OrderBy(entry => entry.Key))
            {
                WriteBar(writer, root, bar);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        });

    // One plugin root's settings alone: what StatusBarRevision is computed from.
    public static byte[] Serialize(PluginRoot root, StatusBarConfiguration bar) => Write(writer => WriteBar(writer, root, bar));

    public static StorageDiagnostic? Parse(ReadOnlySpan<byte> utf8, out Dictionary<PluginRoot, StatusBarConfiguration> bars)
    {
        bars = [];
        if (!Utf8.IsValid(utf8))
        {
            return Corrupt("They are not valid UTF-8.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8.ToArray(), DocumentOptions);
        }
        catch (JsonException exception)
        {
            // The exception message can quote file content, so only the position is reported.
            string position = exception.LineNumber is long line && exception.BytePositionInLine is long column
                ? string.Create(CultureInfo.InvariantCulture, $" at line {line + 1}, byte {column + 1}")
                : string.Empty;
            return Corrupt($"They are not valid JSON{position}, or are nested more than {MaxDepth} levels deep.");
        }

        using (document)
        {
            var parsed = new Dictionary<PluginRoot, StatusBarConfiguration>();
            StorageDiagnostic? problem = ReadDocument(document.RootElement, parsed);
            if (problem is null)
            {
                bars = parsed;
            }

            return problem;
        }
    }

    private static byte[] Write(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, NewLine = "\n", MaxDepth = MaxDepth }))
        {
            write(writer);
        }

        buffer.Write("\n"u8);
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteBar(Utf8JsonWriter writer, PluginRoot root, StatusBarConfiguration bar)
    {
        writer.WriteStartObject();
        writer.WriteString("root", root.Value);
        writer.WriteBoolean("enabled", bar.IsEnabled);
        writer.WriteString("position", bar.Edge == StatusBarEdge.Top ? "top" : "bottom");
        writer.WriteString("mode", "floating");
        writer.WriteBoolean("alwaysOnTop", bar.AlwaysOnTop);
        writer.WriteStartObject("monitors");
        writer.WriteString("mode", bar.Monitors.Mode switch
        {
            StatusBarMonitorMode.Primary => "primary",
            StatusBarMonitorMode.Selected => "selected",
            _ => "all",
        });
        if (bar.Monitors.MonitorId is { } monitorId)
        {
            writer.WriteString("id", monitorId);
        }

        writer.WriteEndObject();
        StatusBarAppearance look = bar.Appearance;
        writer.WriteStartObject("appearance");
        writer.WriteString("theme", look.Theme switch
        {
            StatusBarTheme.Light => "light",
            StatusBarTheme.Dark => "dark",
            _ => "system",
        });
        WriteColor(writer, "backgroundColor", look.Background);
        WriteColor(writer, "foregroundColor", look.Foreground);
        writer.WriteString("fontFamily", look.FontFamily);
        writer.WriteNumber("fontSize", look.FontSize);
        writer.WriteNumber("height", look.Height);
        writer.WriteNumber("horizontalPadding", look.HorizontalPadding);
        writer.WriteNumber("widgetSpacing", look.WidgetSpacing);
        writer.WriteNumber("cornerRadius", look.CornerRadius);
        writer.WriteNumber("margin", look.Margin);
        writer.WriteNumber("backgroundOpacityPercent", look.BackgroundOpacityPercent);
        writer.WriteBoolean("separators", look.ShowSeparators);
        writer.WriteEndObject();
        writer.WriteStartObject("layout");
        WriteGroup(writer, "left", bar.Layout.Left);
        WriteGroup(writer, "center", bar.Layout.Center);
        WriteGroup(writer, "right", bar.Layout.Right);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteColor(Utf8JsonWriter writer, string name, OutputColor? color)
    {
        if (color is { } value)
        {
            writer.WriteString(name, value.ToString());
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private static void WriteGroup(Utf8JsonWriter writer, string name, ImmutableArray<PluginId> ids)
    {
        writer.WriteStartArray(name);
        foreach (PluginId id in ids)
        {
            writer.WriteStringValue(id.Value);
        }

        writer.WriteEndArray();
    }

    private static StorageDiagnostic? ReadDocument(JsonElement root, Dictionary<PluginRoot, StatusBarConfiguration> bars)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return Corrupt("They are not a JSON object.");
        }

        // The version first, so that settings written by a newer TrayWisp are reported as unsupported, not as invalid.
        JsonElement? version = null;
        JsonElement? records = null;
        bool unknown = false;
        bool duplicate = false;
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (!TryGetName(property, out string? name))
            {
                return Corrupt("A top-level property name is not valid Unicode.");
            }

            switch (name)
            {
                case "schemaVersion":
                    duplicate |= version is not null;
                    version = property.Value;
                    break;
                case "bars":
                    duplicate |= records is not null;
                    records = property.Value;
                    break;
                default:
                    unknown = true;
                    break;
            }
        }

        if (duplicate)
        {
            return Corrupt("A top-level property occurs more than once.");
        }

        if (version is not { } element || !TryInteger(element, out int number) || number < 1)
        {
            return Corrupt("They have no 'schemaVersion' that is a positive integer.");
        }

        if (number != SchemaVersion)
        {
            return StorageFiles.Error(
                StorageDiagnosticCode.StatusBarUnsupportedVersion,
                string.Create(CultureInfo.InvariantCulture, $"The status bar settings have schema version {number}, but this version of TrayWisp only supports version {SchemaVersion}. They were not changed."));
        }

        if (unknown || records is not { ValueKind: JsonValueKind.Array } array)
        {
            return Corrupt("Version 1 has exactly the properties 'schemaVersion' and 'bars' (an array).");
        }

        int index = 0;
        foreach (JsonElement record in array.EnumerateArray())
        {
            index++;
            if (index > StatusBarStore.MaxRoots)
            {
                return StorageFiles.Error(StorageDiagnosticCode.StatusBarTooManyRoots, $"The status bar settings name more than {StatusBarStore.MaxRoots} plugin roots. They were not changed.");
            }

            string where = string.Create(CultureInfo.InvariantCulture, $"Entry {index} of 'bars'");
            if (ReadBar(record, out PluginRoot? pluginRoot, out StatusBarConfiguration? bar) is { } problem)
            {
                return Corrupt($"{where}: {problem}");
            }

            if (!bars.TryAdd(pluginRoot!, bar!))
            {
                return Corrupt($"{where} names the same plugin root (ignoring case) as an earlier one.");
            }
        }

        return null;
    }

    // Returns what is wrong, as fixed text.
    private static string? ReadBar(JsonElement element, out PluginRoot? root, out StatusBarConfiguration? bar)
    {
        root = null;
        bar = null;
        if (!TryObject(element, ["root", "enabled", "position", "mode", "alwaysOnTop", "monitors", "appearance", "layout"], out Dictionary<string, JsonElement>? values))
        {
            return "it does not have exactly the documented properties.";
        }

        if (!TryGetString(values["root"], out string? path) || !PluginRoot.TryCreate(path, out root) || !string.Equals(root.Value, path, StringComparison.Ordinal))
        {
            return "'root' is not a normalized local path.";
        }

        if (!TryBoolean(values["enabled"], out bool enabled) || !TryBoolean(values["alwaysOnTop"], out bool alwaysOnTop))
        {
            return "'enabled' and 'alwaysOnTop' must be true or false.";
        }

        if (!TryGetString(values["position"], out string? position) || position is not ("top" or "bottom"))
        {
            return "'position' must be top or bottom.";
        }

        if (!TryGetString(values["mode"], out string? mode) || mode != "floating")
        {
            return "'mode' must be floating.";
        }

        if (!TryMonitors(values["monitors"], out StatusBarMonitorSelection? monitors))
        {
            return "'monitors' is not valid.";
        }

        if (!TryAppearance(values["appearance"], out StatusBarAppearance? appearance))
        {
            return "'appearance' is not valid.";
        }

        if (!TryLayout(values["layout"], out StatusBarLayout? layout))
        {
            return $"'layout' is not three lists of normalized plugin identities, at most {StatusBarLayout.MaxWidgets} in total.";
        }

        var configuration = new StatusBarConfiguration
        {
            IsEnabled = enabled,
            Edge = position == "top" ? StatusBarEdge.Top : StatusBarEdge.Bottom,
            AlwaysOnTop = alwaysOnTop,
            Monitors = monitors,
            Appearance = appearance,
            Layout = layout,
        };
        ImmutableArray<StatusBarProblem> problems = configuration.Validate();
        if (!problems.IsEmpty)
        {
            return problems[0].Message;
        }

        bar = configuration;
        return null;
    }

    private static bool TryMonitors(JsonElement element, [NotNullWhen(true)] out StatusBarMonitorSelection? selection)
    {
        selection = null;
        if (TryObject(element, ["mode"], out Dictionary<string, JsonElement>? values) && TryGetString(values["mode"], out string? mode))
        {
            selection = mode switch
            {
                "primary" => StatusBarMonitorSelection.Primary,
                "all" => StatusBarMonitorSelection.All,
                _ => null,
            };
        }
        else if (TryObject(element, ["mode", "id"], out values) && TryGetString(values["mode"], out mode) && mode == "selected" && TryGetString(values["id"], out string? id))
        {
            selection = StatusBarMonitorSelection.Selected(id!);
        }

        return selection is not null;
    }

    private static bool TryAppearance(JsonElement element, [NotNullWhen(true)] out StatusBarAppearance? appearance)
    {
        appearance = null;
        if (!TryObject(
                element,
                ["theme", "backgroundColor", "foregroundColor", "fontFamily", "fontSize", "height", "horizontalPadding", "widgetSpacing", "cornerRadius", "margin", "backgroundOpacityPercent", "separators"],
                out Dictionary<string, JsonElement>? values)
            || !TryGetString(values["theme"], out string? theme)
            || theme is not ("system" or "light" or "dark")
            || !TryColor(values["backgroundColor"], out OutputColor? background)
            || !TryColor(values["foregroundColor"], out OutputColor? foreground)
            || !TryGetString(values["fontFamily"], out string? fontFamily)
            || !TryInteger(values["fontSize"], out int fontSize)
            || !TryInteger(values["height"], out int height)
            || !TryInteger(values["horizontalPadding"], out int padding)
            || !TryInteger(values["widgetSpacing"], out int spacing)
            || !TryInteger(values["cornerRadius"], out int radius)
            || !TryInteger(values["margin"], out int margin)
            || !TryInteger(values["backgroundOpacityPercent"], out int opacity)
            || !TryBoolean(values["separators"], out bool separators))
        {
            return false;
        }

        appearance = new StatusBarAppearance
        {
            Theme = theme switch
            {
                "light" => StatusBarTheme.Light,
                "dark" => StatusBarTheme.Dark,
                _ => StatusBarTheme.System,
            },
            Background = background,
            Foreground = foreground,
            FontFamily = fontFamily!,
            FontSize = fontSize,
            Height = height,
            HorizontalPadding = padding,
            WidgetSpacing = spacing,
            CornerRadius = radius,
            Margin = margin,
            BackgroundOpacityPercent = opacity,
            ShowSeparators = separators,
        };
        return true;
    }

    private static bool TryLayout(JsonElement element, [NotNullWhen(true)] out StatusBarLayout? layout)
    {
        layout = null;
        if (!TryObject(element, ["left", "center", "right"], out Dictionary<string, JsonElement>? values))
        {
            return false;
        }

        // Bounded while reading, not afterwards.
        int remaining = StatusBarLayout.MaxWidgets;
        if (!TryGroup(values["left"], ref remaining, out ImmutableArray<PluginId> left)
            || !TryGroup(values["center"], ref remaining, out ImmutableArray<PluginId> center)
            || !TryGroup(values["right"], ref remaining, out ImmutableArray<PluginId> right))
        {
            return false;
        }

        layout = new StatusBarLayout(left, center, right);
        return true;
    }

    private static bool TryGroup(JsonElement element, ref int remaining, out ImmutableArray<PluginId> ids)
    {
        ids = [];
        if (element.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var builder = ImmutableArray.CreateBuilder<PluginId>();
        foreach (JsonElement item in element.EnumerateArray())
        {
            if (remaining-- == 0 || !TryGetString(item, out string? value) || !PluginId.TryCreate(value, out PluginId? id) || !string.Equals(id.Value, value, StringComparison.Ordinal))
            {
                return false;
            }

            builder.Add(id);
        }

        ids = builder.ToImmutable();
        return true;
    }

    // Exactly the named properties, each once.
    private static bool TryObject(JsonElement element, string[] names, [NotNullWhen(true)] out Dictionary<string, JsonElement>? values)
    {
        values = null;
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var found = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!TryGetName(property, out string? name) || !names.Contains(name, StringComparer.Ordinal) || !found.TryAdd(name!, property.Value))
            {
                return false;
            }
        }

        if (found.Count != names.Length)
        {
            return false;
        }

        values = found;
        return true;
    }

    // Plain non-negative integers of at most nine digits: no sign, fraction, exponent or leading zeros.
    private static bool TryInteger(JsonElement element, out int value)
    {
        value = 0;
        if (element.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        string raw = element.GetRawText();
        return raw.Length is > 0 and <= 9 && (raw.Length == 1 || raw[0] != '0') && raw.All(char.IsAsciiDigit) && element.TryGetInt32(out value);
    }

    private static bool TryBoolean(JsonElement element, out bool value)
    {
        value = element.ValueKind == JsonValueKind.True;
        return value || element.ValueKind == JsonValueKind.False;
    }

    private static bool TryColor(JsonElement element, out OutputColor? color)
    {
        color = null;
        if (element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (!TryGetString(element, out string? text) || !StatusBarContrast.TryParse(text, out OutputColor parsed))
        {
            return false;
        }

        color = parsed;
        return true;
    }

    private static bool TryGetName(JsonProperty property, out string? name)
    {
        try
        {
            name = property.Name;
            return true;
        }
        catch (InvalidOperationException)
        {
            name = null;
            return false;
        }
    }

    private static bool TryGetString(JsonElement element, out string? value)
    {
        value = null;
        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        try
        {
            value = element.GetString();
            return value is not null;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static StorageDiagnostic Corrupt(string reason) =>
        StorageFiles.Error(StorageDiagnosticCode.StatusBarCorrupt, $"The status bar settings are not valid. {reason} They were not changed; TrayWisp never repairs or overwrites them automatically.");
}
