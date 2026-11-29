using System.Collections.Immutable;
using TrayWisp.Core.StatusBar;
using Xunit;

namespace TrayWisp.Core.Tests.StatusBar;

public sealed class StatusBarGeometryTests
{
    private static StatusBarMonitor Monitor(string id, int left, int top, int width, int height, bool primary = false, int dpi = 96, string? device = null) =>
        new(id, device ?? @"\\.\" + id, id, new StatusBarRect(left, top, left + width, top + height), new StatusBarRect(left, top, left + width, top + height - 40), dpi, primary);

    [Theory]
    [InlineData(96, 36, 6)]
    [InlineData(120, 45, 8)]
    [InlineData(144, 54, 9)]
    [InlineData(168, 63, 11)]
    [InlineData(192, 72, 12)]
    public void UnitsAreConvertedOnceAndRoundedTheSameWay(int dpi, int height, int margin)
    {
        Assert.Equal(height, StatusBarGeometry.ToPixels(36, dpi));
        Assert.Equal(margin, StatusBarGeometry.ToPixels(6, dpi));
        var work = new StatusBarRect(0, 0, 3840, 2100);
        Assert.Equal(new StatusBarRect(margin, 2100 - margin - height, 3840 - margin, 2100 - margin), StatusBarGeometry.Place(work, dpi, StatusBarEdge.Bottom, 36, 6));
        Assert.Equal(new StatusBarRect(margin, margin, 3840 - margin, margin + height), StatusBarGeometry.Place(work, dpi, StatusBarEdge.Top, 36, 6));
    }

    // Exact rectangles of monitors left of, above and below the primary one, in portrait, with mixed scaling, and with the
    // taskbar at each edge.
    [Theory]
    [InlineData(-2560, -200, 0, 1200, 120, StatusBarEdge.Top, -2552, -192, -8, -147)]
    [InlineData(-2560, -200, 0, 1200, 120, StatusBarEdge.Bottom, -2552, 1147, -8, 1192)]
    [InlineData(0, -1440, 2560, 0, 144, StatusBarEdge.Bottom, 9, -63, 2551, -9)]
    [InlineData(-1080, -1920, 0, -40, 192, StatusBarEdge.Top, -1068, -1908, -12, -1836)]
    [InlineData(0, 48, 1920, 1080, 96, StatusBarEdge.Top, 6, 54, 1914, 90)]
    [InlineData(62, 0, 1920, 1080, 96, StatusBarEdge.Bottom, 68, 1038, 1914, 1074)]
    [InlineData(0, 0, 1858, 1080, 168, StatusBarEdge.Bottom, 11, 1006, 1847, 1069)]
    public void NegativeCoordinatesAndWorkAreasGiveExactRectangles(int left, int top, int right, int bottom, int dpi, StatusBarEdge edge, int x1, int y1, int x2, int y2) =>
        Assert.Equal(new StatusBarRect(x1, y1, x2, y2), StatusBarGeometry.Place(new StatusBarRect(left, top, right, bottom), dpi, edge, 36, 6));

    [Fact]
    public void ABarNeverLeavesItsWorkAreaOrHasANegativeSize()
    {
        foreach (int dpi in new[] { 96, 120, 144, 168, 192, 480, 960 })
        {
            foreach ((int width, int height) in new[] { (1, 1), (10, 30), (40, 36), (60, 45), (4000, 70), (90, 4000), (3840, 2160) })
            {
                foreach (StatusBarEdge edge in Enum.GetValues<StatusBarEdge>())
                {
                    foreach (int margin in new[] { 0, 6, 32 })
                    {
                        // A work area below the smallest bar (20 units, rounded up to pixels) has none; every other one has.
                        var work = new StatusBarRect(-100, -100, width - 100, height - 100);
                        int least = (int)Math.Ceiling(20 * dpi / 96.0);
                        StatusBarRect? placed = StatusBarGeometry.Place(work, dpi, edge, 80, margin);
                        Assert.Equal(width >= least && height >= least, placed is not null);
                        if (placed is not { } frame)
                        {
                            continue;
                        }

                        Assert.True(frame.Width >= least && frame.Height >= least, $"{work} {frame}");
                        Assert.True(work.Contains(frame), $"{work} {frame}");
                    }
                }
            }
        }
    }

    [Theory]
    [InlineData(96, 20)]
    [InlineData(120, 25)]
    [InlineData(144, 30)]
    [InlineData(192, 40)]
    [InlineData(100, 21)]
    [InlineData(98, 21)]
    [InlineData(48, 10)]
    public void TheSmallestBarHoldsTheHostControlAtEveryScale(int dpi, int least)
    {
        Assert.Equal(20, StatusBarGeometry.MinSize);
        foreach (StatusBarEdge edge in Enum.GetValues<StatusBarEdge>())
        {
            foreach (int margin in new[] { 0, 32 })
            {
                var exact = new StatusBarRect(-7, 5, least - 7, least + 5);
                Assert.Equal(exact, StatusBarGeometry.Place(exact, dpi, edge, 24, margin));
                Assert.Null(StatusBarGeometry.Place(exact with { Right = exact.Right - 1 }, dpi, edge, 24, margin));
                Assert.Null(StatusBarGeometry.Place(exact with { Bottom = exact.Bottom - 1 }, dpi, edge, 24, margin));
                Assert.Null(StatusBarGeometry.Place(new StatusBarRect(0, 0, 1, 1), dpi, edge, 24, margin));

                // Never less than the host control's own minimum inside a border of one unit.
                Assert.True(least * 96.0 / dpi >= StatusBarLayoutPolicy.MinHostSize + 2);
            }
        }
    }

    // The margin is given up before the bar.
    [Fact]
    public void AMarginThatLeavesTooLittleIsLeftOut()
    {
        Assert.Equal(new StatusBarRect(6, 100 - 36 - 6, 26, 94), StatusBarGeometry.Place(new StatusBarRect(0, 0, 32, 100), 96, StatusBarEdge.Bottom, 36, 6));
        Assert.Equal(new StatusBarRect(0, 64, 31, 100), StatusBarGeometry.Place(new StatusBarRect(0, 0, 31, 100), 96, StatusBarEdge.Bottom, 36, 6));
    }

    [Fact]
    public void NothingIsPlacedInAnEmptyAreaOrAtAnImplausibleDpi()
    {
        Assert.Null(StatusBarGeometry.Place(new StatusBarRect(0, 0, 0, 100), 96, StatusBarEdge.Top, 36, 6));
        Assert.Null(StatusBarGeometry.Place(new StatusBarRect(10, 10, 5, 5), 96, StatusBarEdge.Top, 36, 6));
        Assert.Null(StatusBarGeometry.Place(new StatusBarRect(0, 0, 100, 100), 0, StatusBarEdge.Top, 36, 6));
        Assert.Null(StatusBarGeometry.Place(new StatusBarRect(0, 0, 100, 100), 961, StatusBarEdge.Top, 36, 6));
        Assert.Equal(uint.MaxValue, (ulong)new StatusBarRect(int.MinValue, 0, int.MaxValue, 1).Width);
    }

    [Fact]
    public void TheInventoryHasADeterministicOrderWhateverTheReportedOne()
    {
        StatusBarMonitor[] monitors = [Monitor("C", 1920, 0, 100, 100), Monitor("A", 0, 0, 100, 100, primary: true), Monitor("D", 1920, -500, 100, 100), Monitor("B", -1920, 0, 100, 100)];
        foreach (IEnumerable<StatusBarMonitor> order in new[] { monitors, monitors.Reverse(), monitors.OrderBy(monitor => monitor.Id) })
        {
            Assert.Equal(["A", "B", "D", "C"], StatusBarMonitorInventory.Create(order).Monitors.Select(monitor => monitor.Id));
        }
    }

    [Fact]
    public void UnusableAndDuplicateReportsAreLeftOut()
    {
        StatusBarMonitorInventory inventory = StatusBarMonitorInventory.Create(
        [
            Monitor("A", 0, 0, 100, 100, primary: true),
            Monitor("A", 0, 0, 100, 100, primary: true),
            Monitor("E", 0, 0, 0, 100),
            Monitor("F", 0, 0, 100, 100, dpi: 0),
            Monitor("G g", 0, 0, 100, 100, device: "G"),
            Monitor("H", 0, 0, 100, 100, device: "h h"),
        ]);
        Assert.Equal("A", Assert.Single(inventory.Monitors).Id);
        Assert.Equal(0, inventory.Omitted);
    }

    [Fact]
    public void ThePrimaryMonitorIsFollowedAndNeverReplaced()
    {
        StatusBarMonitorInventory first = StatusBarMonitorInventory.Create([Monitor("A", 0, 0, 100, 100, primary: true), Monitor("B", 100, 0, 100, 100)]);
        StatusBarMonitorInventory second = StatusBarMonitorInventory.Create([Monitor("A", -100, 0, 100, 100), Monitor("B", 0, 0, 100, 100, primary: true)]);
        Assert.Equal("A", Assert.Single(StatusBarMonitorPolicy.Select(first, StatusBarMonitorSelection.Primary).Targets).Monitor.Id);
        Assert.Equal("B", Assert.Single(StatusBarMonitorPolicy.Select(second, StatusBarMonitorSelection.Primary).Targets).Monitor.Id);
        StatusBarSelectionResult none = StatusBarMonitorPolicy.Select(StatusBarMonitorInventory.Create([Monitor("A", 0, 0, 100, 100)]), StatusBarMonitorSelection.Primary);
        Assert.Empty(none.Targets);
        Assert.Equal(StatusBarSelectionProblem.NoMonitor, none.Problem);
        Assert.Equal(StatusBarSelectionProblem.NoMonitor, StatusBarMonitorPolicy.Select(StatusBarMonitorInventory.Empty, StatusBarMonitorSelection.All).Problem);
    }

    [Fact]
    public void ASelectedMonitorIsMatchedExactlyOrNotAtAll()
    {
        StatusBarMonitorInventory inventory = StatusBarMonitorInventory.Create([Monitor("A", 0, 0, 100, 100, primary: true), Monitor("B", 100, 0, 100, 100)]);
        StatusBarSelectionResult found = StatusBarMonitorPolicy.Select(inventory, StatusBarMonitorSelection.Selected("b"));
        Assert.Equal("B", Assert.Single(found.Targets).Monitor.Id);
        Assert.Equal(StatusBarSelectionProblem.None, found.Problem);

        // Not the primary one instead, and not one with a similar name.
        foreach (string id in new[] { "C", "BB", @"\\.\B" })
        {
            StatusBarSelectionResult missing = StatusBarMonitorPolicy.Select(inventory, StatusBarMonitorSelection.Selected(id));
            Assert.Empty(missing.Targets);
            Assert.Equal(StatusBarSelectionProblem.Unavailable, missing.Problem);
        }
    }

    [Fact]
    public void MonitorsWithOneIdentityAreNotGuessedButShownWhenAllAre()
    {
        StatusBarMonitorInventory inventory = StatusBarMonitorInventory.Create([Monitor("A", 0, 0, 100, 100, primary: true, device: "1"), Monitor("a", 100, 0, 100, 100, device: "2")]);
        StatusBarSelectionResult selected = StatusBarMonitorPolicy.Select(inventory, StatusBarMonitorSelection.Selected("A"));
        Assert.Empty(selected.Targets);
        Assert.Equal(StatusBarSelectionProblem.Ambiguous, selected.Problem);
        ImmutableArray<StatusBarTarget> all = StatusBarMonitorPolicy.Select(inventory, StatusBarMonitorSelection.All).Targets;
        Assert.Equal(2, all.Select(target => target.Key).Distinct().Count());
    }

    [Fact]
    public void BarsAndMonitorsAreBoundedInAFixedOrder()
    {
        StatusBarMonitor[] many = [.. Enumerable.Range(0, 40).Select(i => Monitor($"M{i:00}", i * 100, 0, 100, 100, primary: i == 0))];
        StatusBarMonitorInventory inventory = StatusBarMonitorInventory.Create(many);
        Assert.Equal(32, inventory.Monitors.Length);
        Assert.Equal(8, inventory.Omitted);
        StatusBarSelectionResult all = StatusBarMonitorPolicy.Select(inventory, StatusBarMonitorSelection.All);
        Assert.Equal(Enumerable.Range(0, 8).Select(i => $"M{i:00}"), all.Targets.Select(target => target.Monitor.Id));
        Assert.Equal(StatusBarSelectionProblem.Limited, all.Problem);
        Assert.Equal(32, all.Omitted);
        StatusBarSelectionResult eight = StatusBarMonitorPolicy.Select(StatusBarMonitorInventory.Create(many[..8]), StatusBarMonitorSelection.All);
        Assert.Equal(8, eight.Targets.Length);
        Assert.Equal(StatusBarSelectionProblem.None, eight.Problem);
    }

    [Fact]
    public void AWindowIsFullscreenOnlyWhereItCoversTheWholeMonitor()
    {
        var left = new StatusBarRect(-1920, 0, 0, 1080);
        var main = new StatusBarRect(0, 0, 2560, 1440);
        var window = new StatusBarForeground(main, IsVisible: true, IsFramedMaximized: false, IsShell: false, IsOwn: false);
        Assert.True(StatusBarFullscreenPolicy.Covers(window, main));
        Assert.False(StatusBarFullscreenPolicy.Covers(window, left));
        Assert.True(StatusBarFullscreenPolicy.Covers(window with { Bounds = new StatusBarRect(-8, -8, 2568, 1448) }, main));
        Assert.False(StatusBarFullscreenPolicy.Covers(window with { Bounds = main with { Bottom = 1400 } }, main));
        Assert.False(StatusBarFullscreenPolicy.Covers(window with { Bounds = main with { Left = 1 } }, main));

        // Spanning both.
        var spanning = window with { Bounds = new StatusBarRect(-1920, 0, 2560, 1440) };
        Assert.True(StatusBarFullscreenPolicy.Covers(spanning, main));
        Assert.True(StatusBarFullscreenPolicy.Covers(spanning, left));

        Assert.False(StatusBarFullscreenPolicy.Covers(window with { IsVisible = false }, main));
        Assert.False(StatusBarFullscreenPolicy.Covers(window with { IsFramedMaximized = true }, main));
        Assert.False(StatusBarFullscreenPolicy.Covers(window with { IsShell = true }, main));
        Assert.False(StatusBarFullscreenPolicy.Covers(window with { IsOwn = true }, main));
        Assert.False(StatusBarFullscreenPolicy.Covers(window with { Bounds = default }, default));
    }

    [Fact]
    public void NothingKnownAndTrayWispsOwnWindowsDecideNothing()
    {
        Assert.False(StatusBarFullscreenPolicy.IsConclusive(null));
        Assert.False(StatusBarFullscreenPolicy.IsConclusive(new StatusBarForeground(default, true, false, false, IsOwn: true)));
        Assert.True(StatusBarFullscreenPolicy.IsConclusive(new StatusBarForeground(default, true, false, true, IsOwn: false)));
    }
}
