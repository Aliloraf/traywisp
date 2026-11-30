using TrayWisp.Core.Plugins;
using TrayWisp.Runtime.Plugins;
using Xunit;

namespace TrayWisp.Runtime.Tests.Plugins;

// Keeps plugins/examples consistent with the documented format.
public sealed class ExamplePluginsTests
{
    [Fact]
    public void ExamplePluginsAreDiscoveredWithoutDiagnostics()
    {
        string? examples = FindExamplesDirectory();
        Assert.SkipWhen(examples is null, "The repository's plugins/examples directory was not found next to the test output.");

        PluginDiscoveryResult result = PluginDiscovery.Discover(examples, cancellationToken: TestContext.Current.CancellationToken);

        string[] expected = ["battery-json.5m.py", "battery.5m.py", "clock.1m.ps1", "cpu-json.1m.py", "cpu.1m.py", "day-progress.10m.py", "hello.js", "memory-json.1m.py", "memory.1m.py", "sparkline-json.10m.py", "tasks-json.30m.ps1"];
        Assert.Equal(expected, result.Plugins.Select(plugin => plugin.Id.Value));
        Assert.Empty(result.Diagnostics);
        Assert.All(result.Plugins, plugin =>
        {
            Assert.Empty(plugin.Diagnostics);
            Assert.NotNull(plugin.Metadata.Title);
            Assert.NotNull(plugin.Metadata.Description);
            Assert.Equal(PluginExecutionSupport.Supported, plugin.FileName.ExecutionSupport);
        });
        string[] titles = ["Battery (JSON)", "Battery", "Clock", "Processor (JSON)", "Processor", "Day progress", "Hello", "Memory (JSON)", "Memory", "Sparkline demonstration (JSON)", "Tasks demonstration (JSON)"];
        Assert.Equal(titles, result.Plugins.Select(plugin => plugin.DisplayTitle));
    }

    private static string? FindExamplesDirectory()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "TrayWisp.slnx")))
            {
                string examples = Path.Combine(directory.FullName, "plugins", "examples");
                return Directory.Exists(examples) ? examples : null;
            }
        }

        return null;
    }
}
