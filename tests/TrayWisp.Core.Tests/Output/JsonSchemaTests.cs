using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using TrayWisp.Core.Output;
using Xunit;
using static TrayWisp.Core.Tests.Output.JsonTestHelpers;

namespace TrayWisp.Core.Tests.Output;

// Keeps schemas/plugin-output-v1.schema.json and the parser together: names, enumerations and bounds are compared with the
// parser's constants, and the schema is applied (by the small evaluator below, which knows exactly the keywords the schema
// uses) to the documents of these tests. This is not a proof of equivalence: the rules the schema cannot express are listed in
// docs/json-output-protocol.md, and the parser alone decides.
public sealed class JsonSchemaTests
{
    private static JsonElement Schema()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, "schemas", "plugin-output-v1.schema.json");
            if (File.Exists(path))
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
                return document.RootElement.Clone();
            }
        }

        throw new Xunit.Sdk.XunitException("The schema was not found next to the test output.");
    }

    private static JsonElement At(JsonElement element, params string[] path) => path.Aggregate(element, (current, name) => current.GetProperty(name));

    private static string[] Names(JsonElement properties) => [.. properties.EnumerateObject().Select(property => property.Name)];

    [Fact]
    public void TheSchemaHasTheParsersNamesAndBounds()
    {
        JsonElement schema = Schema();
        JsonElement defs = schema.GetProperty("$defs");
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", schema.GetProperty("$schema").GetString());
        Assert.EndsWith(":" + PluginOutputProtocol.JsonVersion1Marker[PluginOutputProtocol.MarkerPrefix.Length..], schema.GetProperty("$id").GetString(), StringComparison.Ordinal);
        Assert.Equal(PluginOutputParser.MaxTitles, At(schema, "properties", "titles", "maxItems").GetInt32());
        Assert.Equal(PluginOutputParser.MaxMenuNodes, At(schema, "properties", "items", "maxItems").GetInt32());
        Assert.Equal(PluginOutputParser.MaxMenuNodes, At(defs, "item", "properties", "children", "maxItems").GetInt32());
        Assert.Equal(PluginOutputProtocol.MaxJsonTextLength, At(defs, "label", "maxLength").GetInt32());
        JsonElement format = At(defs, "format", "properties");
        Assert.Equal(PluginOutputProtocol.MaxJsonTextLength, At(format, "tooltip", "maxLength").GetInt32());
        Assert.Equal(PluginOutputProtocol.MaxJsonFontNameLength, At(format, "font", "maxLength").GetInt32());
        Assert.Equal((PluginOutputParser.MinFontSize, PluginOutputParser.MaxFontSize), (At(format, "size", "minimum").GetInt32(), At(format, "size", "maximum").GetInt32()));
        Assert.Equal((1, PluginOutputParser.MaxDisplayLength), (At(format, "length", "minimum").GetInt32(), At(format, "length", "maximum").GetInt32()));
        JsonElement visual = At(defs, "visual", "properties");
        Assert.Equal(OutputIcons.Names, At(visual, "icon", "enum").EnumerateArray().Select(name => name.GetString()!));
        Assert.Equal((OutputVisual.MinValue, OutputVisual.MaxValue), (At(visual, "progress", "minimum").GetDouble(), At(visual, "progress", "maximum").GetDouble()));
        Assert.Equal(OutputVisual.MaxBadgeLength, At(visual, "badge", "maxLength").GetInt32());
        Assert.Equal((OutputVisual.MinSparklineSamples, OutputVisual.MaxSparklineSamples), (At(visual, "sparkline", "minItems").GetInt32(), At(visual, "sparkline", "maxItems").GetInt32()));
        Assert.Equal((OutputVisual.MinValue, OutputVisual.MaxValue), (At(visual, "sparkline", "items", "minimum").GetDouble(), At(visual, "sparkline", "items", "maximum").GetDouble()));
        JsonElement[] actions = [.. At(defs, "action", "oneOf").EnumerateArray()];
        Assert.Equal(["refresh", "url", "command"], actions.Select(action => At(action, "properties", "type", "const").GetString()));
        Assert.Equal(PluginOutputProtocol.MaxJsonActionValueLength, At(actions[1], "properties", "url", "maxLength").GetInt32());
        Assert.Equal(PluginOutputProtocol.MaxJsonActionValueLength, At(actions[2], "properties", "executable", "maxLength").GetInt32());
        Assert.Equal(PluginOutputParser.MaxCommandArguments, At(actions[2], "properties", "arguments", "maxItems").GetInt32());
        Assert.Equal(PluginOutputProtocol.MaxJsonActionValueLength, At(actions[2], "properties", "arguments", "items", "maxLength").GetInt32());
    }

    [Fact]
    public void EveryObjectOfTheSchemaIsStrict()
    {
        int objects = 0;
        void Visit(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in element.EnumerateArray())
                {
                    Visit(item);
                }
            }
            else if (element.ValueKind == JsonValueKind.Object)
            {
                if (element.TryGetProperty("type", out JsonElement type) && type.ValueKind == JsonValueKind.String && type.GetString() == "object" && element.TryGetProperty("properties", out _))
                {
                    objects++;
                    Assert.False(element.GetProperty("additionalProperties").GetBoolean());
                }

                foreach (JsonProperty property in element.EnumerateObject())
                {
                    Visit(property.Value);
                }
            }
        }

        Visit(Schema());
        Assert.Equal(10, objects);
    }

    // For every object of the schema: exactly its property names are known to the parser there, whatever their values.
    [Fact]
    public void ThePropertyNamesOfEveryObjectAreThoseOfTheParser()
    {
        JsonElement schema = Schema();
        JsonElement defs = schema.GetProperty("$defs");
        JsonElement[] actions = [.. At(defs, "action", "oneOf").EnumerateArray()];
        string[] every =
        [
            .. new[] { schema, At(defs, "title"), At(defs, "item"), At(defs, "format"), At(defs, "visual"), actions[1], actions[2] }
                .SelectMany(definition => Names(definition.GetProperty("properties")))
                .Append("light").Append("dark").Append("unknown").Distinct(),
        ];
        (string Template, string[] Known)[] places =
        [
            ("{#}", Names(schema.GetProperty("properties"))),
            ("{\"titles\":[{#}]}", Names(At(defs, "title", "properties"))),
            ("{\"items\":[{#}]}", Names(At(defs, "item", "properties"))),
            ("{\"titles\":[{\"text\":\"x\",\"format\":{#}}]}", Names(At(defs, "format", "properties"))),
            ("{\"titles\":[{\"text\":\"x\",\"format\":{\"color\":{#}}}]}", Names(At(At(defs, "format", "properties", "color", "oneOf")[1], "properties"))),
            ("{\"titles\":[{\"text\":\"x\",\"visual\":{#}}]}", Names(At(defs, "visual", "properties"))),
            ("{\"titles\":[{\"text\":\"x\",\"action\":{#}}]}", [.. actions.SelectMany(action => Names(action.GetProperty("properties"))).Distinct()]),
        ];
        foreach ((string template, string[] known) in places)
        {
            string[] accepted = [.. every.Where(name => Json(template.Replace("#", $"\"{name}\":null", StringComparison.Ordinal)).Diagnostics[^1].Code != OutputDiagnosticCode.UnknownProperty)];
            Assert.Equal(known.Order(StringComparer.Ordinal), accepted.Order(StringComparer.Ordinal));
        }
    }

    public static TheoryData<string, bool> Documents { get; } = new()
    {
        { "{}", true },
        { "{\"titles\":[],\"items\":[]}", true },
        { "[]", false },
        { "null", false },
        { "{\"title\":[]}", false },
        { "{\"titles\":null}", false },
        { Title(string.Empty), true },
        { "{\"titles\":[{}]}", false },
        { "{\"titles\":[{\"text\":\"\"}]}", false },
        { "{\"titles\":[{\"text\":1}]}", false },
        { Title("\"children\":[]"), false },
        { Title("\"type\":\"item\""), false },
        { Title("\"disabled\":true,\"checked\":true,\"showInDropdown\":false"), true },
        { Title("\"disabled\":\"true\""), false },
        { Title("\"disabled\":true,\"action\":{\"type\":\"refresh\"}"), false },
        { Title("\"disabled\":false,\"action\":{\"type\":\"refresh\"}"), true },
        { Title("\"format\":{}"), true },
        { Title("\"format\":{\"color\":\"red\",\"font\":\"Mono\",\"size\":1.5,\"length\":1024,\"trim\":false,\"tooltip\":\"\"}"), true },
        { Title("\"format\":{\"color\":\"#12\"}"), false },
        { Title("\"format\":{\"color\":{\"light\":\"#123\",\"dark\":\"#123456\"}}"), true },
        { Title("\"format\":{\"color\":{\"light\":\"#123\"}}"), false },
        { Title("\"format\":{\"size\":0.5}"), false },
        { Title("\"format\":{\"size\":257}"), false },
        { Title("\"format\":{\"length\":1.5}"), false },
        { Title("\"format\":{\"font\":\"\"}"), false },
        { Title("\"visual\":{}"), false },
        { Title("\"visual\":{\"icon\":\"cpu\"}"), true },
        { Title("\"visual\":{\"icon\":\"gpu\"}"), false },
        { Title("\"visual\":{\"icon\":\"wifi\",\"progress\":100}"), true },
        { Title("\"visual\":{\"progress\":100.5}"), false },
        { Title("\"visual\":{\"progress\":-1}"), false },
        { Title("\"visual\":{\"progress\":\"1\"}"), false },
        { Title("\"visual\":{\"badge\":\"3\"}"), true },
        { Title("\"visual\":{\"badge\":\"\"}"), false },
        { Title("\"visual\":{\"badge\":\"1234567890123456789012345\"}"), false },
        { Title("\"visual\":{\"badge\":\"3\",\"progress\":1}"), false },
        { Title("\"visual\":{\"sparkline\":[1,2]}"), true },
        { Title("\"visual\":{\"sparkline\":[1]}"), false },
        { Title("\"visual\":{\"sparkline\":[1,101]}"), false },
        { Title("\"visual\":{\"sparkline\":[1,2],\"badge\":\"x\"}"), false },
        { Title("\"visual\":{\"sparkline\":[1,2],\"progress\":1}"), false },
        { Item(string.Empty), true },
        { Item("\"visual\":{\"icon\":\"cpu\"}"), false },
        { Item("\"showInDropdown\":true"), false },
        { Item("\"children\":[{\"type\":\"separator\"},{\"type\":\"item\",\"text\":\"x\"}]"), true },
        { Item("\"children\":[],\"action\":{\"type\":\"refresh\"}"), true },
        { Item("\"children\":[{\"type\":\"separator\"}],\"action\":{\"type\":\"refresh\"}"), false },
        { "{\"items\":[{\"type\":\"separator\"}]}", true },
        { "{\"items\":[{\"type\":\"separator\",\"text\":\"x\"}]}", false },
        { "{\"items\":[{\"type\":\"separator\",\"action\":{\"type\":\"refresh\"}}]}", false },
        { "{\"items\":[{\"type\":\"other\",\"text\":\"x\"}]}", false },
        { "{\"items\":[{\"text\":\"x\"}]}", false },
        { Item("\"action\":{\"type\":\"refresh\",\"refreshAfter\":true}"), false },
        { Item("\"action\":{\"type\":\"url\",\"url\":\"https://example.com/\",\"refreshAfter\":true}"), true },
        { Item("\"action\":{\"type\":\"url\",\"url\":\"ftp://example.com/\"}"), false },
        { Item("\"action\":{\"type\":\"url\"}"), false },
        { Item("\"action\":{\"type\":\"command\",\"executable\":\"C:\\\\a.exe\",\"arguments\":[\"\",\"x\"]}"), true },
        { Item("\"action\":{\"type\":\"command\",\"executable\":\"\"}"), false },
        { Item("\"action\":{\"type\":\"command\",\"executable\":\"a\",\"arguments\":[1]}"), false },
        { Item("\"action\":{\"type\":\"command\",\"executable\":\"a\",\"url\":\"https://example.com/\"}"), false },
        { Item("\"action\":{\"type\":\"command\",\"executable\":\"a\",\"terminal\":false}"), false },
    };

    [Theory]
    [MemberData(nameof(Documents))]
    public void SchemaAndParserAgreeOnTheRulesBothHave(string document, bool valid)
    {
        JsonElement schema = Schema();
        using JsonDocument parsed = JsonDocument.Parse(document);
        Assert.Equal(valid, Json(document).Status == OutputParseStatus.Complete);
        Assert.Equal(valid, new Evaluator(schema).IsValid(parsed.RootElement, schema));
    }

    // The documents the parser alone rejects, as the documentation says. The numbers are out of range for the schema too, but not
    // for a validator that, like the one below and most others, converts them to doubles first.
    [Theory]
    [InlineData("{\"titles\":[],\"titles\":[]}")]
    [InlineData("{\"titles\":[{\"text\":\"\\u200B\"}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"format\":{\"color\":\"nosuchcolour\"}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"format\":{\"length\":1.0}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"visual\":{\"badge\":\"a\\u202E\"}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"visual\":{\"progress\":100.000000000000001}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"visual\":{\"progress\":-1e-400}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"visual\":{\"sparkline\":[1,1.00000000000000001e2]}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"format\":{\"size\":0.99999999999999999}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"format\":{\"size\":256.000000000000001}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"visual\":{\"progress\":1.0000000000000000000000000000000}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"action\":{\"type\":\"url\",\"url\":\"https://user@example.com/\"}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"action\":{\"type\":\"command\",\"executable\":\" a\"}}]}")]
    public void SomeRulesAreTheParsersAlone(string document)
    {
        JsonElement schema = Schema();
        using JsonDocument parsed = JsonDocument.Parse(document);
        Assert.True(new Evaluator(schema).IsValid(parsed.RootElement, schema));
        Assert.Equal(OutputParseStatus.Failed, Json(document).Status);
    }

    [Fact]
    public void TheFixturesMeetTheSchema()
    {
        JsonElement schema = Schema();
        string[] fixtures = [.. Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Output", "Fixtures", "examples"), "*-json.*.txt")];
        Assert.Equal(5, fixtures.Length);
        foreach (string fixture in fixtures)
        {
            string text = File.ReadAllText(fixture);
            using JsonDocument parsed = JsonDocument.Parse(text[(text.IndexOf('\n', StringComparison.Ordinal) + 1)..]);
            Assert.True(new Evaluator(schema).IsValid(parsed.RootElement, schema), fixture);
        }
    }

    private static string Document(string name)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, "docs", name);
            if (File.Exists(Path.Combine(directory.FullName, "TrayWisp.slnx")) && File.Exists(path))
            {
                return File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
            }
        }

        throw new Xunit.Sdk.XunitException($"docs/{name} was not found next to the test output.");
    }

    // Every complete JSON output in the documentation is valid, and the schema accepts its document.
    [Theory]
    [InlineData("json-output-protocol.md", 2)]
    [InlineData("plugin-compatibility.md", 3)]
    public void TheDocumentedExamplesAreValid(string name, int expected)
    {
        JsonElement schema = Schema();
        int examples = 0;
        foreach (Match block in Regex.Matches(Document(name), "```text\n(TRAYWISP-JSON/1\n\\{.*?)```", RegexOptions.Singleline))
        {
            examples++;
            string text = block.Groups[1].Value;
            PluginOutputParseResult result = Dispatch(text);
            Assert.True(result.Status == OutputParseStatus.Complete && result.Diagnostics.IsEmpty, $"{string.Join(" | ", result.Diagnostics)}\n{text}");
            using JsonDocument parsed = JsonDocument.Parse(text[Marker.Length..]);
            Assert.True(new Evaluator(schema).IsValid(parsed.RootElement, schema), text);
        }

        Assert.Equal(expected, examples);
    }

    [Fact]
    public void TheDocumentationHasEveryCodeIconAndLimit()
    {
        string document = Document("json-output-protocol.md");
        foreach (OutputDiagnosticCode code in Enum.GetValues<OutputDiagnosticCode>().Where(code => (int)code >= 450))
        {
            Assert.Contains($"| TW{(int)code} | {code} |", document, StringComparison.Ordinal);
        }

        Assert.Contains("**Icons:** " + string.Join(", ", OutputIcons.Names.Select(icon => $"`{icon}`")) + ".", document, StringComparison.Ordinal);
        Assert.Contains(string.Create(CultureInfo.InvariantCulture, $"| Nesting of objects and arrays (the top-level object is the first level) | {PluginOutputProtocol.MaxJsonDepth};"), document, StringComparison.Ordinal);
        Assert.Contains(string.Create(CultureInfo.InvariantCulture, $"| Length of a number, in characters | {PluginOutputProtocol.MaxJsonNumberLength} |"), document, StringComparison.Ordinal);
        Assert.Contains(string.Create(CultureInfo.InvariantCulture, $"| Label, tooltip | {PluginOutputProtocol.MaxJsonTextLength:N0} |"), document, StringComparison.Ordinal);
    }

    // The keywords the schema uses; any other one fails the test, so that none is silently ignored.
    private sealed class Evaluator(JsonElement root)
    {
        public bool IsValid(JsonElement value, JsonElement schema)
        {
            bool valid = true;
            foreach (JsonProperty keyword in schema.EnumerateObject())
            {
                JsonElement argument = keyword.Value;
                valid &= keyword.Name switch
                {
                    "$schema" or "$id" or "$defs" or "title" or "description" or "default" or "then" => true,
                    "$ref" => IsValid(value, Resolve(argument.GetString()!)),
                    "type" => IsType(value, argument.GetString()!),
                    "const" => JsonElement.DeepEquals(value, argument),
                    "enum" => argument.EnumerateArray().Any(item => JsonElement.DeepEquals(value, item)),
                    "required" => value.ValueKind != JsonValueKind.Object || argument.EnumerateArray().All(name => value.TryGetProperty(name.GetString()!, out _)),
                    "properties" => value.ValueKind != JsonValueKind.Object || argument.EnumerateObject().All(property => !value.TryGetProperty(property.Name, out JsonElement member) || IsValid(member, property.Value)),
                    "additionalProperties" => value.ValueKind != JsonValueKind.Object || value.EnumerateObject().All(member => schema.GetProperty("properties").TryGetProperty(member.Name, out _)),
                    "minProperties" => value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() >= argument.GetInt32(),
                    "items" => value.ValueKind != JsonValueKind.Array || value.EnumerateArray().All(item => IsValid(item, argument)),
                    "minItems" => value.ValueKind != JsonValueKind.Array || value.GetArrayLength() >= argument.GetInt32(),
                    "maxItems" => value.ValueKind != JsonValueKind.Array || value.GetArrayLength() <= argument.GetInt32(),
                    "minimum" => value.ValueKind != JsonValueKind.Number || value.GetDouble() >= argument.GetDouble(),
                    "maximum" => value.ValueKind != JsonValueKind.Number || value.GetDouble() <= argument.GetDouble(),
                    "minLength" => value.ValueKind != JsonValueKind.String || Length(value) >= argument.GetInt32(),
                    "maxLength" => value.ValueKind != JsonValueKind.String || Length(value) <= argument.GetInt32(),
                    "pattern" => value.ValueKind != JsonValueKind.String || Regex.IsMatch(value.GetString()!, argument.GetString()!, RegexOptions.ECMAScript),
                    "allOf" => argument.EnumerateArray().All(item => IsValid(value, item)),
                    "oneOf" => argument.EnumerateArray().Count(item => IsValid(value, item)) == 1,
                    "not" => !IsValid(value, argument),
                    "if" => !IsValid(value, argument) || IsValid(value, schema.GetProperty("then")),
                    _ => throw new Xunit.Sdk.XunitException($"The schema uses a keyword this test does not know: {keyword.Name}."),
                };
            }

            return valid;
        }

        private static int Length(JsonElement value) => new StringInfo(value.GetString()!).String.EnumerateRunes().Count();

        private static bool IsType(JsonElement value, string type) => type switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && double.IsInteger(value.GetDouble()),
            _ => throw new Xunit.Sdk.XunitException($"Unknown type {type}."),
        };

        private JsonElement Resolve(string reference)
        {
            Assert.StartsWith("#/$defs/", reference, StringComparison.Ordinal);
            return At(root, "$defs", reference["#/$defs/".Length..]);
        }
    }
}
