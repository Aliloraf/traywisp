using System.Collections.Immutable;
using TrayWisp.Core.StatusBar;
using Xunit;

namespace TrayWisp.Core.Tests.StatusBar;

// Decorations get only what the labels leave.
public sealed class StatusBarDecorationPolicyTests
{
    [Theory]
    [InlineData(100, 36, 50, 19, 31, true, true)]
    [InlineData(99, 36, 50, 19, 31, true, false)]
    [InlineData(69, 36, 50, 19, 31, true, false)]
    [InlineData(68, 36, 50, 19, 31, false, false)]
    [InlineData(50, 36, 50, 19, 31, false, false)]
    [InlineData(10, 36, 50, 19, 31, false, false)]
    [InlineData(0, 36, 50, 19, 31, false, false)]
    [InlineData(81, 36, 50, 0, 31, false, true)]
    [InlineData(80, 36, 50, 0, 31, false, false)]
    [InlineData(69, 36, 50, 19, 0, true, false)]
    [InlineData(1000, 36, 50, 0, 0, false, false)]
    [InlineData(1000, 14, 50, 19, 31, true, true)]
    [InlineData(1000, 13.9, 50, 19, 31, false, false)]
    [InlineData(1000, 0, 50, 19, 31, false, false)]
    [InlineData(double.PositiveInfinity, double.PositiveInfinity, 50, 19, 31, true, true)]
    [InlineData(double.NaN, 36, 50, 19, 31, false, false)]
    [InlineData(1000, double.NaN, 50, 19, 31, false, false)]
    public void ASegmentGivesUpItsValueThenItsIcon(double width, double height, double label, double icon, double value, bool showsIcon, bool showsValue) =>
        Assert.Equal(new StatusBarDecorations(showsIcon, showsValue), StatusBarDecorationPolicy.Fit(width, height, label, icon, value));

    private static ImmutableArray<StatusBarNaturalWidths> Natural(params (double Label, double Icon, double Full)[] widths) =>
        [.. widths.Select(item => new StatusBarNaturalWidths(item.Label, item.Icon, item.Full))];

    [Fact]
    public void NeighboursGetIconsFirstAndThenValuesInOrder()
    {
        ImmutableArray<StatusBarNaturalWidths> natural = Natural((50, 70, 110), (40, 40, 90), (30, 50, 50));
        Assert.Equal([110, 90, 50], StatusBarDecorationPolicy.Widths(natural, 250));
        Assert.Equal([110, 40, 50], StatusBarDecorationPolicy.Widths(natural, 249));
        Assert.Equal([110, 40, 50], StatusBarDecorationPolicy.Widths(natural, 200));
        Assert.Equal([70, 40, 50], StatusBarDecorationPolicy.Widths(natural, 199));
        Assert.Equal([70, 40, 50], StatusBarDecorationPolicy.Widths(natural, 160));
        Assert.Equal([70, 40, 30], StatusBarDecorationPolicy.Widths(natural, 159));
        Assert.Equal([70, 40, 30], StatusBarDecorationPolicy.Widths(natural, 140));
        Assert.Equal([50, 40, 30], StatusBarDecorationPolicy.Widths(natural, 139));

        // Labels that do not fit are left to the layout as they are.
        Assert.Equal([50, 40, 30], StatusBarDecorationPolicy.Widths(natural, 60));
        Assert.Equal([50, 40, 30], StatusBarDecorationPolicy.Widths(natural, 0));
        Assert.Equal([50, 40, 30], StatusBarDecorationPolicy.Widths(natural, -10));
        Assert.Empty(StatusBarDecorationPolicy.Widths([], 100));
    }

    [Fact]
    public void ANeighbourWhoseDecorationDoesNotFitLeavesTheRoomToTheNext()
    {
        Assert.Equal([50, 60], StatusBarDecorationPolicy.Widths(Natural((50, 90, 95), (30, 30, 60)), 118));
        Assert.Equal([90, 30], StatusBarDecorationPolicy.Widths(Natural((50, 90, 95), (30, 30, 60)), 120));
        Assert.Equal([95, 30], StatusBarDecorationPolicy.Widths(Natural((50, 90, 95), (30, 30, 60)), 125));
    }

    // Whatever the widths are, no decoration takes anything from a label.
    [Fact]
    public void LabelsNeverLoseAnything()
    {
        var random = new Random(9);
        for (int i = 0; i < 5000; i++)
        {
            ImmutableArray<StatusBarNaturalWidths> natural = [.. Enumerable.Range(0, random.Next(1, 8)).Select(_ =>
            {
                double label = random.Next(10, 200);
                double icon = label + (random.Next(2) * 19);
                return new StatusBarNaturalWidths(label, icon, icon + (random.Next(2) * random.Next(20, 80)));
            })];
            double available = random.Next(0, 1200);
            ImmutableArray<double> widths = StatusBarDecorationPolicy.Widths(natural, available);
            Assert.Equal(natural.Length, widths.Length);
            for (int j = 0; j < widths.Length; j++)
            {
                Assert.Contains(widths[j], new[] { natural[j].Label, natural[j].Icon, natural[j].Full });
            }

            bool decorated = !widths.SequenceEqual(natural.Select(item => item.Label));
            Assert.True(!decorated || widths.Sum() <= available + 0.5);

            // The widths that result from the layout are those of labels alone, when there is no room for decorations.
            if (natural.Sum(item => item.Label) > available)
            {
                Assert.Equal(
                    StatusBarLayoutPolicy.Distribute([.. natural.Select(item => item.Label)], 0, available),
                    StatusBarLayoutPolicy.Distribute(widths, 0, available));
            }
        }
    }

    // As a bar does it: natural widths, decorated where there is room, then laid out.
    private static StatusBarArrangement Arrange(ImmutableArray<StatusBarNaturalWidths>[] groups, double width, double padding, double spacing, bool decorated)
    {
        const double Host = 28;
        ImmutableArray<StatusBarNaturalWidths> all = [.. groups.SelectMany(group => group)];
        double available = width - Host - (2 * StatusBarLayoutPolicy.Padding(width, padding, Host)) - (all.Length * spacing);
        ImmutableArray<double> widths = decorated ? StatusBarDecorationPolicy.Widths(all, available) : [.. all.Select(item => item.Label)];
        return StatusBarLayoutPolicy.Arrange(
            new StatusBarLayoutRequest(width, Host, 24, spacing, widths[..groups[0].Length], widths[groups[0].Length..^groups[2].Length], widths[^groups[2].Length..]) { Padding = padding, Height = 36 });
    }

    private static double[] Slots(StatusBarArrangement arrangement) => [.. arrangement.Left.Concat(arrangement.Center).Concat(arrangement.Right).Select(slot => slot.Width)];

    private static void AssertNoLabelIsWorse(ImmutableArray<StatusBarNaturalWidths>[] groups, double width, double padding, double spacing)
    {
        StatusBarArrangement plain = Arrange(groups, width, padding, spacing, decorated: false);
        StatusBarArrangement rich = Arrange(groups, width, padding, spacing, decorated: true);
        Assert.Equal(plain.Collapsed, rich.Collapsed);
        Assert.Equal((plain.Host, plain.Overflow), (rich.Host, rich.Overflow));
        foreach ((double before, double after) in Slots(plain).Zip(Slots(rich)))
        {
            Assert.True(after >= before - 1e-6 && after > 0 == before > 0, $"{after} instead of {before} at {width}");
        }
    }

    private static ImmutableArray<StatusBarNaturalWidths>[] Groups(Random random, bool isSmall)
    {
        ImmutableArray<StatusBarNaturalWidths> Group() => [.. Enumerable.Range(0, random.Next(0, 4)).Select(_ =>
        {
            // Also widgets at the most one can get, and none of them larger than the least.
            double label = isSmall ? random.Next(9, 16) : random.Next(4) == 0 ? random.Next(330, 420) : random.Next(10, 200);
            double icon = label + (random.Next(2) * 19);
            double full = icon + (isSmall ? 0 : random.Next(2) * random.Next(19, 80));
            return new StatusBarNaturalWidths(Cap(label), Cap(icon), Cap(full));
        })];
        static double Cap(double width) => Math.Min(StatusBarLayoutPolicy.MaxWidgetWidth, width);
        return [Group(), Group(), Group()];
    }

    // Below, at and above every width that matters, in steps finer than a device pixel: a decoration takes nothing from a label,
    // and it neither hides nor collapses anything.
    [Theory]
    [InlineData(false, 10, 8)]
    [InlineData(true, 10, 8)]
    [InlineData(false, 32, 32)]
    [InlineData(true, 32, 32)]
    [InlineData(false, 0, 0)]
    [InlineData(true, 0, 0)]
    public void NoLabelIsWorseOffThanWithoutDecorations(bool isSmall, double padding, double spacing)
    {
        var random = new Random(31);
        for (int i = 0; i < 150; i++)
        {
            ImmutableArray<StatusBarNaturalWidths>[] groups = Groups(random, isSmall);
            ImmutableArray<StatusBarNaturalWidths> all = [.. groups.SelectMany(group => group)];
            double chrome = 28 + (2 * padding) + (all.Length * spacing);
            foreach (double sum in new[] { all.Sum(item => item.Label), all.Sum(item => item.Icon), all.Sum(item => item.Full), all.Sum(item => item.Label) + 19 })
            {
                foreach (double difference in new[] { -30, -1, -0.51, -0.5, -0.49, -0.3, -0.1, -0.01, 0, 0.01, 0.2, 0.5, 1, 19 })
                {
                    AssertNoLabelIsWorse(groups, Math.Max(0, chrome + sum + difference), padding, spacing);
                }
            }

            foreach (double factor in new[] { 1, 1.25, 1.5, 1.75, 2.25, 3 })
            {
                AssertNoLabelIsWorse(groups, random.Next(0, 4000) / factor, padding, spacing);
            }
        }
    }

    // Two small widgets that cannot be trimmed: half a unit too little for both decorations collapses nothing.
    [Fact]
    public void ADecorationThatDoesNotQuiteFitCollapsesNothing()
    {
        ImmutableArray<StatusBarNaturalWidths>[] groups = [Natural((12, 31, 31)), [], Natural((13, 32, 32))];
        foreach (double missing in new[] { 0, 0.1, 0.25, 0.5 })
        {
            StatusBarArrangement arrangement = Arrange(groups, 28 + 31 + 32 - missing, 0, 0, decorated: true);
            Assert.Equal(0, arrangement.Collapsed);
            Assert.Equal(31, arrangement.Left[0].Width);
            Assert.Equal(32 - missing, arrangement.Right[0].Width, 1e-9);
        }

        Assert.Equal((31, 13), (Arrange(groups, 28 + 31 + 32 - 0.6, 0, 0, decorated: true).Left[0].Width, Arrange(groups, 28 + 31 + 32 - 0.6, 0, 0, decorated: true).Right[0].Width));
    }

    // What rounding to device pixels takes is taken from the decoration that gets less, and never from a neighbour.
    [Fact]
    public void WhatIsMissingIsTheDecorationsOwnLoss()
    {
        Assert.Equal([200, 69.75], StatusBarDecorationPolicy.Widths(Natural((200, 200, 200), (50, 70, 70)), 269.75));
        Assert.Equal([69.75, 200], StatusBarDecorationPolicy.Widths(Natural((50, 70, 70), (200, 200, 200)), 269.75));
        Assert.Equal([200, 69.5], StatusBarDecorationPolicy.Widths(Natural((200, 200, 200), (50, 70, 70)), 269.5));
        Assert.Equal([200, 50], StatusBarDecorationPolicy.Widths(Natural((200, 200, 200), (50, 70, 70)), 269.49));
        Assert.Equal([70, 109.6], StatusBarDecorationPolicy.Widths(Natural((50, 70, 70), (50, 70, 110)), 179.6));
        Assert.Equal([200, 50], StatusBarDecorationPolicy.Widths(Natural((200, 200, 200), (50, 70, 70)), 250));
        Assert.Equal([200, 50], StatusBarDecorationPolicy.Widths(Natural((200, 200, 200), (50, 50.3, 50.3)), 250));
        Assert.Equal([200, 50], StatusBarDecorationPolicy.Widths(Natural((200, 200, 200), (50, 50.1, 50.1)), 249.7));
    }

    [Fact]
    public void TheWidthsNeverAddUpToMoreThanThereIs()
    {
        var random = new Random(10);
        for (int i = 0; i < 5000; i++)
        {
            ImmutableArray<StatusBarNaturalWidths> natural = [.. Groups(random, i % 2 == 0).SelectMany(group => group)];
            double available = natural.Sum(item => item.Full) + ((random.NextDouble() - 0.8) * 100);
            ImmutableArray<double> widths = StatusBarDecorationPolicy.Widths(natural, available);
            Assert.All(widths.Zip(natural), pair => Assert.InRange(pair.First, pair.Second.Label, pair.Second.Full));
            Assert.True(widths.SequenceEqual(natural.Select(item => item.Label)) || widths.Sum() <= available + 1e-9, $"{widths.Sum()} of {available}");
        }
    }

    // A widget whose labels alone need more than one widget gets is trimmed whether or not anything is decorated; another one is
    // decorated all the same, because it takes nothing from it.
    [Fact]
    public void ALabelTrimmedByTheLimitOfOneWidgetIsNotTrimmedByDecorations()
    {
        double most = StatusBarLayoutPolicy.MaxWidgetWidth;
        ImmutableArray<StatusBarNaturalWidths>[] groups = [Natural((most, most, most)), Natural((50, 69, 114)), []];
        StatusBarArrangement rich = Arrange(groups, 1000, 10, 8, decorated: true);
        Assert.Equal((most, 114), (rich.Left[0].Width, rich.Center[0].Width));
        AssertNoLabelIsWorse(groups, 1000, 10, 8);

        // Inside of it, nothing is decorated: its labels leave no room, and are trimmed as they always are.
        ImmutableArray<StatusBarNaturalWidths> titles = Natural((250, 269, 314), (200, 200, 245), (20, 39, 39));
        ImmutableArray<double> widths = StatusBarDecorationPolicy.Widths(titles, most - 4);
        Assert.Equal([250, 200, 20], widths);
        Assert.Equal([168, 168, 20], StatusBarLayoutPolicy.Distribute(widths, 2, most));
    }
}
