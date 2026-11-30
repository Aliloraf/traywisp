using System.Collections.Immutable;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.StatusBar;
using TrayWisp.Desktop.Native;
using TrayWisp.Desktop.StatusBar;
using TrayWisp.Desktop.Tray;
using TrayWisp.Desktop.Ui;
using TrayWisp.Runtime.Scheduling;
using Xunit;
using MenuItem = System.Windows.Controls.MenuItem;

namespace TrayWisp.Desktop.Tests;

// The real WPF elements of the bar on an STA thread: laid out, or created hidden, but never shown. How they look and behave on a
// desktop (activation, menus, monitors, scaling, fullscreen) is not tested here.
public sealed class StatusBarWindowTests
{
    private static readonly OutputColor Black = new(0, 0, 0);
    private static readonly OutputColor White = new(255, 255, 255);

    internal static PluginId Id(string value) => PluginId.Create(value);

    internal static BarStyle Style(StatusBarConfiguration? configuration = null, ThemeKind kind = ThemeKind.Dark) =>
        BarStyle.Resolve(configuration ?? BarConfig.With(string.Empty), new BarTheme(kind, Black, White, new OutputColor(0, 120, 215)), _ => false);

    internal static BarSegment Segment(string text, bool enabled = true, OutputColor? color = null, double? size = null, string? font = null, OutputActionBinding? binding = null, OutputVisual? visual = null) =>
        new(text, "tip " + text, enabled, color, size, font, binding, visual, TrayPresenter.VisualText(visual));

    internal static BarWidgetView Widget(string id, params BarSegment[] segments) =>
        new(Id(id), segments.Length > 0 ? BarWidgetState.Output : BarWidgetState.Missing, [.. segments], segments.Length > 0 ? string.Empty : id + ": not found", id + " tip", "Widget of plugin " + id);

    internal static BarView View(BarWidgetView[]? left = null, BarWidgetView[]? center = null, BarWidgetView[]? right = null) => new([.. left ?? []], [.. center ?? []], [.. right ?? []], 0, 0, "TrayWisp");

    private static BarContent Content(BarView view, BarStyle? style = null, double width = 1000)
    {
        var content = new BarContent(_ => null);
        content.Apply(view, style ?? Style());
        Layout(content, width);
        return content;
    }

    internal static void Layout(BarContent content, double width, double height = 36)
    {
        content.Width = width;
        content.Measure(new Size(width, height));
        content.Arrange(new Rect(0, 0, width, height));
        content.UpdateLayout();
    }

    internal static Rect Frame(FrameworkElement element, BarContent content) =>
        new(element.TranslatePoint(new Point(0, 0), content), element.RenderSize);

    internal static void AssertNoOverlap(BarContent content)
    {
        BarPanel panel = content.Panel;
        List<FrameworkElement> shown = [.. new FrameworkElement[] { panel.Host }.Concat(panel.Widgets.Where(widget => !panel.Collapsed.Contains(widget.Id)))];
        if (panel.Overflow.IsHitTestVisible)
        {
            shown.Add(panel.Overflow);
        }

        Rect[] frames = [.. shown.Select(element => Frame(element, content)).OrderBy(frame => frame.X)];
        for (int i = 0; i < frames.Length; i++)
        {
            Assert.True(frames[i].Width > 0 && frames[i].X >= 0 && frames[i].Right <= content.Width + 1, $"{frames[i]} in {content.Width}");
            Assert.True(i == 0 || frames[i].X >= frames[i - 1].Right - 1, $"{frames[Math.Max(0, i - 1)]} overlaps {frames[i]}");
        }

        foreach (BarWidget widget in panel.Widgets.Where(widget => panel.Collapsed.Contains(widget.Id)))
        {
            Assert.False(widget.IsHitTestVisible);
            Assert.Equal(0, widget.RenderSize.Width);
        }
    }

    [Fact]
    public void GroupsAreArrangedAndTheCenterIsCentered() => ManagementWindowTests.OnSta(() =>
    {
        BarContent content = Content(View([Widget("a.ps1", Segment("Left side text"))], [Widget("b.ps1", Segment("14:05"))], [Widget("c.ps1", Segment("R1")), Widget("d.ps1", Segment("R2"))]));
        Rect host = Frame(content.Panel.Host, content);
        Assert.Equal(10, host.X, 1.0);
        Rect center = Frame(content.Panel.Find(Id("b.ps1"))!, content);
        Assert.Equal(500, center.X + (center.Width / 2), 1.5);
        Rect last = Frame(content.Panel.Find(Id("d.ps1"))!, content);
        Assert.Equal(990, last.Right, 1.5);
        AssertNoOverlap(content);
        Assert.Empty(content.Panel.Collapsed);

        // Text that has room is not trimmed.
        foreach (BarSegmentButton segment in content.Panel.Widgets.SelectMany(widget => widget.Segments))
        {
            segment.Text.Measure(new Size(double.PositiveInfinity, 36));
            Assert.True(segment.Text.DesiredSize.Width <= segment.RenderSize.Width - 8 + 0.01, segment.Text.Text);
        }
    });

    [Fact]
    public void NarrowBarsTrimThenCollapseAndKeepTheHostControl() => ManagementWindowTests.OnSta(() =>
    {
        BarWidgetView[] Many(string prefix) => [.. Enumerable.Range(0, 5).Select(i => Widget($"{prefix}{i}.ps1", Segment(new string('W', 30)), Segment("second")))];
        BarContent content = Content(View(Many("l"), Many("c"), Many("r")), width: 4000);
        Assert.Empty(content.Panel.Collapsed);
        int previous = 0;
        foreach (double width in new double[] { 2500, 1500, 1000, 700, 400, 200, 120, 60, 40, 30, 20 })
        {
            Layout(content, width);
            Assert.True(content.Panel.Collapsed.Length >= previous);
            previous = content.Panel.Collapsed.Length;
            AssertNoOverlap(content);
            Assert.True(content.Panel.Host.IsHitTestVisible);
        }

        Assert.Equal(15, previous);
        Layout(content, 700);
        Assert.Contains(Id("c4.ps1"), content.Panel.Collapsed);
        Assert.DoesNotContain(Id("r4.ps1"), content.Panel.Collapsed);
        Assert.Equal($"TrayWisp: {content.Panel.Collapsed.Length} widget(s) do not fit", ((TextBlock)((ToolTip)content.Panel.Overflow.ToolTip).Content).Text);

        // The overflow control passes exactly the collapsed identities, in layout order.
        BarInput? raised = null;
        content.Input += input => raised = input;
        Click(content.Panel.Overflow);
        Assert.Equal(content.Panel.Widgets.Select(widget => widget.Id).Where(content.Panel.Collapsed.Contains), Assert.IsType<BarOverflowInput>(raised).Collapsed);
        Layout(content, 4000);
        Assert.Empty(content.Panel.Collapsed);
        Assert.False(content.Panel.Overflow.IsHitTestVisible);
    });

    public static TheoryData<double, int, bool> Narrow { get; } = NarrowCases();

    private static TheoryData<double, int, bool> NarrowCases()
    {
        var cases = new TheoryData<double, int, bool>();
        foreach (double width in new double[] { 1, 10, 20, 30, 40, 60, 800, 1920 })
        {
            foreach (int padding in new[] { 0, 10, StatusBarAppearance.MaxPadding })
            {
                cases.Add(width, padding, false);
                cases.Add(width, padding, true);
            }
        }

        return cases;
    }

    // Everything that takes the mouse, found by asking WPF in a grid: the host control and each widget in one place of its
    // own, inside the bar.
    [Theory]
    [MemberData(nameof(Narrow))]
    public void NothingLeavesItsPlaceAtAnyWidthAndHeight(double width, int padding, bool highContrast) =>
        ManagementWindowTests.OnSta(() => AssertEverythingInItsPlace(width, padding, highContrast, decorate: static (segment, _) => segment));

    internal static void AssertEverythingInItsPlace(double width, int padding, bool highContrast, Func<BarSegment, int, BarSegment> decorate)
    {
        int decorated = 0;
        BarSegment Segment(string text, double? size = null) => decorate(StatusBarWindowTests.Segment(text, size: size), decorated++);
        StatusBarConfiguration configuration = BarConfig.With(string.Empty) with { Appearance = new StatusBarAppearance { HorizontalPadding = padding, WidgetSpacing = 4 } };
        BarStyle style = Style(configuration, highContrast ? ThemeKind.HighContrast : ThemeKind.Dark);
        string longest = new('W', BarPresenter.MaxLabelLength);
        BarView view = View(
            [Widget("a.ps1", Segment("x")), Widget("b.ps1", Segment(longest), Segment("second"), Segment(longest))],
            [Widget("c.ps1", Segment("14:05", size: 24))],
            [Widget("d.ps1"), Widget("e.ps1", [.. Enumerable.Range(0, BarPresenter.MaxTitlesPerWidget).Select(i => Segment("title " + i))])]);
        var content = new BarContent(_ => null);
        content.Apply(view, style);
        BarPanel panel = content.Panel;
        int hiddenTitles = 0;
        foreach (double height in new double[] { 36, 1, 10, 15, 16, 18, 20, 24, 80 })
        {
            Layout(content, width, height);
            var found = new Dictionary<DependencyObject, (double Min, double Max, double Top, double Bottom)>();
            double step = width > 100 ? 4 : 1;
            for (double x = -3.5; x < width + 32; x += step)
            {
                for (double y = -3.5; y < height + 8; y += step)
                {
                    if (Hit(content, new Point(x, y)) is not { } hit)
                    {
                        continue;
                    }

                    Assert.True(x >= 0 && x <= width && y >= 0 && y <= height, $"({x}, {y}) in {width} x {height}");
                    if (Owner(hit) is not { } owner)
                    {
                        continue;
                    }

                    (double min, double max, double top, double bottom) = found.GetValueOrDefault(owner, (x, x, y, y));
                    found[owner] = (Math.Min(min, x), Math.Max(max, x), Math.Min(top, y), Math.Max(bottom, y));
                }
            }

            // The host control whenever it has 16 units in both directions inside the border; otherwise nothing at all.
            double border = highContrast ? 2 : 0;
            bool usable = width - border >= StatusBarLayoutPolicy.MinHostSize && height - border >= StatusBarLayoutPolicy.MinHostSize;
            Assert.Equal(usable, found.ContainsKey(panel.Host));
            Assert.Equal(usable, panel.Host.IsHitTestVisible);
            if (!usable)
            {
                Assert.Empty(found);
                Assert.Equal(["a.ps1", "b.ps1", "c.ps1", "d.ps1", "e.ps1"], panel.Collapsed.Select(id => id.Value));
            }
            else
            {
                // Its whole glyph is visible, and it is as large as it can be.
                (double min, double max, double top, double bottom) = found[panel.Host];
                Assert.True(max - min >= 11.9 && bottom - top >= 11.9, $"{max - min} x {bottom - top} in {width} x {height}");
                var glyph = (FrameworkElement)panel.Host.Content;
                Rect frame = glyph.TransformToAncestor(content).TransformBounds(new Rect(glyph.RenderSize));
                Assert.True(frame.Left >= 0 && frame.Top >= 0 && frame.Right <= width && frame.Bottom <= height, $"{frame} in {width} x {height}");
                Assert.True(frame.Width >= 11.5 && frame.Height >= 11.5);
                Assert.Null(LayoutInformation.GetLayoutClip(glyph));
            }

            // Each in its own slot, with nothing of another one in between.
            (double Min, double Max, double Top, double Bottom)[] regions = [.. found.Values.OrderBy(region => region.Min)];
            for (int i = 1; i < regions.Length; i++)
            {
                Assert.True(regions[i].Min > regions[i - 1].Max, $"{regions[i - 1]} overlaps {regions[i]} in {width} x {height}");
            }

            // What is collapsed, and every title that is not shown, has no place and does nothing, whoever asks.
            foreach (BarWidget widget in panel.Widgets)
            {
                bool collapsed = panel.Collapsed.Contains(widget.Id);
                Assert.Equal(collapsed, !widget.IsHitTestVisible);
                Assert.Equal(collapsed, !found.ContainsKey(widget));
                foreach (BarSegmentButton segment in widget.Segments.Where(segment => collapsed || LayoutInformation.GetLayoutSlot(segment).Width == 0))
                {
                    hiddenTitles += collapsed ? 0 : 1;
                    Assert.False(segment.IsHitTestVisible);
                    AssertInert(content, () =>
                    {
                        segment.Invoke();
                        segment.Press();
                        segment.Invoke();
                        ((IInvokeProvider)new ButtonAutomationPeer(segment).GetPattern(PatternInterface.Invoke)).Invoke();
                        if (segment == widget.Segments[^1])
                        {
                            Pump();
                        }
                    });
                }

                if (collapsed)
                {
                    AssertInert(content, () => RightClick(widget));
                }
            }

            foreach (Button control in new[] { panel.Host, panel.Overflow }.Where(control => !control.IsHitTestVisible))
            {
                AssertInert(content, () =>
                {
                    Click(control);
                    RightClick(control);
                });
            }

            Assert.Equal(panel.Widgets.Select(widget => widget.Id).Where(panel.Collapsed.Contains), panel.Collapsed);
            Assert.True(panel.IsMeasureValid && panel.IsArrangeValid && content.IsMeasureValid && content.IsArrangeValid);
        }

        // Titles without a place in a widget that has one occurred.
        Assert.True(width != 800 || hiddenTitles > 0);
    }

    internal static void AssertInert(BarContent content, Action action)
    {
        int inputs = 0;
        void Count(BarInput input) => inputs++;
        content.Input += Count;
        action();
        content.Input -= Count;
        Assert.Equal(0, inputs);
    }

    private static void RightClick(UIElement element) =>
        element.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Right) { RoutedEvent = System.Windows.Input.Mouse.MouseUpEvent });

    // What the mouse would hit: the topmost visual, clipped, outside of everything that takes no input. (InputHitTest also asks
    // whether an element is visible, which needs a window.)
    private static DependencyObject? Hit(BarContent content, Point point)
    {
        DependencyObject? hit = null;
        VisualTreeHelper.HitTest(
            content,
            target => target is UIElement { IsHitTestVisible: false } ? HitTestFilterBehavior.ContinueSkipSelfAndChildren : HitTestFilterBehavior.Continue,
            result =>
            {
                hit = result.VisualHit;
                return HitTestResultBehavior.Stop;
            },
            new PointHitTestParameters(point));
        return hit;
    }

    // The host control, the overflow control or the widget that a hit belongs to.
    private static DependencyObject? Owner(DependencyObject? hit)
    {
        while (hit is not null and not BarWidget and not BarContent && !(hit is Button and not BarSegmentButton))
        {
            hit = VisualTreeHelper.GetParent(hit);
        }

        return hit is BarContent ? null : hit;
    }

    // Larger and smaller again: the same elements, the same layout, and nothing that makes it run again.
    [Fact]
    public void ABarThatBecomesLargerRestoresEverythingAndSettles() => ManagementWindowTests.OnSta(() =>
    {
        BarContent content = Content(View([Widget("a.ps1", Segment("one"), Segment("two"))], right: [Widget("b.ps1", Segment("three"))]), width: 400);
        BarPanel panel = content.Panel;
        BarWidget widget = panel.Find(Id("a.ps1"))!;
        int created = content.Created;
        Rect host = Frame(panel.Host, content);
        Rect frame = Frame(widget, content);
        foreach ((double width, double height) in new (double, double)[] { (1, 36), (10, 10), (20, 20), (400, 5), (30, 36) })
        {
            Layout(content, width, height);
            Assert.True(panel.Collapsed.Length > 0);
            Layout(content, 400);
            Assert.Empty(panel.Collapsed);
            Assert.Equal(host, Frame(panel.Host, content));
            Assert.Equal(frame, Frame(widget, content));
            Assert.Same(widget, panel.Find(Id("a.ps1")));
            Assert.True(panel.Host.IsHitTestVisible && widget.IsHitTestVisible && widget.Segments.All(segment => segment.IsHitTestVisible));
            StatusBarArrangement? arrangement = panel.Arrangement;
            content.UpdateLayout();
            Pump();
            Assert.Same(arrangement, panel.Arrangement);
        }

        Assert.Equal(created, content.Created);
        BarInput? raised = null;
        content.Input += input => raised = input;
        widget.Segments[1].Invoke();
        Assert.Equal("two", Assert.IsType<BarWidgetInput>(raised).Segment!.Text);
    });

    // At an ordinary size, TrayWisp's control looks as it always did: 28 units wide, with 3 units above and below.
    [Fact]
    public void TheHostControlHasItsOrdinarySizeWhereThereIsRoom() => ManagementWindowTests.OnSta(() =>
    {
        BarContent content = Content(View([Widget("a.ps1", Segment("x"))]));
        Rect host = Frame(content.Panel.Host, content);
        Assert.Equal(28, host.Width, 1.0);
        Assert.Equal(30, host.Height, 1.0);
        Assert.Equal(3, host.Y, 1.0);
        Layout(content, 20, 20);
        host = Frame(content.Panel.Host, content);
        Assert.Equal((0, 20), (host.X, host.Width));
        Assert.Equal(16, host.Height, 1.0);
    });

    [Fact]
    public void LayoutSettlesInOnePassAndFollowsTextChanges() => ManagementWindowTests.OnSta(() =>
    {
        BarContent content = Content(View([Widget("a.ps1", Segment("short"))], right: [Widget("b.ps1", Segment(new string('W', 80)))]), width: 300);
        BarPanel panel = content.Panel;
        double natural = panel.Find(Id("a.ps1"))!.NaturalWidth;
        for (int i = 0; i < 5; i++)
        {
            panel.InvalidateMeasure();
            content.UpdateLayout();
            Assert.True(panel.IsMeasureValid && panel.IsArrangeValid);
            Assert.Equal(natural, panel.Find(Id("a.ps1"))!.NaturalWidth);
        }

        content.Apply(View([Widget("a.ps1", Segment("a considerably longer text"))], right: [Widget("b.ps1", Segment("x"))]), Style());
        content.UpdateLayout();
        Assert.True(panel.Find(Id("a.ps1"))!.NaturalWidth > natural + 50);
        Assert.True(panel.Find(Id("b.ps1"))!.RenderSize.Width < 30);
        content.Apply(View([Widget("a.ps1", Segment("short"))], right: [Widget("b.ps1", Segment("x"))]), Style());
        content.UpdateLayout();
        Assert.Equal(natural, panel.Find(Id("a.ps1"))!.NaturalWidth);
        Assert.True(panel.IsMeasureValid && panel.IsArrangeValid);
    });

    [Fact]
    public void UpdatesKeepTheElementsAndReplaceTheBindings() => ManagementWindowTests.OnSta(() =>
    {
        BarWidgetView first = Widget("a.ps1", Segment("same"), Segment("other"));
        BarContent content = Content(View([first, Widget("b.ps1", Segment("b"))]));
        BarWidget widget = content.Panel.Find(Id("a.ps1"))!;
        BarSegmentButton button = widget.Segments[0];
        int created = content.Created;
        for (int i = 0; i < 50; i++)
        {
            BarWidgetView next = Widget("a.ps1", Segment("same"), Segment("other"));
            content.Apply(View([next, Widget("b.ps1", Segment("b" + i))]), Style());
            Assert.Same(next.Segments[0], button.Segment);
        }

        Assert.Equal(created, content.Created);
        Assert.Same(widget, content.Panel.Find(Id("a.ps1")));

        // Withdrawn: a placeholder without a segment, and no element of the old titles.
        content.Apply(View([Widget("a.ps1")]), Style());
        Assert.Null(Assert.Single(widget.Segments).Segment);
        Assert.Equal("a.ps1: not found", widget.Segments[0].Text.Text);
        Assert.Null(content.Panel.Find(Id("b.ps1")));

        // Moved to another group: the same element.
        content.Apply(View(right: [Widget("a.ps1", Segment("x"))]), Style());
        content.UpdateLayout();
        Assert.Same(widget, content.Panel.Find(Id("a.ps1")));
        Assert.True(Frame(widget, content).X > 900);
    });

    [Fact]
    public void TheNumberOfElementsIsBounded() => ManagementWindowTests.OnSta(() =>
    {
        BarWidgetView[] widgets = [.. Enumerable.Range(0, 64).Select(i => Widget($"p{i}.ps1", Segment("a"), Segment("b")))];
        BarContent content = Content(View(widgets));
        Assert.Equal(64 + 128, content.Created);
        content.Apply(View(), Style());
        Assert.Equal(2, VisualTreeHelper.GetChildrenCount(content.Panel));
    });

    [Fact]
    public void AClickCarriesTheSegmentThatWasPressed() => ManagementWindowTests.OnSta(() =>
    {
        BarWidgetView old = Widget("a.ps1", Segment("Run"));
        BarContent content = Content(View([old]));
        var inputs = new List<BarInput>();
        content.Input += inputs.Add;
        BarSegmentButton button = content.Panel.Find(Id("a.ps1"))!.Segments[0];
        button.Press();
        BarWidgetView replaced = Widget("a.ps1", Segment("Run"));
        content.Apply(View([replaced]), Style());
        button.Invoke();
        Assert.Same(old.Segments[0], Assert.IsType<BarWidgetInput>(inputs[^1]).Segment);

        // The next one carries the newer one; assistive technology invokes what is shown.
        button.Press();
        button.Invoke();
        Assert.Same(replaced.Segments[0], Assert.IsType<BarWidgetInput>(inputs[^1]).Segment);
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
        Pump();
        Assert.Equal(3, inputs.Count);
        Assert.Same(replaced.Segments[0], Assert.IsType<BarWidgetInput>(inputs[^1]).Segment);

        // Pressed while output was shown, released after it was withdrawn: the old segment, whose binding is stale by then.
        button.Press();
        content.Apply(View([Widget("a.ps1")]), Style());
        button.Invoke();
        Assert.Same(replaced.Segments[0], Assert.IsType<BarWidgetInput>(inputs[^1]).Segment);

        // Pressed, then removed: nothing.
        button.Press();
        content.Apply(View(), Style());
        button.Invoke();
        Assert.Equal(4, inputs.Count);
    });

    [Fact]
    public void RightClicksAskForTheMenuOfExactlyThatWidget() => ManagementWindowTests.OnSta(() =>
    {
        BarContent content = Content(View([Widget("a.ps1", Segment("x"))], right: [Widget("b.ps1")]));
        BarInput? raised = null;
        content.Input += input => raised = input;
        foreach ((string id, UIElement source) in new[] { ("a.ps1", (UIElement)content.Panel.Find(Id("a.ps1"))!.Segments[0]), ("b.ps1", content.Panel.Find(Id("b.ps1"))!) })
        {
            source.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Right) { RoutedEvent = System.Windows.Input.Mouse.MouseUpEvent });
            Assert.Equal(new BarWidgetInput(Id(id), null, WantsMenu: true), raised);
        }

        content.Panel.Host.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Right) { RoutedEvent = System.Windows.Input.Mouse.MouseUpEvent });
        Assert.IsType<BarHostInput>(raised);
    });

    [Fact]
    public void UntrustedTextStaysTextAndNothingLooksLikeTheHostControl() => ManagementWindowTests.OnSta(() =>
    {
        const string Evil = "_A & <Button/> {Binding X}";
        BarContent content = Content(View([new BarWidgetView(Id("a.ps1"), BarWidgetState.Output, [Segment(Evil)], string.Empty, Evil, "Widget of plugin a.ps1")]));
        BarSegmentButton button = content.Panel.Find(Id("a.ps1"))!.Segments[0];
        Assert.Equal(Evil, button.Text.Text);
        Assert.Equal("tip " + Evil, ((TextBlock)((ToolTip)button.ToolTip).Content).Text);
        Assert.Empty(ManagementWindowTests.Descendants<AccessText>(content));
        Assert.Single(ManagementWindowTests.Descendants<System.Windows.Shapes.Path>(content));
        Assert.NotSame(content.Panel.Host.Style, button.Style);
        Assert.Equal("TrayWisp menu", AutomationProperties.GetName(content.Panel.Host));
        Assert.Contains("Widget of plugin a.ps1", AutomationProperties.GetName(button), StringComparison.Ordinal);
        Assert.Same(content.Panel.Host, content.Anchor(BarAnchor.Host));
        Assert.Same(content.Panel.Find(Id("A.PS1")), content.Anchor(BarAnchor.Widget(Id("a.ps1"))));
        Assert.Null(content.Anchor(BarAnchor.Widget(Id("gone.ps1"))));
    });

    [Fact]
    public void FormattingIsAppliedAndOnlyTheBackgroundIsTransparent() => ManagementWindowTests.OnSta(() =>
    {
        StatusBarConfiguration configuration = BarConfig.With(string.Empty) with { Appearance = new StatusBarAppearance { BackgroundOpacityPercent = 50, CornerRadius = 12, HorizontalPadding = 20 } };
        BarContent content = Content(View([Widget("a.ps1", Segment("c", color: new OutputColor(1, 200, 3), size: 20), Segment("d", enabled: false), Segment("p"))]), Style(configuration));
        Assert.Equal(128, ((SolidColorBrush)content.Background).Color.A);
        Assert.Equal(1, content.Opacity);
        Assert.Equal(new CornerRadius(12), content.CornerRadius);
        Assert.Equal(20, content.Padding.Left);
        IReadOnlyList<BarSegmentButton> segments = content.Panel.Find(Id("a.ps1"))!.Segments;
        Assert.Equal(Color.FromRgb(1, 200, 3), ((SolidColorBrush)segments[0].Text.Foreground).Color);
        Assert.Equal(20, segments[0].Text.FontSize);
        Assert.Equal(((SolidColorBrush)content.Resources["Bar.Muted"]).Color, ((SolidColorBrush)segments[1].Text.Foreground).Color);
        Assert.Equal(13, segments[2].Text.FontSize);
        Assert.All(segments, segment => Assert.Equal(1, segment.Text.Opacity));

        // The colour goes when the hint goes, and everything follows a new look.
        content.Apply(View([Widget("a.ps1", Segment("c"))]), Style(kind: ThemeKind.HighContrast));
        Assert.Equal(Colors.White, ((SolidColorBrush)segments[0].Text.Foreground).Color);
        Assert.Equal(Colors.Black, ((SolidColorBrush)content.Background).Color);
        Assert.Equal(1, content.BorderThickness.Left);
    });

    [Fact]
    public void FontsComeFromTheInstalledOnesOnly() => ManagementWindowTests.OnSta(() =>
    {
        var fonts = new InstalledFonts();
        Assert.Contains("Segoe UI", fonts.Names);
        Assert.Null(fonts.Find("file:///C:/x.ttf#Evil"));
        Assert.Null(fonts.Find("Segoe UI, Arial"));
        Assert.NotNull(fonts.Find("segoe ui"));
        var asked = new List<string>();
        var content = new BarContent(name =>
        {
            asked.Add(name);
            return fonts.Find(name);
        });
        content.Apply(View([Widget("a.ps1", Segment("x", font: "./#Evil"), Segment("y", font: "Consolas"))]), Style());
        IReadOnlyList<BarSegmentButton> segments = content.Panel.Find(Id("a.ps1"))!.Segments;
        Assert.Equal("Segoe UI", segments[0].Text.FontFamily.Source);
        Assert.Contains("./#Evil", asked);
        if (fonts.Find("Consolas") is { } consolas)
        {
            Assert.Same(consolas, segments[1].Text.FontFamily);
        }
    });

    // Menus -----------------------------------------------------------------------------------------------------------------

    private static MenuModel Model() => new(
    [
        MenuEntry.Host("Plugin: a_b&c.ps1", enabled: false, emphasized: true),
        MenuEntry.Separator(MenuOrigin.Host),
        MenuEntry.Item("_Under & score", MenuOrigin.Plugin, new HostMenuCommand(HostCommandKind.Exit), toolTip: "_tip & more"),
        MenuEntry.Item("Checked", MenuOrigin.Plugin, isChecked: true),
        MenuEntry.Item("Off", MenuOrigin.Plugin, enabled: false),
        MenuEntry.Item("Sub", MenuOrigin.Plugin, children: [MenuEntry.Item("Nested", MenuOrigin.Plugin, new HostMenuCommand(HostCommandKind.Reconcile)), MenuEntry.Separator(MenuOrigin.Plugin)]),
    ]);

    [Fact]
    public void MenusAreBuiltLazilyLiterallyAndWithDistinctHostEntries() => ManagementWindowTests.OnSta(() =>
    {
        var menu = new BarMenu(Model(), _ => { }, () => { }, () => true);
        Assert.Equal(7, menu.LiveItems);
        MenuItem[] items = [.. menu.Menu.Items.OfType<MenuItem>()];
        Assert.Single(menu.Menu.Items.OfType<Separator>());
        Assert.Equal(["Plugin: a_b&c.ps1", "_Under & score", "Checked", "Off", "Sub"], items.Select(item => Assert.IsType<TextBlock>(item.Header).Text));
        Assert.Equal("_Under & score", AutomationProperties.GetName(items[1]));
        Assert.Equal("_tip & more", ((TextBlock)((ToolTip)items[1].ToolTip).Content).Text);
        Assert.NotNull(items[0].Icon);
        Assert.Equal(FontWeights.Bold, ((TextBlock)items[0].Header).FontWeight);
        Assert.All(items[1..], item => Assert.Null(item.Icon));
        Assert.All(items[1..], item => Assert.Equal(FontWeights.Normal, ((TextBlock)item.Header).FontWeight));
        Assert.True(items[2].IsChecked);
        Assert.False(items[3].IsEnabled);
        Assert.False(items[0].IsEnabled);
        menu.OpenSubmenu(items[4]);
        Assert.Equal(2, items[4].Items.Count);
        Assert.Equal("Nested", ((TextBlock)((MenuItem)items[4].Items[0]!).Header).Text);
        Assert.Equal(8, menu.LiveItems);
        menu.OpenSubmenu(items[4]);
        Assert.Equal(8, menu.LiveItems);
    });

    [Fact]
    public void AMenuClickIsDeliveredLaterOnceAndOnlyWhileActive() => ManagementWindowTests.OnSta(() =>
    {
        var commands = new List<MenuCommand>();
        bool active = true;
        int closed = 0;
        var menu = new BarMenu(Model(), commands.Add, () => closed++, () => active);
        MenuItem[] items = [.. menu.Menu.Items.OfType<MenuItem>()];
        menu.OpenSubmenu(items[4]);
        var nested = (MenuItem)items[4].Items[0]!;
        nested.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, nested));
        Assert.Empty(commands);

        // The menu ends first, by the user: the click, which is under way, is still delivered, once.
        menu.Menu.RaiseEvent(new RoutedEventArgs(ContextMenu.ClosedEvent, menu.Menu));
        Assert.Equal(1, closed);
        Pump();
        Assert.Equal(HostCommandKind.Reconcile, Assert.IsType<HostMenuCommand>(Assert.Single(commands)).Kind);
        Assert.Equal(0, menu.LiveItems);
        Assert.Empty(menu.Menu.Items);
        menu.Close();
        Assert.Equal(1, closed);

        // The click can also follow: the items are still there then, and released later.
        var third = new BarMenu(Model(), commands.Add, () => closed++, () => active);
        MenuItem exit = third.Menu.Items.OfType<MenuItem>().ElementAt(1);
        third.Menu.RaiseEvent(new RoutedEventArgs(ContextMenu.ClosedEvent, third.Menu));
        Assert.Equal(2, closed);
        exit.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, exit));
        Pump();
        Assert.Equal(HostCommandKind.Exit, Assert.IsType<HostMenuCommand>(commands[^1]).Kind);
        Pump();
        Assert.Equal(0, third.LiveItems);
        Assert.Equal(2, closed);
        commands.RemoveAt(1);

        // Released items do nothing, and neither does a click delivered after the window became inert.
        nested.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, nested));
        Pump();
        Assert.Single(commands);
        var second = new BarMenu(Model(), commands.Add, () => { }, () => active);
        second.Click(second.Menu.Items.OfType<MenuItem>().ElementAt(1));
        active = false;
        Pump();
        Assert.Single(commands);
        Assert.False(second.Menu.IsOpen);
    });

    // A menu without a popup: opening and closing are recorded, and can fail, also after part of the work.
    private sealed class OffscreenMenu(MenuModel model, Action<MenuCommand> command, Action closed, Func<bool> active) : BarMenu(model, command, closed, active)
    {
        public bool IsLive { get; private set; }

        public bool FailOpen { get; set; }

        public bool FailClose { get; set; }

        public int Closings { get; private set; }

        public MenuItem Item(int index) => Menu.Items.OfType<MenuItem>().ElementAt(index);

        public void RaiseClick(int index)
        {
            MenuItem item = Item(index);
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
        }

        public void RaiseClosed()
        {
            IsLive = false;
            Menu.RaiseEvent(new RoutedEventArgs(ContextMenu.ClosedEvent, Menu));
        }

        protected override void OpenNative()
        {
            IsLive = true;
            if (FailOpen)
            {
                throw new InvalidOperationException("open");
            }
        }

        protected override void CloseNative()
        {
            Closings++;
            if (FailClose)
            {
                throw new InvalidOperationException("close");
            }

            IsLive = false;
        }
    }

    // WPF's real order (Click at render priority, Closed at input priority or later), and the reverse one.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AClickCountsBeforeAndAfterTheMenuHasClosed(bool clickFirst) => ManagementWindowTests.OnSta(() =>
    {
        var order = new List<string>();
        var menu = new OffscreenMenu(Model(), _ => order.Add("command"), () => order.Add("closed"), () => true);
        menu.Open(new Border(), StatusBarEdge.Bottom);
        Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        dispatcher.BeginInvoke(clickFirst ? DispatcherPriority.Render : DispatcherPriority.Input, () => menu.RaiseClick(1));
        dispatcher.BeginInvoke(clickFirst ? DispatcherPriority.Input : DispatcherPriority.Render, menu.RaiseClosed);
        Pump();
        Assert.Equal(clickFirst ? ["command", "closed"] : ["closed", "command"], order);
        Pump();
        Assert.Equal(0, menu.LiveItems);
        Assert.Equal(0, menu.Closings);
    });

    // Closed by TrayWisp, whether that works or not: nothing is delivered, not even a click that was queued before.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMenuClosedByTrayWispDropsAQueuedClickEvenWhenItCannotBeClosed(bool cannotClose) => ManagementWindowTests.OnSta(() =>
    {
        int commands = 0;
        int closed = 0;
        var menu = new OffscreenMenu(Model(), _ => commands++, () => closed++, () => true) { FailClose = cannotClose };
        menu.Open(new Border(), StatusBarEdge.Bottom);
        menu.RaiseClick(1);
        if (cannotClose)
        {
            Assert.Throws<InvalidOperationException>(menu.Close);
        }
        else
        {
            menu.Close();
            Assert.Equal(0, menu.LiveItems);
        }

        Pump();
        Assert.Equal(0, commands);
        Assert.Equal(cannotClose ? 0 : 1, closed);
        if (cannotClose)
        {
            // Still there, but inert: neither clicks nor submenus.
            Assert.True(menu.IsLive);
            menu.RaiseClick(1);
            int items = menu.LiveItems;
            menu.Item(4).RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent, menu.Item(4)));
            Assert.Equal(items, menu.LiveItems);
            Pump();
            Assert.Equal(0, commands);
            menu.FailClose = false;
            menu.Close();
            Assert.Equal(1, closed);
            Assert.Equal(0, menu.LiveItems);
        }

        // The menu's own event, late: told once only.
        menu.RaiseClosed();
        menu.Close();
        Pump();
        Assert.Equal(1, closed);
    });

    // A menu that was never opened has no native window, and is closed without creating one.
    [Fact]
    public void ClosingAMenuThatHasNoPopupConfirmsItsEnd() => ManagementWindowTests.OnSta(() =>
    {
        int closed = 0;
        var menu = new BarMenu(Model(), _ => { }, () => closed++, () => true);
        menu.Close();
        Assert.Equal(1, closed);
        Assert.Null(PresentationSource.FromVisual(menu.Menu));
        Assert.False(menu.Menu.IsOpen);
    });

    [Fact]
    public void AWindowOwnsItsMenuUntilItHasEnded() => ManagementWindowTests.OnSta(() =>
    {
        var window = new BarWindow(_ => null);
        IBarWindow bar = window;
        var menus = new List<OffscreenMenu>();
        bool failOpen = false;
        window.CreateMenu = (model, command, closed, active) =>
        {
            var menu = new OffscreenMenu(model, command, closed, active) { FailOpen = failOpen };
            menus.Add(menu);
            return menu;
        };
        bar.Apply(View([Widget("a.ps1", Segment("x"))]), Style(), alwaysOnTop: true);
        int commands = 0;
        int closed = 0;
        void Open() => bar.OpenMenu(BarAnchor.Host, Model(), _ => commands++, () => closed++);

        // Closing fails: no second menu, also not by opening one.
        Open();
        menus[0].FailClose = true;
        menus[0].RaiseClick(1);
        Assert.Throws<InvalidOperationException>(Open);
        Assert.Throws<InvalidOperationException>(bar.CloseMenu);
        Pump();
        Assert.Single(menus);
        Assert.Equal((0, 0), (commands, closed));
        menus[0].FailClose = false;
        bar.CloseMenu();
        Assert.Equal(1, closed);
        bar.CloseMenu();
        Assert.Equal(1, closed);

        // Opening fails after part of it exists: inert, owned, and closed by CloseMenu.
        failOpen = true;
        Assert.Throws<InvalidOperationException>(Open);
        failOpen = false;
        Assert.True(menus[1].IsLive);
        menus[1].RaiseClick(1);
        Pump();
        Assert.Equal(0, commands);
        menus[1].FailClose = true;
        Assert.Throws<InvalidOperationException>(bar.CloseMenu);
        menus[1].FailClose = false;
        bar.CloseMenu();
        Assert.False(menus[1].IsLive);
        Assert.Equal(2, closed);

        // A replaced menu: its queued click and its late end do not touch the newer one, whose click counts.
        Open();
        menus[2].RaiseClick(1);
        Open();
        menus[2].RaiseClosed();
        Pump();
        Assert.Equal(0, commands);
        Assert.Equal(3, closed);
        menus[3].RaiseClick(1);
        menus[3].RaiseClosed();
        Pump();
        Assert.Equal((1, 4), (commands, closed));

        // Closed by the user, the click queued; then the window's menu is closed by TrayWisp, or the window becomes inert.
        Open();
        menus[4].RaiseClick(1);
        menus[4].RaiseClosed();
        bar.CloseMenu();
        Pump();
        Assert.Equal((1, 5), (commands, closed));
        Open();
        menus[5].RaiseClick(1);
        menus[5].FailClose = true;
        bar.Deactivate();
        Assert.True(menus[5].IsLive);
        Pump();
        Assert.Equal(1, commands);
        Assert.Empty(window.Bar.Panel.Widgets);

        // The window ends although its menu does not: told, and the menu stays owned.
        int ended = 0;
        bar.Closed += () => ended++;
        bar.Close();
        Assert.Equal(1, ended);
        Assert.True(menus[5].IsLive);
        Assert.Throws<InvalidOperationException>(bar.CloseMenu);
        menus[5].FailClose = false;
        bar.CloseMenu();
        Assert.False(menus[5].IsLive);
        Assert.Equal((1, 6), (commands, closed));
        Assert.Equal(6, menus.Count);
    });

    // Windows ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void TheWindowIsCreatedHiddenPlacedInPixelsAndNeverActivated() => ManagementWindowTests.OnSta(() =>
    {
        var window = new BarWindow(_ => null);
        IBarWindow bar = window;
        Assert.Null(bar.Bounds);
        Assert.False(window.ShowActivated);
        Assert.False(window.ShowInTaskbar);
        Assert.Equal(WindowStyle.None, window.WindowStyle);
        Assert.True(window.AllowsTransparency);
        Assert.Equal(1, window.Opacity);
        int geometry = 0;
        bar.GeometryChanged += () => geometry++;
        foreach (StatusBarRect frame in new[] { new StatusBarRect(40, 60, 1040, 96), new StatusBarRect(-900, -300, -100, -264), new StatusBarRect(10, 10, 30, 30), new StatusBarRect(10, 10, 110, 34) })
        {
            bar.Place(frame);
            Assert.Equal(frame, bar.Bounds);
        }

        Assert.False(window.IsVisible);
        long style = NativeMethods.GetWindowLongPtr(window.Handle, NativeMethods.GwlExStyle);
        Assert.Equal(NativeMethods.WsExNoActivate | NativeMethods.WsExToolWindow, style & (NativeMethods.WsExNoActivate | NativeMethods.WsExToolWindow));
        Assert.Equal(0, style & 0x00000020);

        bar.Apply(View([Widget("a.ps1", Segment("x"))]), Style(), alwaysOnTop: false);
        Assert.False(window.Topmost);
        bar.Apply(View([Widget("a.ps1", Segment("x"))]), Style(), alwaysOnTop: true);
        Assert.True(window.Topmost);
        Assert.NotNull(window.Bar.Panel.Find(Id("a.ps1")));

        int closed = 0;
        bar.Closed += () => closed++;
        bar.Close();
        Assert.Equal(1, closed);
        Assert.Null(bar.Bounds);
    });

    // Moved or resized by something else (here, the test): told, so that it is put back or hidden. Its own placements, and changes
    // that move nothing, are not.
    [Fact]
    public void AWindowTellsWhenSomethingElseMovesOrResizesIt() => ManagementWindowTests.OnSta(() =>
    {
        var window = new BarWindow(_ => null);
        IBarWindow bar = window;
        var frame = new StatusBarRect(40, 60, 1040, 96);
        bar.Place(frame);
        int geometry = 0;
        bar.GeometryChanged += () => geometry++;
        bar.Place(frame);
        bar.Place(frame);
        bar.Apply(View(), Style(), alwaysOnTop: false);
        bar.Apply(View(), Style(), alwaysOnTop: true);
        Assert.Equal(0, geometry);
        const uint Quiet = NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate | NativeMethods.SwpNoOwnerZOrder;
        Assert.True(NativeMethods.SetWindowPos(window.Handle, 0, 41, 60, 1000, 36, Quiet));
        Assert.Equal(1, geometry);
        Assert.Equal(new StatusBarRect(41, 60, 1041, 96), bar.Bounds);
        Assert.True(NativeMethods.SetWindowPos(window.Handle, 0, 41, 60, 1000, 50, Quiet));
        Assert.Equal(2, geometry);
        bar.Place(frame);
        Assert.Equal(frame, bar.Bounds);
        Assert.Equal(2, geometry);
        Assert.False(window.IsVisible);
        bar.Close();
        Assert.Equal(2, geometry);
    });

    [Fact]
    public void AnInertWindowShowsNothingAndAcceptsNothing() => ManagementWindowTests.OnSta(() =>
    {
        var window = new BarWindow(_ => null);
        IBarWindow bar = window;
        bar.Apply(View([Widget("a.ps1", Segment("secret"))]), Style(), alwaysOnTop: true);
        var inputs = new List<BarInput>();
        bar.Input += inputs.Add;
        BarSegmentButton button = window.Bar.Panel.Find(Id("a.ps1"))!.Segments[0];
        button.Invoke();
        Assert.Single(inputs);
        bar.Deactivate();
        Assert.Empty(window.Bar.Panel.Widgets);
        Assert.False(window.Bar.IsHitTestVisible);
        button.Invoke();
        Click(window.Bar.Panel.Host);
        Assert.Single(inputs);
        bar.Apply(View([Widget("a.ps1", Segment("again"))]), Style(), alwaysOnTop: true);
        Assert.Empty(window.Bar.Panel.Widgets);
        int closed = 0;
        bar.OpenMenu(BarAnchor.Host, Model(), _ => { }, () => closed++);
        Assert.Equal(1, closed);
        bar.Close();
    });

    [Fact]
    public async Task TheSettingsWindowLoadsEveryTabWithNamesAndAPreview()
    {
        await using var harness = new HostHarness(statusBar: BarConfig.Loaded("a_b.ps1,missing.ps1||c.ps1"));
        harness.Ops.Add("a_b.ps1", title: "_Title & <Button/>");
        harness.Ops.Add("z.ps1");
        await harness.StartAsync();
        harness.Host.OnCommand(new HostMenuCommand(HostCommandKind.ShowStatusBarSettings));
        StatusBarSettingsViewModel view = harness.Bar.View!;
        ManagementWindowTests.OnSta(() =>
        {
            var window = new StatusBarSettingsWindow(view, _ => null);
            Assert.True(view.Handlers > 0);
            var root = (FrameworkElement)window.Content;
            int windows = harness.Bars.Windows.Count;
            foreach (object? tab in window.Tabs.Items)
            {
                window.Tabs.SelectedItem = tab;
                ManagementWindowTests.Layout(window, 960, 800);
                Assert.DoesNotContain(ManagementWindowTests.Descendants<AccessText>(window), text => text.Text.Contains("Title", StringComparison.Ordinal));
                foreach (Control control in ManagementWindowTests.Descendants<Control>(window).Where(control => control is Button or TextBox or CheckBox or RadioButton or ListBox && control is not BarSegmentButton))
                {
                    string name = AutomationProperties.GetName(control);
                    string content = control is ContentControl { Content: string text } ? text : string.Empty;
                    Assert.True(name.Length > 0 || content.Length > 0, $"A {control.GetType().Name} has no accessible name.");
                }
            }

            window.Tabs.SelectedIndex = 1;
            ManagementWindowTests.Layout(window, 960, 800);
            Assert.Contains("_Title & <Button/>", ManagementWindowTests.Descendants<TextBlock>(window).Select(block => block.Text));
            Assert.Equal(["a_b.ps1", "missing.ps1", "c.ps1"], window.Preview.Panel.Widgets.Select(widget => widget.Id.Value));
            Assert.All(window.Preview.Panel.Widgets, widget => Assert.StartsWith("Sample", widget.Segments[0].Text.Text, StringComparison.Ordinal));
            Assert.False(window.Preview.IsHitTestVisible);

            // Editing through the controls changes the draft and the preview, and nothing else.
            window.Tabs.SelectedIndex = 2;
            ManagementWindowTests.Layout(window, 960, 800);
            TextBox height = ManagementWindowTests.Descendants<TextBox>(window).Single(box => AutomationProperties.GetName(box) == "Height");
            height.Text = "60";
            Assert.Equal(60, view.Draft.Appearance.Height);
            Assert.Equal(60, window.Preview.Height);
            height.Text = "nonsense";
            ManagementWindowTests.Layout(window, 960, 800);
            Assert.Contains("The height must be a whole number.", ManagementWindowTests.Descendants<TextBlock>(window).Select(block => block.Text));
            Button save = ManagementWindowTests.Descendants<Button>(window).Single(button => "_Save".Equals(button.Content));
            Assert.False(save.IsEnabled);
            Assert.Equal(windows, harness.Bars.Windows.Count);
            Assert.Equal(0, harness.BarStore.Saves);

            foreach (ThemeKind kind in Enum.GetValues<ThemeKind>())
            {
                window.ApplyTheme(kind);
                ManagementWindowTests.Layout(window, 960, 800);
            }

            bool closed = false;
            ((IStatusBarSettingsWindow)window).Closed += () => closed = true;
            ((IStatusBarSettingsWindow)window).Close();
            Assert.True(closed);
            Assert.Null(window.DataContext);
        });
        Assert.Equal(0, harness.Ops.EngineCalls);
    }

    // Platform --------------------------------------------------------------------------------------------------------------

    [Fact]
    public void TheApplicationDeclaresPerMonitorDpiAwarenessAndNothingMore()
    {
        string manifest = File.ReadAllText(Path.Combine(FindRepository(), "src", "TrayWisp.Desktop", "app.manifest"));
        var document = System.Xml.Linq.XDocument.Parse(manifest);
        Assert.Equal("PerMonitorV2, PerMonitor", document.Descendants().Single(element => element.Name.LocalName == "dpiAwareness").Value);
        Assert.Equal("asInvoker", document.Descendants().Single(element => element.Name.LocalName == "requestedExecutionLevel").Attribute("level")!.Value);
        Assert.Equal("false", document.Descendants().Single(element => element.Name.LocalName == "requestedExecutionLevel").Attribute("uiAccess")!.Value);

        // Embedded in the application that was built.
        string executable = Path.Combine(AppContext.BaseDirectory, "TrayWisp.Desktop.exe");
        Assert.SkipUnless(File.Exists(executable), "The application host was not copied next to the tests.");
        Assert.Contains("PerMonitorV2, PerMonitor", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(executable)), StringComparison.Ordinal);
    }

    // Reads the machine's actual monitors and foreground window; changes and keeps nothing.
    [Fact]
    public void MonitorsAndTheForegroundAreReadWithoutChangingAnything()
    {
        StatusBarMonitorInventory inventory = DisplayObserver.GetMonitors();
        foreach (StatusBarMonitor monitor in inventory.Monitors)
        {
            Assert.True(monitor.Bounds.Contains(monitor.WorkArea));
            Assert.True(StatusBarMonitorSelection.IsValidMonitorId(monitor.Id));
            Assert.False(monitor.Name.Contains('\0', StringComparison.Ordinal));
        }

        Assert.Equal(inventory.Monitors, DisplayObserver.GetMonitors().Monitors);
        _ = DisplayObserver.GetForeground();
        _ = DisplayObserver.IsPerMonitorAware;
    }

    [Fact]
    public void ThePlatformFollowsDisplayAndAppearanceMessagesOnlyWhileStarted() => ManagementWindowTests.OnSta(() =>
    {
        var platform = new WpfBarPlatform(Dispatcher.CurrentDispatcher);
        int displays = 0;
        int appearance = 0;
        platform.DisplaysChanged += () => displays++;
        platform.AppearanceChanged += () => appearance++;
        platform.StartNotifications();
        DisplayListener listener = platform.Listener!;
        platform.StartNotifications();
        Assert.Same(listener, platform.Listener);
        listener.Deliver(NativeMethods.WmDisplayChange, 32);
        listener.Deliver(NativeMethods.WmSettingChange, NativeMethods.SpiSetWorkArea);
        Assert.Equal((2, 0), (displays, appearance));
        listener.Deliver(NativeMethods.WmSettingChange, NativeMethods.SpiSetHighContrast);
        listener.Deliver(NativeMethods.WmSettingChange, 0);
        listener.Deliver(NativeMethods.WmSettingChange, 0x0025);
        listener.Deliver(0x0400, 0);
        Assert.Equal((2, 2), (displays, appearance));
        platform.StopNotifications();
        platform.StopNotifications();
        Assert.Null(platform.Listener);
        Assert.Equal(0, listener.Handle);
        platform.StartNotifications();
        Assert.NotSame(listener, platform.Listener);
        platform.StopNotifications();
        Assert.True(StatusBarContrast.Ratio(platform.GetTheme().Background, platform.GetTheme().Foreground) >= 1);
    });

    [Fact]
    public void FontsAreEnumeratedOnceInTheBackground() => ManagementWindowTests.OnSta(() =>
    {
        var platform = new WpfBarPlatform(Dispatcher.CurrentDispatcher);
        int changes = 0;
        platform.AppearanceChanged += () => changes++;
        Assert.Empty(platform.GetFonts());
        Task loading = platform.Loading;
        _ = platform.GetFonts();
        Assert.Same(loading, platform.Loading);
        for (int i = 0; i < 3000 && changes == 0; i++)
        {
            Pump();
            Thread.Sleep(10);
        }

        Assert.Equal(1, changes);
        Assert.Contains("Segoe UI", platform.GetFonts());
    });

    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));

    // Runs what is queued on this thread's dispatcher.
    internal static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static string FindRepository()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "TrayWisp.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.SkipWhen(directory is null, "The repository was not found next to the test output.");
        return directory.FullName;
    }
}
