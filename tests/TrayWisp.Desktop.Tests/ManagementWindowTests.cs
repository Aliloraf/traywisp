using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using TrayWisp.Desktop.Management;
using TrayWisp.Desktop.Tray;
using TrayWisp.Desktop.Ui;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// The real WPF management window on an STA thread, laid out but never shown: that its XAML loads, its bindings resolve, its
// list is virtualized, untrusted text stays text, and its colours are readable. How it looks on a desktop is not tested here.
public sealed class ManagementWindowTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task TheWindowLoadsAndShowsTheSelectedPluginsTextAsPlainText()
    {
        await using var harness = new HostHarness();
        const string Title = "A_title & <Button>x</Button>";
        harness.Ops.Add("hello_world.ps1", title: Title);
        harness.Ops.Add("clock.1m.py");
        harness.Ops.Approve("clock.1m.py");
        harness.Services.SetSource("hello_world.ps1", "Write-Output 'a_b'\n\tif ($x) { }\n");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("hello_world.ps1");
        view.ReviewCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.True(view.HasSource);

        OnSta(() =>
        {
            var window = new ManagementWindow(view);
            Layout(window, 1180, 780);
            List<string> texts = [.. Descendants<TextBlock>(window).Select(block => block.Text)];
            Assert.Contains(Title, texts);
            Assert.Contains("Plugin management", texts);

            // Never shown, so closing ends it; its handlers and data context go with it.
            int handlers = view.Handlers;
            Assert.True(handlers > 0);
            bool closed = false;
            ((IManagementWindow)window).Closed += () => closed = true;
            ((IManagementWindow)window).Close();
            Assert.True(closed);
            Assert.Null(window.DataContext);
        });
    }

    [Fact]
    public async Task EveryTabLoadsAndTheSourceIsReadOnlyWrappedAndComplete()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        string source = string.Join('\n', Enumerable.Range(0, 300).Select(i => $"Write-Output {i}"));
        harness.Services.SetSource("a.ps1", source);
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        view.ReviewCommand.Execute(null);
        view.ReadHistoryCommand.Execute(null);
        await harness.CompleteManagementAsync();

        OnSta(() =>
        {
            var window = new ManagementWindow(view);
            Layout(window, 1180, 780);
            TabControl tabs = Assert.Single(Descendants<TabControl>(window));
            Assert.Equal(5, tabs.Items.Count);
            foreach (object? item in tabs.Items)
            {
                tabs.SelectedItem = item;
                Layout(window, 1180, 780);
                if (tabs.SelectedIndex == 1)
                {
                    TextBox box = Descendants<TextBox>(window).Single(candidate => AutomationProperties.GetName(candidate).StartsWith("Complete plugin source", StringComparison.Ordinal));
                    Assert.Equal(source, box.Text);
                    Assert.True(box.IsReadOnly);
                    Assert.False(box.IsUndoEnabled);
                    Assert.Equal(TextWrapping.Wrap, box.TextWrapping);
                    Assert.Equal(FlowDirection.LeftToRight, box.FlowDirection);

                    // Consent is never preselected.
                    CheckBox acknowledge = Descendants<CheckBox>(window).First();
                    Assert.False(acknowledge.IsChecked);
                    Button approve = Descendants<Button>(window).Single(button => "Approve this exact file".Equals(button.Content));
                    Assert.False(approve.IsEnabled);
                    acknowledge.IsChecked = true;
                    Assert.True(view.ReviewAcknowledged);
                    Assert.True(approve.IsEnabled);
                    acknowledge.IsChecked = false;
                }
            }

            window.Close();
        });

        // Loading, laying out, switching tabs and acknowledging approved nothing.
        Assert.Equal(0, harness.Services.Count("Approve"));
        Assert.Empty(harness.ManagementUi.Confirmations);
    }

    [Fact]
    public async Task ALongListIsVirtualizedAndEveryControlHasAnAccessibleName()
    {
        await using var harness = new HostHarness();
        for (int i = 0; i < 400; i++)
        {
            harness.Ops.Add($"p{i:000}.ps1");
        }

        await harness.StartAsync();
        ManagementViewModel view = harness.Open("p005.ps1");
        OnSta(() =>
        {
            var window = new ManagementWindow(view);
            Layout(window, 1180, 780);
            ListBox list = Descendants<ListBox>(window).Single(box => AutomationProperties.GetName(box) == "Plugins");
            Assert.Equal(400, list.Items.Count);
            Assert.InRange(Descendants<ListBoxItem>(list).Count(), 1, 60);
            Assert.Equal(view.SelectedItem, list.SelectedItem);

            foreach (Control control in Descendants<Control>(window).Where(control => control is Button or TextBox or CheckBox or RadioButton))
            {
                string name = AutomationProperties.GetName(control);
                string content = control is ContentControl { Content: string text } ? text : control is ContentControl { Content: TextBlock block } ? block.Text : string.Empty;
                Assert.True(name.Length > 0 || content.Length > 0, $"A {control.GetType().Name} has no accessible name.");
                Assert.True(KeyboardReachable(control), $"A {control.GetType().Name} cannot be reached with the keyboard.");
            }

            window.Close();
        });
    }

    [Fact]
    public async Task TheListsSelectionAndTheFiltersOnlyChangeThePresentation()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        harness.Ops.Add("b.1m.ps1");
        harness.Ops.Approve("b.1m.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open();
        int engineCalls = harness.Ops.EngineCalls;
        int checks = harness.Ops.TrustChecks;
        OnSta(() =>
        {
            var window = new ManagementWindow(view);
            Layout(window, 1180, 780);
            ListBox list = Descendants<ListBox>(window).Single(box => AutomationProperties.GetName(box) == "Plugins");
            list.SelectedIndex = 1;
            Assert.Equal(Core.Plugins.PluginId.Create("b.1m.ps1"), view.SelectedId);
            RadioButton disabled = Descendants<RadioButton>(window).Single(button => AutomationProperties.GetName(button).StartsWith("Disabled", StringComparison.Ordinal));
            disabled.IsChecked = true;
            Assert.Equal(ManagementFilter.Disabled, view.Filter);
            Layout(window, 1180, 780);

            // The row left the list; the selection stays with its identity.
            Assert.Empty(list.Items);
            Assert.Null(list.SelectedItem);
            Assert.Equal(Core.Plugins.PluginId.Create("b.1m.ps1"), view.SelectedId);
            Descendants<RadioButton>(window).Single(button => AutomationProperties.GetName(button).StartsWith("All", StringComparison.Ordinal)).IsChecked = true;
            Layout(window, 1180, 780);
            Assert.Equal(view.SelectedItem, list.SelectedItem);
            window.Close();
        });
        Assert.Equal(engineCalls, harness.Ops.EngineCalls);
        Assert.Equal(checks, harness.Ops.TrustChecks);
        Assert.Empty(harness.Services.Calls);
    }

    [Theory]
    [InlineData(820)]
    [InlineData(1600)]
    public async Task TheWindowLaysOutAtItsSmallestAndAtALargeSizeInEveryTheme(double width)
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1", title: new string('t', 300));
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        OnSta(() =>
        {
            foreach (ThemeKind kind in Enum.GetValues<ThemeKind>())
            {
                var window = new ManagementWindow(view);
                window.ApplyTheme(kind);
                Layout(window, width, 560);
                var content = (FrameworkElement)window.Content;
                Assert.True(content.ActualWidth <= width);
                Assert.All(ManagementTheme.Keys, key => Assert.IsType<SolidColorBrush>(window.Resources[key]));
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void EveryTextColourHasAtLeastTheWcagAaContrast(string theme)
    {
        OnSta(() =>
        {
            var resources = new ResourceDictionary();
            ManagementTheme.Apply(resources, Enum.Parse<ThemeKind>(theme));
            foreach ((string text, string background) in ManagementTheme.TextPairs)
            {
                double contrast = Contrast(((SolidColorBrush)resources[text]).Color, ((SolidColorBrush)resources[background]).Color);
                Assert.True(contrast >= 4.5, $"{theme}: {text} on {background} has a contrast of {contrast:0.00}.");
            }

            // Control borders are distinguishable from what they are on.
            Assert.True(Contrast(((SolidColorBrush)resources["Tw.ControlBorder"]).Color, ((SolidColorBrush)resources["Tw.Surface"]).Color) >= 3.0);
        });
    }

    private static double Contrast(Color first, Color second)
    {
        double a = Luminance(first);
        double b = Luminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static double Luminance(Color color)
    {
        static double Channel(byte value)
        {
            double c = value / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(color.R)) + (0.7152 * Channel(color.G)) + (0.0722 * Channel(color.B));
    }

    private static bool KeyboardReachable(Control control) => control.Focusable && control.IsTabStop;

    // Lays the window's content out without creating or showing a native window.
    internal static void Layout(Window window, double width, double height)
    {
        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(width, height));
        content.Arrange(new Rect(0, 0, width, height));
        content.UpdateLayout();
    }

    internal static IEnumerable<T> Descendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        DependencyObject start = root is Window window ? (DependencyObject)window.Content : root;
        var pending = new Stack<DependencyObject>([start]);
        while (pending.TryPop(out DependencyObject? current))
        {
            if (current is T match)
            {
                yield return match;
            }

            for (int i = VisualTreeHelper.GetChildrenCount(current) - 1; i >= 0; i--)
            {
                pending.Push(VisualTreeHelper.GetChild(current, i));
            }
        }
    }

    internal static void OnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(Guard), "The STA test thread did not finish.");
        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException("Failed on the STA thread: " + failure);
        }
    }
}
