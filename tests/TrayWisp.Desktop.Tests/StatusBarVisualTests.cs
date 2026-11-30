using System.Collections.Immutable;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using TrayWisp.Core.Output;
using TrayWisp.Core.StatusBar;
using TrayWisp.Desktop.StatusBar;
using TrayWisp.Desktop.Ui;
using Xunit;
using static TrayWisp.Desktop.Tests.StatusBarWindowTests;

namespace TrayWisp.Desktop.Tests;

// The visuals of title segments with the real WPF elements on an STA thread: laid out and drawn, never shown. How they look on a
// desktop is not tested here.
public sealed class StatusBarVisualTests
{
    private static readonly double[] Samples = [.. Enumerable.Range(0, OutputVisual.MaxSparklineSamples).Select(i => Math.Round(50 + (45 * Math.Sin(i / 3.0)), 2))];

    private static readonly string[] Badges = ["3", "i", "99+", "WWWWWWWWWWWWWWWWWWWWWWWW", "_a & <b> {Binding}", "\u0645\u0631\u062D\u0628\u0627", "\U0001F469\u200D\U0001F469\u200D\U0001F467"];
    private static readonly string[] Unequal = ["x", "A label that is rather long", "y"];
    private static readonly string[] Prefixes = ["p", "d", "c"];

    private static OutputVisual[] Visuals() =>
    [
        JsonOutput.Icon(OutputIcon.Cpu),
        JsonOutput.Progress(0),
        JsonOutput.Progress(100, OutputIcon.Memory),
        JsonOutput.Progress(24.5),
        JsonOutput.Badge("3", OutputIcon.Notification),
        JsonOutput.Badge("WWWWWWWWWWWWWWWWWWWWWWWW"),
        JsonOutput.Sparkline(Samples, OutputIcon.Activity),
        JsonOutput.Sparkline([50, 50]),
    ];

    internal static BarContent Content(BarView view, BarStyle? style = null, double width = 1000, double height = 36)
    {
        var content = new BarContent(_ => null);
        content.Apply(view, style ?? Style());
        Layout(content, width, height);
        return content;
    }

    internal static BarSegmentButton Button(BarContent content, string id = "a.ps1", int segment = 0) => content.Panel.Find(Id(id))!.Segments[segment];

    internal static List<Drawing> Leaves(Drawing? drawing) => drawing switch
    {
        null => [],
        DrawingGroup group => [.. group.Children.SelectMany(Leaves)],
        _ => [drawing],
    };

    private static double Natural(TextBlock text)
    {
        var copy = new TextBlock { Text = text.Text, FontFamily = text.FontFamily, FontSize = text.FontSize, UseLayoutRounding = true };
        copy.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return copy.DesiredSize.Width;
    }

    private static List<GeometryDrawing> Shapes(BarSegmentButton button) => [.. Leaves(button.Shown.Drawing).OfType<GeometryDrawing>()];

    // Layout ---------------------------------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(StatusBarWindowTests.Narrow), MemberType = typeof(StatusBarWindowTests))]
    public void DecoratedTitlesStayInTheirPlaceAtAnyWidthAndHeight(double width, int padding, bool highContrast) => ManagementWindowTests.OnSta(() =>
    {
        OutputVisual[] visuals = Visuals();
        AssertEverythingInItsPlace(width, padding, highContrast, (segment, index) => segment with { Visual = visuals[index % visuals.Length] });
    });

    [Fact]
    public void EveryDecorationIsShownWhereThereIsRoom() => ManagementWindowTests.OnSta(() =>
    {
        OutputVisual[] visuals = Visuals();
        BarContent content = Content(View([.. visuals.Select((visual, i) => Widget($"p{i}.ps1", Segment("Label", visual: visual)))]), width: 2000);
        for (int i = 0; i < visuals.Length; i++)
        {
            BarSegmentButton button = Button(content, $"p{i}.ps1");
            bool hasValue = visuals[i].ToShortText().Length > 0;
            Assert.Equal(new StatusBarDecorations(visuals[i].Icon is not null, hasValue), button.Shown.Shown);
            Assert.NotEmpty(Leaves(button.Shown.Drawing));

            // The whole label, and everything drawn inside of the segment.
            button.Text.Measure(new Size(double.PositiveInfinity, 36));
            Assert.True(button.Text.DesiredSize.Width <= button.Text.RenderSize.Width + 1.01, $"{i}");
            Rect bounds = button.Shown.Drawing!.Bounds;
            Assert.True(bounds.Left >= -1 && bounds.Top >= -1 && bounds.Right <= button.Shown.RenderSize.Width + 1 && bounds.Bottom <= button.Shown.RenderSize.Height + 1, $"{bounds} in {button.Shown.RenderSize}");
        }

        AssertNoOverlap(content);
    });

    // The label is never trimmed for a decoration, and a bar without room for decorations is laid out as if there were none.
    [Fact]
    public void DecorationsTakeNothingFromLabels() => ManagementWindowTests.OnSta(() =>
    {
        OutputVisual[] visuals = Visuals();
        BarWidgetView[] Widgets(string prefix, bool decorated) =>
            [.. Enumerable.Range(0, 4).Select(i => Widget($"{prefix}{i}.ps1", [.. Enumerable.Range(0, 2).Select(j => Segment($"{prefix} label {i} {j}", visual: decorated ? visuals[(i + j) % visuals.Length] : null))]))];
        BarView plain = View(Widgets("l", false), Widgets("c", false), Widgets("r", false));
        BarView rich = View(Widgets("l", true), Widgets("c", true), Widgets("r", true));
        bool shed = false;
        bool trimmed = false;
        BarContent first = Content(plain);
        BarContent second = Content(rich);
        for (int width = 2600; width >= 20; width -= 11)
        {
            Layout(first, width);
            Layout(second, width);
            Assert.Equal(first.Panel.Collapsed, second.Panel.Collapsed);
            Assert.Equal(Frame(first.Panel.Host, first), Frame(second.Panel.Host, second));
            AssertNoOverlap(second);
            foreach (BarWidget widget in first.Panel.Widgets)
            {
                BarWidget other = second.Panel.Find(widget.Id)!;
                for (int i = 0; i < widget.Segments.Count; i++)
                {
                    Assert.Equal(widget.Segments[i].IsHitTestVisible, other.Segments[i].IsHitTestVisible);

                    // What is left after rounding to device pixels differs; the label's own width, or what it was given, does not.
                    double label = Math.Min(widget.Segments[i].Text.RenderSize.Width, Natural(widget.Segments[i].Text));
                    Assert.True(other.Segments[i].Text.RenderSize.Width >= label - 0.01, $"{width}: {other.Segments[i].Text.RenderSize.Width} < {label}");
                    bool isTrimmed = widget.Segments[i].RenderSize.Width < widget.Segments[i].Natural.Label - 0.6;
                    trimmed |= isTrimmed;
                    Assert.False(isTrimmed && other.Segments[i].Shown.Shown != default, $"{width}");
                    shed |= other.Segments[i].Shown.Shown == default;
                }
            }
        }

        Assert.True(shed && trimmed);
    });

    // Within a widget too: where there is room for the labels only, all of them are whole, however unequal they are.
    [Fact]
    public void AShortTitlesDecorationTakesNothingFromALongTitle() => ManagementWindowTests.OnSta(() =>
    {
        OutputVisual visual = JsonOutput.Badge("3", OutputIcon.Activity);
        BarWidgetView Titles(bool decorated) => Widget("a.ps1", [.. Unequal.Select(text => Segment(text, visual: decorated ? visual : null))]);
        BarContent plain = Content(View([Titles(false)]));
        double labels = plain.Panel.Find(Id("a.ps1"))!.NaturalWidth;
        double without = 1000 - Frame(plain.Panel.Host, plain).Right;
        Assert.True(labels < without);
        BarContent rich = Content(View([Titles(true)]));
        for (double extra = 0; extra < 260; extra += 3)
        {
            Layout(rich, Frame(plain.Panel.Host, plain).Right + Style().Spacing + labels + Style().Padding + extra);
            foreach (BarSegmentButton button in rich.Panel.Find(Id("a.ps1"))!.Segments)
            {
                Assert.True(button.IsHitTestVisible && button.Text.RenderSize.Width >= Natural(button.Text) - 0.01, $"{extra}: {button.Text.Text} has {button.Text.RenderSize.Width} of {Natural(button.Text)}");
            }
        }

        Assert.All(rich.Panel.Find(Id("a.ps1"))!.Segments, button => Assert.True(button.Shown.Shown is { Icon: true, Value: true }));
    });

    [Theory]
    [InlineData(1, false)]
    [InlineData(13, false)]
    [InlineData(16, true)]
    [InlineData(20, true)]
    [InlineData(24, true)]
    [InlineData(80, true)]
    public void SmallHeightsShowNoDecorations(double height, bool shown) => ManagementWindowTests.OnSta(() =>
    {
        BarContent content = Content(View([Widget("a.ps1", Segment("Label", size: 10, visual: JsonOutput.Progress(50, OutputIcon.Cpu)))]), height: height);
        Assert.Equal(shown && height >= StatusBarLayoutPolicy.MinHostSize, Button(content).Shown.Shown.Icon);
        Assert.True(content.Panel.IsMeasureValid && content.Panel.IsArrangeValid);
    });

    // Geometry is in device-independent units: the same at every position and under every transformation.
    [Fact]
    public void LayoutSettlesInOnePassAndIsRepeatable() => ManagementWindowTests.OnSta(() =>
    {
        BarContent content = Content(View([.. Visuals().Select((visual, i) => Widget($"p{i}.ps1", Segment("Label " + i, visual: visual)))]), width: 700);
        Rect[] Frames() => [.. content.Panel.Widgets.Select(widget => Frame(widget, content))];
        Rect[] before = Frames();
        foreach (double width in new double[] { 100, 30, 1, 2000, 700 })
        {
            Layout(content, width);
            StatusBarArrangement? arrangement = content.Panel.Arrangement;
            int drawings = content.Panel.Widgets.Sum(widget => widget.Segments[0].Shown.Drawings);
            content.UpdateLayout();
            Pump();
            Assert.Same(arrangement, content.Panel.Arrangement);
            Assert.Equal(drawings, content.Panel.Widgets.Sum(widget => widget.Segments[0].Shown.Drawings));
            Assert.True(content.Panel.IsMeasureValid && content.Panel.IsArrangeValid && content.IsMeasureValid);
        }

        Assert.Equal(before, Frames());
        content.Panel.InvalidateMeasure();
        content.UpdateLayout();
        Assert.Equal(before, Frames());
    });

    // Drawing ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void EveryIconIsDrawnFromBuiltInShapesOnly() => ManagementWindowTests.OnSta(() =>
    {
        var seen = new HashSet<string>();
        var host = Geometry.Parse("M 6,0 L 12,6 L 6,12 L 0,6 Z");
        foreach (OutputIcon icon in Enum.GetValues<OutputIcon>())
        {
            (Geometry outline, Geometry? solid) = BarIcons.Get(icon);
            Assert.True(outline.IsFrozen || outline.CanFreeze);
            foreach (Geometry geometry in new[] { outline, solid }.OfType<Geometry>())
            {
                Assert.True(geometry.Bounds.Left >= 0 && geometry.Bounds.Top >= 0 && geometry.Bounds.Right <= BarIcons.Grid && geometry.Bounds.Bottom <= BarIcons.Grid, $"{icon}: {geometry.Bounds}");
                Assert.NotEqual(host.ToString(System.Globalization.CultureInfo.InvariantCulture), geometry.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            Assert.True(seen.Add(outline.ToString(System.Globalization.CultureInfo.InvariantCulture) + solid?.ToString(System.Globalization.CultureInfo.InvariantCulture)), $"{icon} looks like another one.");

            BarContent content = Content(View([Widget("a.ps1", Segment("x", visual: JsonOutput.Icon(icon)))]));
            List<Drawing> leaves = Leaves(Button(content).Shown.Drawing);
            Assert.NotEmpty(leaves);
            Assert.All(leaves, leaf => Assert.IsType<GeometryDrawing>(leaf));
            Assert.Equal(StatusBarDecorationPolicy.IconSize, Math.Max(Button(content).Shown.Drawing!.Bounds.Width, Button(content).Shown.Drawing!.Bounds.Height), 4.0);
        }

        // No picture, font or other resource is ever loaded for a title.
        BarContent all = Content(View([.. Visuals().Select((visual, i) => Widget($"p{i}.ps1", Segment("x", visual: visual)))]), width: 2000);
        Assert.Empty(ManagementWindowTests.Descendants<Image>(all));
        foreach (BarWidget widget in all.Panel.Widgets)
        {
            Assert.All(Leaves(widget.Segments[0].Shown.Drawing), leaf => Assert.True(leaf is GeometryDrawing or GlyphRunDrawing, leaf.GetType().Name));
        }
    });

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(24.5)]
    [InlineData(99)]
    [InlineData(100)]
    public void ProgressIsProportionalInsideAFixedFrame(double value) => ManagementWindowTests.OnSta(() =>
    {
        BarContent content = Content(View([Widget("a.ps1", Segment("x", visual: JsonOutput.Progress(value)))]));
        List<GeometryDrawing> shapes = Shapes(Button(content));
        GeometryDrawing frame = Assert.Single(shapes, shape => shape.Pen is not null);
        Assert.Equal(StatusBarDecorationPolicy.ProgressWidth - 1, frame.Geometry.Bounds.Width, 0.01);
        Assert.Equal(StatusBarDecorationPolicy.ProgressHeight - 1, frame.Geometry.Bounds.Height, 0.01);
        GeometryDrawing? filled = shapes.SingleOrDefault(shape => shape.Brush is not null);
        Assert.Equal(value > 0, filled is not null);
        Assert.Equal(StatusBarDecorationPolicy.ProgressWidth * value / 100, filled?.Geometry.Bounds.Width ?? 0, 0.01);
    });

    [Theory]
    [InlineData(new double[] { 0, 100 }, 12)]
    [InlineData(new double[] { 50, 50, 50 }, 0)]
    [InlineData(new double[] { 0, 0 }, 0)]
    [InlineData(new double[] { 100, 100 }, 0)]
    [InlineData(new double[] { 10, 20 }, 1.2)]
    public void ASparklineIsOneLineOnAFixedScale(double[] samples, double height) => ManagementWindowTests.OnSta(() =>
    {
        BarContent content = Content(View([Widget("a.ps1", Segment("x", visual: JsonOutput.Sparkline(samples)))]));
        GeometryDrawing line = Assert.Single(Shapes(Button(content)));
        Assert.Equal(StatusBarDecorationPolicy.SparklineWidth - 2, line.Geometry.Bounds.Width, 0.01);
        Assert.Equal(height, line.Geometry.Bounds.Height, 0.01);
    });

    [Fact]
    public void ABadgeHasABoundedWidthAndStaysText() => ManagementWindowTests.OnSta(() =>
    {
        foreach (string text in Badges)
        {
            BarContent content = Content(View([Widget("a.ps1", Segment("x", visual: JsonOutput.Badge(text)))]));
            BarSegmentButton button = Button(content);
            Rect frame = Shapes(button).Single(shape => shape.Brush is not null && shape.Geometry is RectangleGeometry).Geometry.Bounds;
            Assert.InRange(frame.Width, StatusBarDecorationPolicy.IconSize, StatusBarDecorationPolicy.MaxBadgeWidth);
            Assert.True(frame.Right <= button.Shown.RenderSize.Width + 0.01);

            // The whole text, or its beginning and an ellipsis: never cut by the frame.
            List<GlyphRunDrawing> runs = [.. Leaves(button.Shown.Drawing).OfType<GlyphRunDrawing>()];
            Assert.NotEmpty(runs);
            Assert.All(runs, run => Assert.True(run.Bounds.Left >= frame.Left && run.Bounds.Right <= frame.Right, $"{text}: {run.Bounds} in {frame}"));
        }

        // Characters that show nothing are visible as escapes, within the same width.
        Rect hidden = Shapes(Button(Content(View([Widget("a.ps1", Segment("x", visual: JsonOutput.Badge("a\u200Bb")))])))).Single(shape => shape.Brush is not null).Geometry.Bounds;
        Rect shown = Shapes(Button(Content(View([Widget("a.ps1", Segment("x", visual: JsonOutput.Badge("ab")))])))).Single(shape => shape.Brush is not null).Geometry.Bounds;
        Assert.True(hidden.Width > shown.Width + 20);
    });

    // Colours --------------------------------------------------------------------------------------------------------------------

    private static Color Ink(BarSegmentButton button)
    {
        GeometryDrawing shape = Shapes(button)[0];
        return ((SolidColorBrush)(shape.Brush ?? shape.Pen.Brush)).Color;
    }

    private static OutputColor ToOutput(Color color) => new(color.R, color.G, color.B);

    [Theory]
    [InlineData(nameof(ThemeKind.Dark))]
    [InlineData(nameof(ThemeKind.Light))]
    [InlineData(nameof(ThemeKind.HighContrast))]
    public void DecorationsHaveTheLabelsColourAndItsContrast(string theme) => ManagementWindowTests.OnSta(() =>
    {
        ThemeKind kind = Enum.Parse<ThemeKind>(theme);
        BarStyle style = Style(kind: kind);
        OutputColor hint = kind == ThemeKind.Light ? new(0x10, 0x40, 0x10) : new(0x86, 0xEF, 0xAC);
        OutputVisual[] visuals = [JsonOutput.Progress(50, OutputIcon.Cpu), JsonOutput.Badge("3"), JsonOutput.Sparkline([1, 2])];
        BarContent content = Content(View([.. visuals.SelectMany((visual, i) => new[] { Widget($"p{i}.ps1", Segment("x", visual: visual)), Widget($"d{i}.ps1", Segment("x", enabled: false, visual: visual)), Widget($"c{i}.ps1", Segment("x", color: hint, visual: visual)) })]), style, width: 2000);
        Assert.Equal(kind == ThemeKind.HighContrast ? 1 : 0, content.BorderThickness.Left);
        for (int i = 0; i < visuals.Length; i++)
        {
            foreach (string prefix in Prefixes)
            {
                BarSegmentButton button = Button(content, $"{prefix}{i}.ps1");
                Color label = ((SolidColorBrush)button.Text.Foreground).Color;
                Assert.Equal(label, Ink(button));
                Assert.True(StatusBarContrast.Ratio(ToOutput(Ink(button)), style.Background) >= StatusBarContrast.MinimumRatio);

                // A badge is the same two colours the other way round.
                if (visuals[i].Badge is not null)
                {
                    GlyphRunDrawing text = Assert.Single(Leaves(button.Shown.Drawing).OfType<GlyphRunDrawing>());
                    Assert.Equal(style.Background, ToOutput(((SolidColorBrush)text.ForegroundBrush).Color));
                    Assert.Equal(255, ((SolidColorBrush)text.ForegroundBrush).Color.A);
                }
            }
        }

        // Nothing of TrayWisp's own colour.
        Color accent = ((SolidColorBrush)content.Resources["Bar.Accent"]).Color;
        Assert.All(content.Panel.Widgets.Where(_ => kind != ThemeKind.HighContrast), widget => Assert.NotEqual(accent, Ink(widget.Segments[0])));
    });

    [Fact]
    public void DecorationsFollowANewThemeAtOnce() => ManagementWindowTests.OnSta(() =>
    {
        BarView view = View([Widget("a.ps1", Segment("x", visual: JsonOutput.Badge("3", OutputIcon.Cpu)))]);
        BarContent content = Content(view, Style(kind: ThemeKind.Dark));
        BarSegmentButton button = Button(content);
        Color before = Ink(button);
        content.Apply(view, Style(kind: ThemeKind.HighContrast));
        content.UpdateLayout();
        Assert.NotEqual(before, Ink(button));
        Assert.Equal(Colors.White, Ink(button));
        Assert.Equal(Colors.Black, ((SolidColorBrush)Assert.Single(Leaves(button.Shown.Drawing).OfType<GlyphRunDrawing>()).ForegroundBrush).Color);
    });

    // Elements and identity ------------------------------------------------------------------------------------------------------

    [Fact]
    public void ASegmentHasOneMoreElementWhateverItShows() => ManagementWindowTests.OnSta(() =>
    {
        int Elements(OutputVisual? visual)
        {
            BarContent content = Content(View([Widget("a.ps1", Segment("x", visual: visual))]));
            return ManagementWindowTests.Descendants<UIElement>(Button(content)).Count();
        }

        // The button, its frame, the presenter, the content and the label; an icon or 64 samples add none.
        int plain = Elements(null);
        Assert.Equal(5, plain);
        Assert.All(Visuals(), visual => Assert.Equal(plain, Elements(visual)));

        // The most a bar can show: 128 titles of at most 16 per widget.
        OutputVisual most = JsonOutput.Sparkline(Samples, OutputIcon.Activity);
        BarContent full = Content(View([.. Enumerable.Range(0, 8).Select(i => Widget($"p{i}.ps1", [.. Enumerable.Range(0, BarPresenter.MaxTitlesPerWidget).Select(_ => Segment("x", visual: most))]))]), width: 8000);
        Assert.Equal(8 + BarPresenter.MaxTitles, full.Created);
        Assert.True(ManagementWindowTests.Descendants<UIElement>(full).Count() < 1000);
    });

    [Fact]
    public void UpdatesKeepTheElementsDrawOnceAndReplaceTheBindings() => ManagementWindowTests.OnSta(() =>
    {
        BarContent content = Content(View([Widget("a.ps1", Segment("CPU", visual: JsonOutput.Progress(0, OutputIcon.Cpu)))]));
        BarSegmentButton button = Button(content);
        BarSegmentContent shown = button.Shown;
        int created = content.Created;
        for (int i = 1; i <= 50; i++)
        {
            BarWidgetView next = Widget("a.ps1", Segment("CPU", visual: JsonOutput.Progress(i, OutputIcon.Cpu)));
            StatusBarArrangement? arrangement = content.Panel.Arrangement;
            int drawings = shown.Drawings;
            content.Apply(View([next]), Style());
            content.UpdateLayout();
            Assert.Same(next.Segments[0], button.Segment);
            Assert.Equal(StatusBarDecorationPolicy.ProgressWidth * i / 100, Shapes(button).Where(shape => shape.Brush is not null).Max(shape => shape.Geometry.Bounds.Width), 0.01);
            Assert.Equal(drawings + 1, shown.Drawings);

            // Nothing but the drawing changed: no layout.
            Assert.Same(arrangement, content.Panel.Arrangement);
        }

        // The same look again, with another segment (another publication): the segment is replaced, nothing is drawn.
        int last = shown.Drawings;
        BarWidgetView same = Widget("a.ps1", Segment("CPU", visual: JsonOutput.Progress(50, OutputIcon.Cpu)));
        Assert.NotSame(same.Segments[0], button.Segment);
        content.Apply(View([same]), Style());
        content.UpdateLayout();
        Assert.Same(same.Segments[0], button.Segment);
        Assert.Equal(last, shown.Drawings);
        Assert.Equal(created, content.Created);
        Assert.Same(shown, Button(content).Shown);
    });

    [Fact]
    public void WithdrawnVisualsDisappearAtOnce() => ManagementWindowTests.OnSta(() =>
    {
        foreach (OutputVisual visual in Visuals())
        {
            BarContent content = Content(View([Widget("a.ps1", Segment("x", visual: visual))]));
            BarSegmentButton button = Button(content);
            Assert.NotEmpty(Leaves(button.Shown.Drawing));

            // Before any layout, also when one is due: a hidden window may never get it.
            button.Shown.InvalidateArrange();
            Assert.False(button.Shown.IsArrangeValid);
            content.Apply(View([Widget("a.ps1")]), Style());
            Assert.Empty(Leaves(button.Shown.Drawing));
            Assert.Null(button.Shown.Visual);
            Assert.DoesNotContain(visual.ToDescription(), AutomationProperties.GetName(button), StringComparison.Ordinal);
            content.UpdateLayout();
            Assert.Empty(Leaves(button.Shown.Drawing));
            Assert.Equal(button.Natural.Label, button.Natural.Full);
        }
    });

    [Fact]
    public void AVisualIsNoTargetOfItsOwn() => ManagementWindowTests.OnSta(() =>
    {
        BarContent content = Content(View([Widget("a.ps1", Segment("x", visual: JsonOutput.Progress(50, OutputIcon.Cpu)))]));
        BarSegmentButton button = Button(content);
        Assert.Single(ManagementWindowTests.Descendants<System.Windows.Controls.Primitives.ButtonBase>(button).Prepend(button).Distinct());
        Assert.Empty(ManagementWindowTests.Descendants<System.Windows.Shapes.Path>(button));
        Assert.False(button.Shown.Focusable);

        // Wherever it is pressed, it is the title's segment.
        BarInput? raised = null;
        content.Input += input => raised = input;
        button.Press();
        button.Invoke();
        Assert.Same(button.Segment, Assert.IsType<BarWidgetInput>(raised).Segment);
    });

    [Fact]
    public void TheAccessibleNameSaysWhatIsDrawn() => ManagementWindowTests.OnSta(() =>
    {
        BarContent content = Content(View([Widget("a.ps1", Segment("CPU", visual: JsonOutput.Progress(24, OutputIcon.Cpu)), Segment("Off", enabled: false, visual: JsonOutput.Badge("3")), Segment("Plain"))]));
        Assert.Equal("CPU (icon cpu, progress 24%). Widget of plugin a.ps1", AutomationProperties.GetName(Button(content)));
        Assert.Equal("Off (badge \"3\"), disabled. Widget of plugin a.ps1", AutomationProperties.GetName(Button(content, segment: 1)));
        Assert.Equal("Plain. Widget of plugin a.ps1", AutomationProperties.GetName(Button(content, segment: 2)));
    });

    [Fact]
    public void AClickKeepsTheSegmentThatWasPressedWhenOnlyTheVisualChanges() => ManagementWindowTests.OnSta(() =>
    {
        BarWidgetView old = Widget("a.ps1", Segment("CPU", visual: JsonOutput.Progress(1)));
        BarContent content = Content(View([old]));
        var inputs = new List<BarInput>();
        content.Input += inputs.Add;
        BarSegmentButton button = Button(content);
        button.Press();
        BarWidgetView next = Widget("a.ps1", Segment("CPU", visual: JsonOutput.Progress(2)));
        content.Apply(View([next]), Style());
        button.Invoke();
        Assert.Same(old.Segments[0], Assert.IsType<BarWidgetInput>(inputs[^1]).Segment);
        button.Press();
        button.Invoke();
        Assert.Same(next.Segments[0], Assert.IsType<BarWidgetInput>(inputs[^1]).Segment);
    });

    [Fact]
    public void ADeactivatedWindowDrawsNothingOfPlugins() => ManagementWindowTests.OnSta(() =>
    {
        var window = new BarWindow(_ => null);
        window.Apply(View([Widget("a.ps1", Segment("x", visual: JsonOutput.Progress(50)))]), Style(), alwaysOnTop: false);
        BarSegmentButton button = window.Bar.Panel.Find(Id("a.ps1"))!.Segments[0];
        window.Deactivate();
        Assert.Null(window.Bar.Panel.Find(Id("a.ps1")));
        Assert.Null(button.Segment);
        button.Press();
        AssertInert(window.Bar, button.Invoke);
        ((IBarWindow)window).Close();
    });
}
