using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TrayWisp.Core.Output;
using TrayWisp.Core.StatusBar;
using TrayWisp.Desktop.StatusBar;
using TrayWisp.Desktop.Ui;
using Xunit;
using static TrayWisp.Desktop.Tests.StatusBarVisualTests;
using static TrayWisp.Desktop.Tests.StatusBarWindowTests;

namespace TrayWisp.Desktop.Tests;

// When visuals change, and beside labels: what is measured, where it is and what is drawn, with the real WPF elements on an STA
// thread, laid out and never shown.
public sealed class StatusBarVisualLayoutTests
{
    private const double IconPart = StatusBarDecorationPolicy.IconSize + StatusBarDecorationPolicy.Gap;
    private const double ProgressPart = StatusBarDecorationPolicy.ProgressWidth + StatusBarDecorationPolicy.Gap;

    // A label with its visual, between a plain title and another widget, which show what happens to neighbours.
    private static BarView Bar(OutputVisual? visual, string label = "Label") =>
        View([Widget("a.ps1", Segment("A plain title"), Segment(label, visual: visual))], right: [Widget("b.ps1", Segment("Another", visual: JsonOutput.Icon(OutputIcon.Clock)))]);

    private static BarSegmentButton Target(BarContent content) => Button(content, segment: 1);

    // The width of a bar that has this much more than its labels need.
    private static double Width(double room)
    {
        BarContent plain = Content(View([Widget("a.ps1", Segment("A plain title"), Segment("Label"))], right: [Widget("b.ps1", Segment("Another"))]));
        return Frame(plain.Panel.Host, plain).Right + (2 * Style().Spacing) + plain.Panel.Widgets.Sum(widget => widget.NaturalWidth) + Style().Padding + room;
    }

    private static string Drawn(TextBlock text) => string.Concat(Leaves(VisualTreeHelper.GetDrawing(text)).OfType<GlyphRunDrawing>().SelectMany(run => run.GlyphRun.Characters));

    private static bool IsTrimmed(BarSegmentButton button) => Drawn(button.Text) != button.Text.Text;

    private static string Round(Rect rect) => rect.IsEmpty ? "empty" : string.Create(CultureInfo.InvariantCulture, $"{rect.X:0.###} {rect.Y:0.###} {rect.Width:0.###} {rect.Height:0.###}");

    // Everything that is measured, placed and drawn.
    private static string Describe(BarContent content) => string.Join("\n", content.Panel.Widgets.SelectMany(widget => widget.Segments.Select(button =>
    {
        BarSegmentContent shown = button.Shown;
        string drawing = string.Join(", ", Leaves(shown.Drawing).Select(leaf => $"{leaf.GetType().Name} {Round(leaf.Bounds)}"));
        return $"{widget.Id} {Round(Frame(widget, content))} {Round(Frame(button, content))} {button.Natural} {shown.MeasuredIcon} {shown.MeasuredValue} {shown.Shown} text {Round(Frame(button.Text, content))} '{Drawn(button.Text)}' [{drawing}]";
    })));

    private static void AssertAsIfNew(BarContent content, BarView view, double width, double height = 36)
    {
        Assert.True(content.Panel.IsMeasureValid && content.Panel.IsArrangeValid && Target(content).Shown.IsMeasureValid && Target(content).Shown.IsArrangeValid);
        Assert.Equal(Describe(Content(view, width: width, height: height)), Describe(content));
        AssertNoOverlap(content);
    }

    private static bool Differs(OutputVisual? first, OutputVisual? second) => Parts(first) != Parts(second);

    private static (double Icon, double Value) Parts(OutputVisual? visual)
    {
        BarSegmentContent shown = Button(Content(View([Widget("a.ps1", Segment("x", visual: visual))]))).Shown;
        return (shown.MeasuredIcon, shown.MeasuredValue);
    }

    // A badge that takes, with an icon, exactly what a progress indicator takes alone: found by measuring, whatever the fonts are.
    private static OutputVisual EqualToProgress()
    {
        IEnumerable<string> candidates =
            from wide in Enumerable.Range(0, 3)
            from middle in Enumerable.Range(0, 6)
            from narrow in Enumerable.Range(0, 6)
            where wide + middle + narrow > 0
            select new string('W', wide) + new string('3', middle) + new string('i', narrow);
        foreach (string text in candidates)
        {
            OutputVisual visual = JsonOutput.Badge(text, OutputIcon.Cpu);
            if (Parts(visual) == (IconPart, ProgressPart - IconPart))
            {
                return visual;
            }
        }

        throw new Xunit.Sdk.XunitException("No badge of the wanted width was found.");
    }

    // Before the layout that a change needs: nothing is drawn, in an old place or over the text.
    private static void AssertPending(BarContent content)
    {
        BarSegmentContent shown = Target(content).Shown;
        Assert.Empty(Leaves(shown.Drawing));
        Assert.Equal(default, shown.Shown);
        Assert.False(shown.IsMeasureValid);
        Assert.False(content.Panel.IsMeasureValid);
    }

    // Changes of what a visual consists of --------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PartsThatAreAsWideTogetherGetTheirOwnPlaces(bool reverse) => ManagementWindowTests.OnSta(() =>
    {
        OutputVisual progress = JsonOutput.Progress(40);
        OutputVisual badge = EqualToProgress();
        (OutputVisual from, OutputVisual to) = reverse ? (badge, progress) : (progress, badge);
        BarContent content = Content(Bar(from));
        BarSegmentButton button = Target(content);
        StatusBarNaturalWidths before = button.Natural;
        double textBefore = Frame(button.Text, content).X;

        content.Apply(Bar(to), Style());
        AssertPending(content);
        content.UpdateLayout();

        // The same width altogether, and another one of the parts.
        Assert.Equal((before.Label, before.Full), (button.Natural.Label, button.Natural.Full));
        Assert.Equal(reverse ? -IconPart : IconPart, button.Natural.Icon - before.Icon);
        Assert.Equal(reverse ? (0, ProgressPart) : (IconPart, ProgressPart - IconPart), (button.Shown.MeasuredIcon, button.Shown.MeasuredValue));
        Assert.Equal(new StatusBarDecorations(!reverse, true), button.Shown.Shown);
        Assert.Equal(reverse ? -IconPart : IconPart, Frame(button.Text, content).X - textBefore, 1.0);
        AssertAsIfNew(content, Bar(to), 1000);
    });

    [Fact]
    public void AnIconIsShownWhereTheValueBeforeItDidNotFit() => ManagementWindowTests.OnSta(() =>
    {
        double width = Width(IconPart + 2);
        OutputVisual badge = EqualToProgress();
        BarContent content = Content(Bar(JsonOutput.Progress(40)), width: width);
        Assert.Equal(default, Target(content).Shown.Shown);
        content.Apply(Bar(badge), Style());
        AssertPending(content);
        content.UpdateLayout();
        Assert.Equal(new StatusBarDecorations(true, false), Target(content).Shown.Shown);
        Assert.NotEmpty(Leaves(Target(content).Shown.Drawing));
        Assert.False(IsTrimmed(Target(content)));
        AssertAsIfNew(content, Bar(badge), width);
    });

    [Fact]
    public void AValueThatDoesNotFitTakesThePlaceOfAnIconThatDid() => ManagementWindowTests.OnSta(() =>
    {
        double width = Width(IconPart + 2);
        foreach (OutputVisual before in new[] { JsonOutput.Icon(OutputIcon.Cpu), EqualToProgress(), JsonOutput.Progress(1, OutputIcon.Cpu) })
        {
            BarContent content = Content(Bar(before), width: width);
            Assert.Equal(new StatusBarDecorations(true, false), Target(content).Shown.Shown);
            double with = Frame(Target(content).Text, content).X;
            content.Apply(Bar(JsonOutput.Progress(40)), Style());
            AssertPending(content);
            content.UpdateLayout();

            // No room is kept for the icon that is gone.
            Assert.Equal(default, Target(content).Shown.Shown);
            Assert.Empty(Leaves(Target(content).Shown.Drawing));
            Assert.Equal(with - IconPart, Frame(Target(content).Text, content).X, 1.0);
            AssertAsIfNew(content, Bar(JsonOutput.Progress(40)), width);
        }
    });

    // From everything to everything, with room for everything, for parts of it, and for nothing: always as if it had never been
    // anything else.
    [Theory]
    [InlineData(-30)]
    [InlineData(0)]
    [InlineData(20)]
    [InlineData(28)]
    [InlineData(47)]
    [InlineData(70)]
    [InlineData(400)]
    public void EveryChangeEndsAsIfItWereNew(double room) => ManagementWindowTests.OnSta(() =>
    {
        double width = Width(room);
        OutputVisual?[] visuals =
        [
            null,
            JsonOutput.Icon(OutputIcon.Cpu),
            JsonOutput.Progress(40),
            JsonOutput.Progress(60, OutputIcon.Memory),
            JsonOutput.Badge("3"),
            JsonOutput.Badge("99+"),
            JsonOutput.Badge("WWWWWWWWWWWWWWWW", OutputIcon.Check),
            EqualToProgress(),
            JsonOutput.Sparkline([0, 100, 50]),
            JsonOutput.Sparkline([1, 2], OutputIcon.Activity),
        ];
        string[] expected = [.. visuals.Select(visual => Describe(Content(Bar(visual), width: width)))];
        bool[,] differs = new bool[visuals.Length, visuals.Length];
        (double, double)[] parts = [.. visuals.Select(Parts)];
        for (int i = 0; i < visuals.Length; i++)
        {
            for (int j = 0; j < visuals.Length; j++)
            {
                differs[i, j] = parts[i] != parts[j];
            }
        }

        BarContent content = Content(Bar(visuals[0]), width: width);
        int created = content.Created;
        BarSegmentContent shown = Target(content).Shown;
        for (int i = 0; i < visuals.Length; i++)
        {
            for (int j = 0; j < visuals.Length; j++)
            {
                content.Apply(Bar(visuals[i]), Style());
                content.UpdateLayout();
                Assert.Equal(expected[i], Describe(content));
                BarView next = Bar(visuals[j]);
                content.Apply(next, Style());
                Assert.Same(next.Left[0].Segments[1], Target(content).Segment);
                if (differs[i, j])
                {
                    AssertPending(content);
                }

                // Twice before the layout, and back again, makes no difference.
                content.Apply(Bar(visuals[(i + j) % visuals.Length]), Style());
                content.Apply(Bar(visuals[j]), Style());
                content.UpdateLayout();
                Assert.Equal(expected[j], Describe(content));
                Assert.True(content.Panel.IsMeasureValid && shown.IsMeasureValid && shown.IsArrangeValid);
            }
        }

        Assert.Equal(created, content.Created);
        Assert.Same(shown, Target(content).Shown);
        AssertNoOverlap(content);
    });

    // Another value of the same width -----------------------------------------------------------------------------------------

    [Fact]
    public void AValueOfTheSameWidthIsDrawnWithoutALayout() => ManagementWindowTests.OnSta(() =>
    {
        // Two badges of the least width are equally wide in every font.
        (OutputVisual From, OutputVisual To)[] changes =
        [
            (JsonOutput.Badge("i"), JsonOutput.Badge("l")),
            (JsonOutput.Badge("i", OutputIcon.Cpu), JsonOutput.Badge("l", OutputIcon.Disk)),
            (JsonOutput.Icon(OutputIcon.Cpu), JsonOutput.Icon(OutputIcon.Disk)),
            (JsonOutput.Progress(1), JsonOutput.Progress(99)),
            (JsonOutput.Progress(1, OutputIcon.Cpu), JsonOutput.Progress(1, OutputIcon.Disk)),
            (JsonOutput.Sparkline([0, 1]), JsonOutput.Sparkline([100, 99, 3])),
        ];
        foreach ((OutputVisual from, OutputVisual to) in changes)
        {
            Assert.False(Differs(from, to));
            BarContent content = Content(Bar(from));
            BarSegmentContent shown = Target(content).Shown;
            StatusBarArrangement? arrangement = content.Panel.Arrangement;
            DrawingGroup? before = shown.Drawing;
            StatusBarDecorations decorations = shown.Shown;
            int drawings = shown.Drawings;
            content.Apply(Bar(to), Style());
            Assert.True(content.Panel.IsMeasureValid && content.Panel.IsArrangeValid && shown.IsMeasureValid && shown.IsArrangeValid);
            Assert.Equal(drawings + 1, shown.Drawings);
            Assert.Equal(decorations, shown.Shown);
            Assert.NotEmpty(Leaves(shown.Drawing));
            Assert.NotSame(before, shown.Drawing);
            content.UpdateLayout();
            Assert.Same(arrangement, content.Panel.Arrangement);
            AssertAsIfNew(content, Bar(to), 1000);
        }
    });

    [Fact]
    public void OrdinaryUpdatesComputeNoLayoutAndReplaceTheBinding() => ManagementWindowTests.OnSta(() =>
    {
        foreach (OutputIcon? icon in new OutputIcon?[] { null, OutputIcon.Cpu })
        {
            BarContent content = Content(Bar(JsonOutput.Progress(0, icon)));
            StatusBarArrangement? arrangement = content.Panel.Arrangement;
            BarSegmentContent shown = Target(content).Shown;
            int created = content.Created;
            int first = shown.Drawings;
            for (int i = 1; i <= 60; i++)
            {
                BarView next = Bar(JsonOutput.Progress(i, icon));
                content.Apply(next, Style());
                Assert.True(content.Panel.IsMeasureValid && shown.IsMeasureValid);
                content.UpdateLayout();
                Assert.Same(next.Left[0].Segments[1], Target(content).Segment);
            }

            // The very same look: a new binding, and nothing else.
            BarView same = Bar(JsonOutput.Progress(60, icon));
            content.Apply(same, Style());
            Assert.Same(same.Left[0].Segments[1], Target(content).Segment);
            content.UpdateLayout();
            Assert.Equal((first + 60, created), (shown.Drawings, content.Created));
            Assert.Same(arrangement, content.Panel.Arrangement);
        }
    });

    // Withdrawn and hidden ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void APlainTitleKeepsNoRoomForAVisual() => ManagementWindowTests.OnSta(() =>
    {
        foreach (OutputVisual visual in new[] { JsonOutput.Icon(OutputIcon.Cpu), JsonOutput.Progress(40), EqualToProgress(), JsonOutput.Sparkline([1, 2], OutputIcon.Disk) })
        {
            BarContent content = Content(Bar(visual));
            BarView plain = Bar(null);
            content.Apply(plain, Style());
            AssertPending(content);
            Assert.Same(plain.Left[0].Segments[1], Target(content).Segment);
            content.UpdateLayout();
            Assert.Equal((0, 0), (Target(content).Shown.MeasuredIcon, Target(content).Shown.MeasuredValue));
            Assert.Equal(Target(content).Natural.Label, Target(content).Natural.Full);
            AssertAsIfNew(content, plain, 1000);

            // All output withdrawn: only the placeholder is left.
            content.Apply(Bar(visual), Style());
            content.UpdateLayout();
            BarSegmentContent shown = Target(content).Shown;
            content.Apply(View([Widget("a.ps1")], right: [Widget("b.ps1")]), Style());
            Assert.All(content.Panel.Widgets.SelectMany(widget => widget.Segments), button => Assert.Empty(Leaves(button.Shown.Drawing)));
            content.UpdateLayout();
            Assert.Single(content.Panel.Find(Id("a.ps1"))!.Segments);
            Assert.DoesNotContain(content.Panel.Find(Id("a.ps1"))!.Segments, button => button.Shown == shown);
        }
    });

    // An element that gets no layout draws nothing old, and is right as soon as it gets one.
    [Fact]
    public void WhatIsHiddenIsClearedAtOnceAndRightWhenItIsShown() => ManagementWindowTests.OnSta(() =>
    {
        OutputVisual badge = EqualToProgress();
        foreach ((OutputVisual? from, OutputVisual? to) in new (OutputVisual?, OutputVisual?)[] { (JsonOutput.Progress(40), badge), (badge, JsonOutput.Progress(40)), (badge, null), (null, badge), (JsonOutput.Icon(OutputIcon.Cpu), JsonOutput.Sparkline([1, 2])) })
        {
            BarContent content = Content(Bar(from));
            content.Visibility = Visibility.Collapsed;
            content.Apply(Bar(to), Style());
            Assert.Empty(Leaves(Target(content).Shown.Drawing));
            Assert.Equal(default, Target(content).Shown.Shown);
            content.Visibility = Visibility.Visible;
            Layout(content, 1000);
            AssertAsIfNew(content, Bar(to), 1000);

            // Collapsed into the overflow control, for want of width.
            double width = Width(400);
            Layout(content, 60);
            Assert.Contains(Id("a.ps1"), content.Panel.Collapsed);
            content.Apply(Bar(from), Style());
            content.UpdateLayout();
            Assert.Empty(Leaves(Target(content).Shown.Drawing));
            content.Apply(Bar(to), Style());
            Layout(content, width);
            AssertAsIfNew(content, Bar(to), width);

            // A window that was never shown.
            var window = new BarWindow(_ => null);
            window.Apply(Bar(from), Style(), alwaysOnTop: false);
            Layout(window.Bar, 1000);
            window.Apply(Bar(to), Style(), alwaysOnTop: false);
            Assert.Empty(Leaves(Target(window.Bar).Shown.Drawing));
            window.Deactivate();
            ((IBarWindow)window).Close();
        }
    });

    [Fact]
    public void AChangedVisualKeepsTheBindingExact() => ManagementWindowTests.OnSta(() =>
    {
        BarView old = Bar(JsonOutput.Progress(40));
        BarContent content = Content(old);
        var inputs = new List<BarInput>();
        content.Input += inputs.Add;
        BarSegmentButton button = Target(content);
        button.Press();
        BarView next = Bar(EqualToProgress());
        content.Apply(next, Style());

        // Pressed before, and not yet laid out: still the pressed one. Then the new one, before and after the layout.
        button.Invoke();
        Assert.Same(old.Left[0].Segments[1], Assert.IsType<BarWidgetInput>(inputs[^1]).Segment);
        button.Press();
        button.Invoke();
        Assert.Same(next.Left[0].Segments[1], Assert.IsType<BarWidgetInput>(inputs[^1]).Segment);
        content.UpdateLayout();
        button.Press();
        button.Invoke();
        Assert.Same(next.Left[0].Segments[1], Assert.IsType<BarWidgetInput>(inputs[^1]).Segment);
        Assert.Equal(3, inputs.Count);
    });

    // Font and DPI ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ABadgeInAnotherFontIsMeasuredAndPlacedAnew() => ManagementWindowTests.OnSta(() =>
    {
        static FontFamily Fonts(string name) => new(name);
        Dictionary<string, FontFamily> families = [];
        FontFamily? Find(string name) => families.TryGetValue(name, out FontFamily? known) ? known : families[name] = Fonts(name);
        BarStyle In(string font) => Style(BarConfig.With(string.Empty) with { Appearance = new StatusBarAppearance { FontFamily = font } }) with { FontFamily = font };
        BarContent New(string font)
        {
            var content = new BarContent(Find);
            content.Apply(Bar(JsonOutput.Badge("WWiiii", OutputIcon.Cpu)), In(font));
            Layout(content, 1000);
            return content;
        }

        BarContent content = New("Segoe UI");
        double before = Target(content).Shown.MeasuredValue;
        content.Apply(Bar(JsonOutput.Badge("WWiiii", OutputIcon.Cpu)), In("Courier New"));
        Assert.Empty(Leaves(Target(content).Shown.Drawing));
        content.UpdateLayout();
        Assert.NotEqual(before, Target(content).Shown.MeasuredValue);
        Assert.Equal(Describe(New("Courier New")), Describe(content));
        content.Apply(Bar(JsonOutput.Badge("WWiiii", OutputIcon.Cpu)), In("Segoe UI"));
        content.UpdateLayout();
        Assert.Equal(before, Target(content).Shown.MeasuredValue);
        Assert.Equal(Describe(New("Segoe UI")), Describe(content));
    });

    private static void ChangeDpi(BarSegmentContent shown) =>
        typeof(BarSegmentContent).GetMethod("OnDpiChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(shown, [new DpiScale(1, 1), new DpiScale(1.5, 1.5)]);

    // A badge whose measured width depends on the DPI: as if the width so far had been measured with another one.
    [Theory]
    [InlineData(-4)]
    [InlineData(6)]
    public void ABadgeMeasuredAtAnotherDpiReachesTheLayoutOfTheBar(double difference) => ManagementWindowTests.OnSta(() =>
    {
        OutputVisual badge = JsonOutput.Badge("99+", OutputIcon.Cpu);
        BarContent content = Content(Bar(badge));
        BarSegmentContent shown = Target(content).Shown;
        FieldInfo value = typeof(BarSegmentContent).GetField("_value", BindingFlags.Instance | BindingFlags.NonPublic)!;
        double measured = (double)value.GetValue(shown)!;
        double full = Target(content).Natural.Full;
        value.SetValue(shown, measured + difference);
        shown.InvalidateMeasure();
        content.Panel.InvalidateMeasure();
        content.UpdateLayout();
        Assert.Equal(full + difference, Target(content).Natural.Full);

        ChangeDpi(shown);
        AssertPending(content);
        content.UpdateLayout();
        Assert.Equal((measured, full), (shown.MeasuredValue, Target(content).Natural.Full));
        AssertAsIfNew(content, Bar(badge), 1000);
    });

    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    [InlineData(2.25)]
    [InlineData(3)]
    public void AnotherDpiLeavesNoOldWidthBehind(double dpi) => ManagementWindowTests.OnSta(() =>
    {
        BarView view = View([.. Enumerable.Range(1, 12).Select(i => Widget($"p{i}.ps1", Segment(new string('i', i) + "We", visual: i % 4 == 0 ? null : i % 4 == 1 ? JsonOutput.Badge("9" + new string('i', i)) : JsonOutput.Progress(i, OutputIcon.Cpu))))]);
        BarContent content = Content(view, width: 2400);
        VisualTreeHelper.SetRootDpi(content, new DpiScale(dpi == 1.25 ? 2 : 1.25, dpi == 1.25 ? 2 : 1.25));
        Layout(content, 2400);
        VisualTreeHelper.SetRootDpi(content, new DpiScale(dpi, dpi));
        Assert.Equal(dpi, VisualTreeHelper.GetDpi(Button(content, "p1.ps1").Shown).PixelsPerDip);
        Layout(content, 2400);
        string Widths() => string.Join("\n", content.Panel.Widgets.Select(widget => widget.Segments[0]).Select(button => $"{button.Natural} {button.Shown.MeasuredLabel} {button.Shown.MeasuredIcon} {button.Shown.MeasuredValue} {button.Shown.Shown} {button.RenderSize} {button.Text.RenderSize}"));
        string after = Widths();

        // Measured once more, with nothing left to find.
        foreach (UIElement element in ManagementWindowTests.Descendants<UIElement>(content))
        {
            element.InvalidateMeasure();
        }

        content.UpdateLayout();
        Assert.Equal(Widths(), after);
        Assert.All(content.Panel.Widgets, widget => Assert.Equal(widget.Segments[0].Shown.Visual is not null, Leaves(widget.Segments[0].Shown.Drawing).Count > 0));
    });

    // Beside the same labels without visuals ------------------------------------------------------------------------------------------

    private static BarView Labels(int kind, bool decorated)
    {
        OutputVisual[] visuals = [JsonOutput.Icon(OutputIcon.Cpu), JsonOutput.Progress(50), JsonOutput.Badge("3", OutputIcon.Check), JsonOutput.Sparkline([1, 2])];
        int count = 0;
        BarSegment Title(string text, bool isDecorated = true) => Segment(text, visual: decorated && isDecorated ? visuals[count++ % visuals.Length] : null);
        string longest = new('W', BarPresenter.MaxLabelLength);
        return kind switch
        {
            // Ordinary, in all three groups.
            0 => View(
                [Widget("a.ps1", Title("CPU 24%")), Widget("b.ps1", Title("Memory"), Title("plain", false))],
                [Widget("c.ps1", Title("14:05"))],
                [Widget("d.ps1", Title("Mail")), Widget("e.ps1", Title("x"), Title("Battery 80%"))]),

            // Several long titles in one widget, and one that needs more than a widget gets, beside short decorated ones.
            1 => View(
                [Widget("a.ps1", Title("A label that is rather long"), Title("Another one, even longer than that"), Title("y")), Widget("b.ps1", Title("x"))],
                [Widget("c.ps1", Title(longest, false), Title("z"))],
                [Widget("d.ps1", Title(longest))]),

            // All of them too small to be trimmed, so that too little room collapses them.
            2 => View([Widget("a.ps1", Title("i")), Widget("b.ps1", Title("l", false)), Widget("c.ps1", Title("1"))], [Widget("d.ps1", Title("ii"))], [Widget("e.ps1", Title("x")), Widget("f.ps1", Title("i", false))]),

            // Just below the most one widget gets, so that its decorations reach it.
            _ => View([Widget("a.ps1", Title(new string('i', 100)), Title("ab"))], right: [Widget("b.ps1", Title(new string('n', 44))), Widget("c.ps1", Title("Short"))]),
        };
    }

    public static TheoryData<int, double, int, int> Comparisons { get; } = AllComparisons();

    private static TheoryData<int, double, int, int> AllComparisons()
    {
        var comparisons = new TheoryData<int, double, int, int>();
        foreach (double dpi in new[] { 1, 1.25, 1.5, 1.75, 2.25 })
        {
            for (int kind = 0; kind < 4; kind++)
            {
                comparisons.Add(kind, dpi, 10, 8);
            }

            comparisons.Add(0, dpi, StatusBarAppearance.MaxPadding, StatusBarAppearance.MaxSpacing);
            comparisons.Add(2, dpi, StatusBarAppearance.MaxPadding, 0);
        }

        return comparisons;
    }

    // Decorations never trim, narrow, hide or collapse what is whole, wider or shown without them: at fractional widths, at every
    // scaling, at the limit of one widget, and just above and below the widths at which something starts to fit.
    [Theory]
    [MemberData(nameof(Comparisons))]
    public void NoLabelIsWorseOffThanWithoutVisuals(int kind, double dpi, int padding, int spacing) => ManagementWindowTests.OnSta(() =>
    {
        BarStyle style = Style(BarConfig.With(string.Empty) with { Appearance = new StatusBarAppearance { HorizontalPadding = padding, WidgetSpacing = spacing } });
        BarContent plain = Content(Labels(kind, false), style, width: 3000);
        BarContent rich = Content(Labels(kind, true), style, width: 3000);
        foreach (BarContent content in new[] { plain, rich })
        {
            VisualTreeHelper.SetRootDpi(content, new DpiScale(dpi, dpi));
            content.Panel.InvalidateMeasure();
            Layout(content, 3000);
        }

        BarSegmentButton[] before = [.. plain.Panel.Widgets.SelectMany(widget => widget.Segments)];
        BarSegmentButton[] after = [.. rich.Panel.Widgets.SelectMany(widget => widget.Segments)];
        Assert.Equal(before.Select(button => button.Natural.Label), after.Select(button => button.Natural.Label));
        Assert.Equal(plain.Panel.Widgets.Select(widget => widget.Natural.Label), rich.Panel.Widgets.Select(widget => widget.Natural.Label));

        // With room for everything, everything is shown beside every label that is not limited by its widget.
        Assert.All(after.Where(button => kind is 0 or 2 && button.Shown.Visual is not null), button => Assert.True(button.Shown.Shown.Icon == button.Shown.Visual!.Icon is not null && button.Shown.Shown.Value == button.Shown.Visual.ToShortText().Length > 0));

        double chrome = Frame(rich.Panel.Host, rich).Right + padding + (plain.Panel.Widgets.Count() * spacing);
        double[] sums = [rich.Panel.Widgets.Sum(widget => widget.Natural.Label), rich.Panel.Widgets.Sum(widget => widget.Natural.Icon), rich.Panel.Widgets.Sum(widget => widget.Natural.Full)];
        double[] near = [-0.8, -0.51, -0.5, -0.3, -0.1, 0, 0.1, 0.4, 0.7];
        IEnumerable<double> widths = Enumerable.Range(0, 70).Select(i => 40 + (i * (chrome + sums[^1] - 30) / 70)).Concat(sums.SelectMany(sum => near.Select(difference => chrome + sum + difference)));
        int trimmed = 0;
        int decorated = 0;
        foreach (double width in widths)
        {
            Layout(plain, width);
            Layout(rich, width);
            Assert.Equal(plain.Panel.Collapsed, rich.Panel.Collapsed);
            AssertNoOverlap(rich);
            for (int i = 0; i < before.Length; i++)
            {
                string where = $"{before[i].Text.Text} at {width}: {after[i].RenderSize.Width} of {before[i].RenderSize.Width}, {after[i].Shown.Shown}";
                Assert.True(before[i].IsHitTestVisible == after[i].IsHitTestVisible, where);
                Assert.True(after[i].RenderSize.Width >= before[i].RenderSize.Width - 0.001, where);
                if (plain.Panel.Collapsed.Contains(plain.Panel.Widgets.Single(widget => widget.Segments.Contains(before[i])).Id) || before[i].RenderSize.Width <= 0)
                {
                    continue;
                }

                bool isTrimmed = IsTrimmed(after[i]);
                Assert.True(!isTrimmed || IsTrimmed(before[i]), where);
                Assert.False(isTrimmed && after[i].Shown.Shown != default, where);
                trimmed += isTrimmed ? 1 : 0;
                decorated += after[i].Shown.Shown != default ? 1 : 0;
            }
        }

        Assert.True(decorated > 0 && (trimmed > 0 || kind == 2), $"{decorated} {trimmed}");
    });

    // A title that is trimmed only because one widget gets no more keeps nobody else's decorations away, and has none itself.
    [Fact]
    public void ATitleTrimmedByTheLimitOfItsWidgetHasNoDecoration() => ManagementWindowTests.OnSta(() =>
    {
        BarContent content = Content(Labels(1, true), width: 3000);
        BarSegmentButton limited = Button(content, "d.ps1");
        Assert.True(IsTrimmed(limited));
        Assert.Equal(default, limited.Shown.Shown);
        Assert.Equal(StatusBarLayoutPolicy.MaxWidgetWidth, content.Panel.Find(Id("d.ps1"))!.RenderSize.Width, 0.5);
        Assert.NotEqual(default, Button(content, "b.ps1").Shown.Shown);
        Assert.Equal(Describe(Content(Labels(1, false), width: 3000)).Split('\n')[^1].Split(" text ")[1], Describe(content).Split('\n')[^1].Split(" text ")[1]);
    });
}
