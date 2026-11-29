using System.Reflection;
using TrayWisp.Desktop.Tray;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// The layering rule in docs/architecture.md at the compiled-assembly level: Desktop references Core and Runtime only (never
// the CLI), and neither Core nor Runtime references WPF, Windows Forms or Desktop.
public sealed class DependencyRulesTests
{
    private static readonly string[] UserInterfaceAssemblies = ["PresentationFramework", "PresentationCore", "WindowsBase", "System.Windows.Forms", "System.Drawing.Common", "TrayWisp.Desktop"];

    [Fact]
    public void TheDesktopReferencesOnlyCoreAndRuntime()
    {
        string[] references = [.. typeof(TrayHost).Assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .Where(name => name.StartsWith("TrayWisp", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)];
        Assert.Equal(["TrayWisp.Core", "TrayWisp.Runtime"], references);
    }

    [Theory]
    [InlineData("TrayWisp.Core")]
    [InlineData("TrayWisp.Runtime")]
    public void CoreAndRuntimeReferenceNoUserInterface(string assembly)
    {
        string[] references = [.. Assembly.Load(assembly).GetReferencedAssemblies().Select(reference => reference.Name ?? string.Empty)];
        Assert.Empty(references.Intersect(UserInterfaceAssemblies, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void TheDesktopExportsOnlyItsApplicationType() =>
        Assert.Equal(["TrayWisp.Desktop.App"], typeof(TrayHost).Assembly.GetExportedTypes().Select(type => type.FullName).Where(name => !name!.StartsWith("XamlGeneratedNamespace", StringComparison.Ordinal)));
}
