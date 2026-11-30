using System.Globalization;
using System.Text.Json;
using TrayWisp.Core.Output;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// JSON protocol output as a plugin would print it, and visuals made by parsing it: nothing else can create them.
internal static class JsonOutput
{
    public static string Document(string json) => PluginOutputProtocol.JsonVersion1Marker + "\n" + json + "\n";

    // One title per entry: its label and, optionally, the JSON of its visual and further properties (", \"action\": ...").
    public static string Titles(params (string Text, string? Visual)[] titles) =>
        Document("{\"titles\": [" + string.Join(", ", titles.Select(title => $"{{\"text\": {JsonSerializer.Serialize(title.Text)}{(title.Visual is null ? string.Empty : ", \"visual\": " + title.Visual)}}}")) + "]}");

    public static OutputVisual Visual(string json)
    {
        PluginOutputParseResult parsed = PluginOutputProtocol.Parse(Titles(("x", json)));
        Assert.True(parsed.Status == OutputParseStatus.Complete, string.Join(" | ", parsed.Diagnostics));
        return Assert.Single(parsed.Output.Titles).Visual!;
    }

    public static OutputVisual Icon(OutputIcon icon) => Visual($"{{\"icon\": \"{OutputIcons.GetName(icon)}\"}}");

    public static OutputVisual Progress(double value, OutputIcon? icon = null) => Visual($"{{\"progress\": {value.ToString(CultureInfo.InvariantCulture)}{Also(icon)}}}");

    public static OutputVisual Badge(string text, OutputIcon? icon = null) => Visual($"{{\"badge\": {JsonSerializer.Serialize(text)}{Also(icon)}}}");

    public static OutputVisual Sparkline(IEnumerable<double> samples, OutputIcon? icon = null) =>
        Visual($"{{\"sparkline\": [{string.Join(",", samples.Select(sample => sample.ToString(CultureInfo.InvariantCulture)))}]{Also(icon)}}}");

    private static string Also(OutputIcon? icon) => icon is { } known ? $", \"icon\": \"{OutputIcons.GetName(known)}\"" : string.Empty;
}
