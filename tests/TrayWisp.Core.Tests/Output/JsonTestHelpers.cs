using System.Reflection;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using Xunit;
using static TrayWisp.Core.Tests.Output.OutputTestHelpers;

namespace TrayWisp.Core.Tests.Output;

// Shortcuts for JSON protocol output. Documents are written as ordinary C# strings with the JSON escapes doubled.
internal static class JsonTestHelpers
{
    public const string Marker = "TRAYWISP-JSON/1\n";

    public static PluginOutputParseResult Dispatch(string text, bool isTruncated = false) => PluginOutputProtocol.Parse(text, isTruncated);

    public static PluginOutputParseResult Json(string document) => Dispatch(Marker + document);

    // A document that must be accepted without any diagnostic.
    public static PluginOutput Clean(string document)
    {
        PluginOutputParseResult result = Json(document);
        Assert.True(result.Status == OutputParseStatus.Complete, string.Join(" | ", result.Diagnostics));
        Assert.Empty(result.Diagnostics);
        Assert.Equal(OutputProtocol.Json1, result.Protocol);
        return result.Output;
    }

    // A document that must be rejected: nothing is exposed, and the last diagnostic is the one reason.
    public static OutputDiagnostic Rejected(string document, OutputDiagnosticCode code)
    {
        PluginOutputParseResult result = Json(document);
        Assert.True(result.Status == OutputParseStatus.Failed, "Accepted: " + document[..Math.Min(document.Length, 200)]);
        Assert.Same(PluginOutput.Empty, result.Output);
        Assert.Equal(OutputProtocol.Json1, result.Protocol);
        OutputDiagnostic fatal = result.Diagnostics[^1];
        Assert.True(code == fatal.Code, $"{fatal} instead of {code} for {document[..Math.Min(document.Length, 200)]}");
        Assert.Equal(PluginDiagnosticSeverity.Error, fatal.Severity);
        Assert.DoesNotContain(result.Diagnostics.SkipLast(1), diagnostic => diagnostic.Severity == PluginDiagnosticSeverity.Error);
        return fatal;
    }

    // The model's constructors are internal: only the parsers create it.
    public static T Construct<T>(params object?[] arguments)
    {
        ConstructorInfo constructor = Assert.Single(typeof(T).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic));
        return (T)constructor.Invoke(BindingFlags.DoNotWrapExceptions, binder: null, arguments, culture: null);
    }

    public static string Title(string properties) => "{\"titles\":[{\"text\":\"T\"" + (properties.Length == 0 ? string.Empty : "," + properties) + "}]}";

    public static string Item(string properties) => "{\"items\":[{\"type\":\"item\",\"text\":\"I\"" + (properties.Length == 0 ? string.Empty : "," + properties) + "}]}";

    public static OutputTitle CleanTitle(string properties) => Assert.Single(Clean(Title(properties)).Titles);

    public static MenuItem CleanItem(string properties) => Assert.IsType<MenuItem>(Assert.Single(Clean(Item(properties)).Items));

    public static string Rendered(string document) => Render(Clean(document));
}
