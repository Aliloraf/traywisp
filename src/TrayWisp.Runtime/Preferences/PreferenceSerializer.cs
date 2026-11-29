using System.Buffers;
using System.Globalization;
using System.Text.Json;
using System.Text.Unicode;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Trust;
using TrayWisp.Runtime.Diagnostics;

namespace TrayWisp.Runtime.Preferences;

// Strict reader and deterministic writer of the plugin preferences (docs/plugin-management.md, "Preference storage"). All or
// nothing: every byte of the file must be valid, or none of it is used. Malformed Unicode fails closed: invalid UTF-8 is
// rejected before parsing, and names or strings holding escaped unpaired surrogates (which System.Text.Json parses but
// cannot decode) are only ever decoded through TryGetName and TryGetString.
internal static class PreferenceSerializer
{
    public const int SchemaVersion = 1;
    public const int MaxDepth = 8;

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        MaxDepth = MaxDepth,
    };

    public static byte[] Serialize(IEnumerable<PluginTrustKey> disabled)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, NewLine = "\n", MaxDepth = MaxDepth }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", SchemaVersion);
            writer.WriteStartArray("disabled");
            foreach (PluginTrustKey key in disabled.Order())
            {
                writer.WriteStartObject();
                writer.WriteString("root", key.Root.Value);
                writer.WriteString("pluginId", key.Id.Value);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        buffer.Write("\n"u8);
        return buffer.WrittenSpan.ToArray();
    }

    public static StorageDiagnostic? Parse(ReadOnlySpan<byte> utf8, out HashSet<PluginTrustKey> disabled)
    {
        disabled = [];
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
            var parsed = new HashSet<PluginTrustKey>();
            StorageDiagnostic? problem = ReadRoot(document.RootElement, parsed);
            if (problem is null)
            {
                disabled = parsed;
            }

            return problem;
        }
    }

    private static StorageDiagnostic? ReadRoot(JsonElement root, HashSet<PluginTrustKey> disabled)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return Corrupt("They are not a JSON object.");
        }

        // The version first, so that preferences written by a newer TrayWisp are reported as unsupported, not as invalid.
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
                case "disabled":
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

        if (version is not { ValueKind: JsonValueKind.Number } element || !TryVersion(element, out long number))
        {
            return Corrupt("They have no 'schemaVersion' that is a positive integer.");
        }

        if (number != SchemaVersion)
        {
            return StorageFiles.Error(
                StorageDiagnosticCode.PreferencesUnsupportedVersion,
                string.Create(CultureInfo.InvariantCulture, $"The plugin preferences have schema version {number}, but this version of TrayWisp only supports version {SchemaVersion}. They were not changed."));
        }

        if (unknown || records is not { ValueKind: JsonValueKind.Array } array)
        {
            return Corrupt("Version 1 has exactly the properties 'schemaVersion' and 'disabled' (an array).");
        }

        int index = 0;
        foreach (JsonElement record in array.EnumerateArray())
        {
            index++;
            if (index > PluginPreferenceStore.MaxRecords)
            {
                return StorageFiles.Error(StorageDiagnosticCode.PreferencesTooManyRecords, $"The plugin preferences have more than {PluginPreferenceStore.MaxRecords} records. They were not changed.");
            }

            if (ReadRecord(record) is not { } key)
            {
                return Corrupt(string.Create(CultureInfo.InvariantCulture, $"Record {index} is not an object with exactly a normalized 'root' and a normalized 'pluginId'."));
            }

            if (!disabled.Add(key))
            {
                return Corrupt(string.Create(CultureInfo.InvariantCulture, $"Record {index} names the same root and plugin identity (ignoring case) as an earlier record."));
            }
        }

        return null;
    }

    private static PluginTrustKey? ReadRecord(JsonElement record)
    {
        if (record.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? root = null;
        string? pluginId = null;
        foreach (JsonProperty property in record.EnumerateObject())
        {
            if (!TryGetName(property, out string? name) || !TryGetString(property.Value, out string? value))
            {
                return null;
            }

            switch (name)
            {
                case "root" when root is null:
                    root = value;
                    break;
                case "pluginId" when pluginId is null:
                    pluginId = value;
                    break;
                default:
                    return null;
            }
        }

        return PluginRoot.TryCreate(root, out PluginRoot? pluginRoot) && string.Equals(pluginRoot.Value, root, StringComparison.Ordinal)
            && PluginId.TryCreate(pluginId, out PluginId? id) && string.Equals(id.Value, pluginId, StringComparison.Ordinal) && PluginTrustKey.IsSupportedPluginId(id)
                ? new PluginTrustKey(pluginRoot, id)
                : null;
    }

    // Only plain positive integers without sign, fraction, exponent or leading zeros.
    private static bool TryVersion(JsonElement element, out long value)
    {
        value = 0;
        string raw = element.GetRawText();
        return raw.Length is > 0 and <= 9 && raw[0] != '0' && raw.All(char.IsAsciiDigit) && element.TryGetInt64(out value);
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
        StorageFiles.Error(StorageDiagnosticCode.PreferencesCorrupt, $"The plugin preferences are not valid. {reason} They were not changed; TrayWisp never repairs or overwrites them automatically.");
}
