using System.Collections.Immutable;
using TrayWisp.Core.StatusBar;
using Xunit;

namespace TrayWisp.Core.Tests.StatusBar;

public sealed class StatusBarLayoutPolicyTests
{
    private static StatusBarArrangement Arrange(double width, double[]? left = null, double[]? center = null, double[]? right = null, double host = 28, double overflow = 24, double spacing = 8) =>
        StatusBarLayoutPolicy.Arrange(new StatusBarLayoutRequest(width, host, overflow, spacing, [.. left ?? []], [.. center ?? []], [.. right ?? []]));

    private static void AssertSound(StatusBarArrangement arrangement, double width)
    {
        List<StatusBarSlot> shown = [.. new[] { arrangement.Host }.Concat(arrangement.Left).Concat(arrangement.Center).Concat(arrangement.Right).Append(arrangement.Overflow).Where(slot => slot.IsShown)];
        foreach (StatusBarSlot slot in shown)
        {
            Assert.True(slot.X >= -1e-6 && slot.End <= width + 1e-6, $"{slot} leaves the bar ({width}).");
        }

        for (int i = 1; i < shown.Count; i++)
        {
            Assert.True(shown[i].X >= shown[i - 1].End - 1e-6, $"{shown[i - 1]} and {shown[i]} overlap.");
        }

        foreach (StatusBarSlot slot in arrangement.Left.Concat(arrangement.Center).Concat(arrangement.Right))
        {
            Assert.True(slot.Width >= 0);
            Assert.True(slot.IsShown || slot == StatusBarSlot.Hidden);
        }
    }

    [Fact]
    public void AnEmptyLayoutShowsOnlyTheHostControl()
    {
        StatusBarArrangement arrangement = Arrange(1000);
        Assert.Equal(new StatusBarSlot(0, 28), arrangement.Host);
        Assert.False(arrangement.Overflow.IsShown);
        Assert.Equal(0, arrangement.Collapsed);
    }

    [Fact]
    public void EachGroupHasItsPlace()
    {
        Assert.Equal([new(36, 100), new(144, 50)], Arrange(1000, left: [100, 50]).Left);
        Assert.Equal([new(842, 100), new(950, 50)], Arrange(1000, right: [100, 50]).Right);
        Assert.Equal([new(421, 100), new(529, 50)], Arrange(1000, center: [100, 50]).Center);
    }

    [Fact]
    public void TheCenterGroupIsCenteredInTheBarNotBetweenItsNeighbours()
    {
        StatusBarArrangement arrangement = Arrange(1000, left: [300], center: [100], right: [40]);
        Assert.Equal(new StatusBarSlot(36, 300), Assert.Single(arrangement.Left));
        Assert.Equal(new StatusBarSlot(450, 100), Assert.Single(arrangement.Center));
        Assert.Equal(new StatusBarSlot(960, 40), Assert.Single(arrangement.Right));
    }

    [Fact]
    public void TheCenterGroupMovesJustFarEnoughForAWideNeighbour()
    {
        Assert.Equal(424 + 8, Assert.Single(Arrange(800, left: [350, 30], center: [100]).Center).X);
        Assert.Equal(800 - 360 - 8 - 100, Assert.Single(Arrange(800, center: [100], right: [360]).Center).X);
        AssertSound(Arrange(800, left: [350, 30], center: [100], right: [200]), 800);
    }

    [Fact]
    public void AWidgetNeverGetsMoreThanItsLimit()
    {
        StatusBarArrangement arrangement = Arrange(3000, left: [5000], center: [double.PositiveInfinity], right: [361]);
        Assert.Equal(360, arrangement.Left[0].Width);
        Assert.Equal(360, arrangement.Center[0].Width);
        Assert.Equal(360, arrangement.Right[0].Width);
        AssertSound(arrangement, 3000);
    }

    [Fact]
    public void TheWidestWidgetsAreTrimmedFirstAndEvenly()
    {
        // 28 + 3 x 8 leave 248 for 300 + 60 + 200: the 60 stays, the others share the rest.
        StatusBarArrangement arrangement = Arrange(300, left: [300], center: [60], right: [200]);
        Assert.Equal(94, arrangement.Left[0].Width, 6);
        Assert.Equal(60, arrangement.Center[0].Width, 6);
        Assert.Equal(94, arrangement.Right[0].Width, 6);
        Assert.Equal(0, arrangement.Collapsed);
        AssertSound(arrangement, 300);
    }

    [Fact]
    public void WhatDoesNotFitIsCollapsedInAFixedOrder()
    {
        // 28 + (24 + 8) + n x (8 + 48): four widgets need 284 with the overflow control.
        double[] two = [100, 100];
        StatusBarArrangement all = Arrange(28 + (6 * 56), two, two, two);
        Assert.Equal(0, all.Collapsed);
        Assert.False(all.Overflow.IsShown);

        StatusBarArrangement first = Arrange(28 + (6 * 56) - 1, two, two, two);
        Assert.Equal([true, true], first.Left.Select(slot => slot.IsShown));
        Assert.Equal([true, false], first.Center.Select(slot => slot.IsShown));
        Assert.Equal([true, true], first.Right.Select(slot => slot.IsShown));
        Assert.True(first.Overflow.IsShown);
        Assert.Equal(28 + (6 * 56) - 1 - 24, first.Overflow.X);

        StatusBarArrangement second = Arrange(28 + 32 + (3 * 56), two, two, two);
        Assert.Equal([true, false], second.Left.Select(slot => slot.IsShown));
        Assert.Equal([false, false], second.Center.Select(slot => slot.IsShown));
        Assert.Equal([true, true], second.Right.Select(slot => slot.IsShown));

        // The right group keeps its end (the clock, typically) longest.
        StatusBarArrangement last = Arrange(28 + 32 + 56, two, two, two);
        Assert.Equal([false, false], last.Left.Select(slot => slot.IsShown));
        Assert.Equal([false, true], last.Right.Select(slot => slot.IsShown));
        Assert.Equal(5, last.Collapsed);
        foreach (StatusBarArrangement arrangement in new[] { all, first, second, last })
        {
            AssertSound(arrangement, 28 + (6 * 56));
        }
    }

    // Whole, then shrunk to its smallest usable size; below that, nothing is shown rather than a sliver of it.
    [Fact]
    public void TheHostControlSurvivesEveryWidthThatCanHoldIt()
    {
        double[] many = [.. Enumerable.Repeat(120d, 20)];
        for (double width = 0; width < 700; width += 0.5)
        {
            StatusBarArrangement arrangement = Arrange(width, many, many, many);
            Assert.Equal(width < StatusBarLayoutPolicy.MinHostSize ? StatusBarSlot.Hidden : new StatusBarSlot(0, Math.Min(28, width)), arrangement.Host);
            AssertSound(arrangement, width);
            Assert.Equal(60, arrangement.Collapsed + arrangement.Left.Concat(arrangement.Center).Concat(arrangement.Right).Count(slot => slot.IsShown));
        }
    }

    // Nothing is shown without TrayWisp's own control, however small it is.
    [Theory]
    [InlineData(15.9, 100)]
    [InlineData(0, 100)]
    [InlineData(500, 15.9)]
    [InlineData(500, 0)]
    [InlineData(500, double.NaN)]
    [InlineData(double.NaN, 100)]
    public void ATooNarrowOrTooLowBarShowsNothingAndCollapsesEverything(double width, double height)
    {
        StatusBarArrangement arrangement = StatusBarLayoutPolicy.Arrange(new StatusBarLayoutRequest(width, 28, 24, 8, [5, 100], [5], [100]) { Height = height, Padding = 4 });
        Assert.Equal(4, arrangement.Collapsed);
        Assert.All(arrangement.Left.Concat(arrangement.Center).Concat(arrangement.Right).Append(arrangement.Host).Append(arrangement.Overflow), slot => Assert.Equal(StatusBarSlot.Hidden, slot));
        Assert.Equal((2, 1, 1), (arrangement.Left.Length, arrangement.Center.Length, arrangement.Right.Length));
    }

    [Theory]
    [InlineData(1000, 32, 32)]
    [InlineData(92, 32, 32)]
    [InlineData(60, 32, 16)]
    [InlineData(40, 32, 6)]
    [InlineData(30, 32, 1)]
    [InlineData(28, 32, 0)]
    [InlineData(20, 32, 0)]
    [InlineData(20, 0, 0)]
    [InlineData(0, 32, 0)]
    [InlineData(double.NaN, 32, 0)]
    [InlineData(100, double.NaN, 0)]
    public void ThePaddingYieldsToTheHostControl(double width, double padding, double expected) =>
        Assert.Equal(expected, StatusBarLayoutPolicy.Padding(width, padding, 28));

    [Fact]
    public void ThePaddingIsKeptAtBothEndsAndMovesEverything()
    {
        StatusBarArrangement arrangement = StatusBarLayoutPolicy.Arrange(new StatusBarLayoutRequest(1000, 28, 24, 8, [100], [100], [100]) { Padding = 10, Height = 36 });
        Assert.Equal(new StatusBarSlot(10, 28), arrangement.Host);
        Assert.Equal(new StatusBarSlot(46, 100), arrangement.Left[0]);
        Assert.Equal(new StatusBarSlot(450, 100), arrangement.Center[0]);
        Assert.Equal(new StatusBarSlot(890, 100), arrangement.Right[0]);
        StatusBarArrangement narrow = StatusBarLayoutPolicy.Arrange(new StatusBarLayoutRequest(120, 28, 24, 8, [100], [100], [100]) { Padding = 10 });
        Assert.Equal(new StatusBarSlot(86, 24), narrow.Overflow);
        Assert.Equal(3, narrow.Collapsed);
        foreach (double padding in new double[] { 0, 5, 32 })
        {
            for (double width = 0; width < 300; width += 0.25)
            {
                AssertSound(StatusBarLayoutPolicy.Arrange(new StatusBarLayoutRequest(width, 28, 24, 8, [100, 30], [100], [9, 100]) { Padding = padding }), width);
            }
        }
    }

    [Fact]
    public void RandomLayoutsAreSoundAndDeterministic()
    {
        var random = new Random(4711);
        for (int i = 0; i < 5000; i++)
        {
            double[] Widths() => [.. Enumerable.Range(0, random.Next(0, 22)).Select(_ => random.Next(0, 10) switch
            {
                0 => 0,
                1 => random.NextDouble() * 5,
                2 => 1000 + random.Next(10_000),
                _ => random.NextDouble() * 300,
            })];
            double[] left = Widths();
            double[] center = Widths();
            double[] right = Widths();
            double width = random.NextDouble() * 4000;
            double spacing = random.Next(0, 33);
            StatusBarArrangement arrangement = Arrange(width, left, center, right, spacing: spacing);
            AssertSound(arrangement, width);
            StatusBarArrangement again = Arrange(width, left, center, right, spacing: spacing);
            Assert.Equal(arrangement.Left, again.Left);
            Assert.Equal(arrangement.Center, again.Center);
            Assert.Equal(arrangement.Right, again.Right);
            Assert.Equal(arrangement.Overflow, again.Overflow);
        }
    }

    [Fact]
    public void MeaninglessMeasurementsAreHarmless()
    {
        foreach (double value in new[] { double.NaN, double.NegativeInfinity, -5, 0 })
        {
            AssertSound(Arrange(500, left: [value], center: [value], right: [value]), 500);
            AssertSound(Arrange(value, left: [50]), 0);
            AssertSound(Arrange(500, left: [50], host: value, overflow: value, spacing: value), 500);
        }

        // A widget is never an invisible one that still takes input.
        Assert.True(Arrange(500, left: [0]).Left[0].IsShown);
    }

    [Fact]
    public void SegmentsAreTrimmedThenHiddenFromTheEnd()
    {
        Assert.Empty(StatusBarLayoutPolicy.Distribute([], 2, 100));
        Assert.Equal([40, 30], StatusBarLayoutPolicy.Distribute([40, 30], 2, 72));
        Assert.Equal([39, 30], StatusBarLayoutPolicy.Distribute([40, 30], 2, 71));
        Assert.Equal([20, 20], StatusBarLayoutPolicy.Distribute([40, 30], 2, 42));
        Assert.Equal([40, 0], StatusBarLayoutPolicy.Distribute([40, 30], 2, 41));
        Assert.Equal([10, 0], StatusBarLayoutPolicy.Distribute([40, 30], 2, 10));
        Assert.Equal([0, 0], StatusBarLayoutPolicy.Distribute([40, 30], 2, 0));
        ImmutableArray<double> many = StatusBarLayoutPolicy.Distribute([.. Enumerable.Repeat(100d, 16)], 2, 360);
        Assert.True(many.Sum() + (2 * 15) <= 360 + 1e-6);
        Assert.All(many, width => Assert.True(width >= 20));
    }
}
