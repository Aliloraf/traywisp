using System.Collections.Immutable;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.StatusBar;
using Xunit;

namespace TrayWisp.Core.Tests.StatusBar;

public sealed class StatusBarConfigurationTests
{
    private static PluginId Id(string value) => PluginId.Create(value);

    private static StatusBarConfiguration Look(Func<StatusBarAppearance, StatusBarAppearance> change) =>
        StatusBarConfiguration.Default with { Appearance = change(StatusBarAppearance.Default) };

    [Fact]
    public void TheDefaultIsDisabledValidAndEmpty()
    {
        StatusBarConfiguration value = StatusBarConfiguration.Default;
        Assert.False(value.IsEnabled);
        Assert.Empty(value.Validate());
        Assert.Equal(0, value.Layout.Count);
        Assert.Equal(StatusBarEdge.Bottom, value.Edge);
        Assert.Equal(StatusBarMonitorSelection.Primary, value.Monitors);
        Assert.Equal(value, new StatusBarConfiguration());
        Assert.NotEqual(value, value with { IsEnabled = true });
    }

    public static TheoryData<string, int, bool> Numbers { get; } = new()
    {
        { "font", 10, true }, { "font", 24, true }, { "font", 9, false }, { "font", 25, false },
        { "height", 24, true }, { "height", 80, true }, { "height", 23, false }, { "height", 81, false },
        { "padding", 0, true }, { "padding", 32, true }, { "padding", -1, false }, { "padding", 33, false },
        { "spacing", 0, true }, { "spacing", 32, true }, { "spacing", -1, false }, { "spacing", 33, false },
        { "radius", 0, true }, { "radius", 18, true }, { "radius", -1, false }, { "radius", 21, false },
        { "margin", 0, true }, { "margin", 32, true }, { "margin", -1, false }, { "margin", 33, false },
        { "opacity", 50, true }, { "opacity", 100, true }, { "opacity", 49, false }, { "opacity", 101, false },
        { "height", int.MinValue, false }, { "opacity", int.MaxValue, false },
    };

    [Theory]
    [MemberData(nameof(Numbers))]
    public void NumbersAreAcceptedUpToTheirExactLimits(string what, int value, bool accepted)
    {
        StatusBarConfiguration configuration = Look(look => what switch
        {
            // A font that fits every height, and a height that fits every font, so that only the range decides.
            "font" => look with { FontSize = value, Height = 80 },
            "height" => look with { Height = value, FontSize = 10, CornerRadius = 8 },
            "padding" => look with { HorizontalPadding = value },
            "spacing" => look with { WidgetSpacing = value },
            "radius" => look with { CornerRadius = value },
            "margin" => look with { Margin = value },
            _ => look with { BackgroundOpacityPercent = value },
        });
        Assert.Equal(accepted, configuration.Validate().IsEmpty);
    }

    [Fact]
    public void SettingsThatContradictEachOtherAreRejected()
    {
        Assert.Empty(Look(look => look with { FontSize = 17, Height = 24 }).Validate());
        Assert.Equal(StatusBarSetting.FontSize, Assert.Single(Look(look => look with { FontSize = 18, Height = 24 }).Validate()).Setting);
        Assert.Empty(Look(look => look with { CornerRadius = 18, Height = 36 }).Validate());
        Assert.Equal(StatusBarSetting.CornerRadius, Assert.Single(Look(look => look with { CornerRadius = 19, Height = 36 }).Validate()).Setting);
    }

    [Fact]
    public void ColoursAreSetTogetherAndReadable()
    {
        var black = new OutputColor(0, 0, 0);
        var white = new OutputColor(255, 255, 255);
        Assert.Empty(Look(look => look with { Background = black, Foreground = white }).Validate());
        Assert.Equal(StatusBarSetting.Colors, Assert.Single(Look(look => look with { Background = black }).Validate()).Setting);
        Assert.Equal(StatusBarSetting.Colors, Assert.Single(Look(look => look with { Foreground = white }).Validate()).Setting);
        Assert.Equal(StatusBarSetting.Colors, Assert.Single(Look(look => look with { Background = black, Foreground = new OutputColor(20, 20, 20) }).Validate()).Setting);
        Assert.Equal(21, StatusBarContrast.Ratio(black, white), 3);
        Assert.Equal(StatusBarContrast.Ratio(white, black), StatusBarContrast.Ratio(black, white));
        Assert.True(StatusBarContrast.IsDark(black));
        Assert.False(StatusBarContrast.IsDark(white));
    }

    // The nominal contrast of ordinary text: 4.5:1. #767676 on white has just enough, #777777 just not.
    [Fact]
    public void OrdinaryTextNeedsAContrastOfFourAndAHalf()
    {
        var white = new OutputColor(255, 255, 255);
        Assert.Equal(4.5, StatusBarContrast.MinimumRatio);
        Assert.InRange(StatusBarContrast.Ratio(new OutputColor(0x76, 0x76, 0x76), white), 4.5, 4.6);
        Assert.InRange(StatusBarContrast.Ratio(new OutputColor(0x77, 0x77, 0x77), white), 4.4, 4.4999);
        Assert.Empty(Look(look => look with { Background = white, Foreground = new OutputColor(0x76, 0x76, 0x76) }).Validate());
        foreach (byte grey in new byte[] { 0x77, 0x80, 0x94 })
        {
            StatusBarProblem problem = Assert.Single(Look(look => look with { Background = white, Foreground = new OutputColor(grey, grey, grey) }).Validate());
            Assert.Equal(StatusBarSetting.Colors, problem.Setting);
            Assert.Contains("4.5:1", problem.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("#20232A", true)]
    [InlineData("#abcdef", true)]
    [InlineData("#FFF", false)]
    [InlineData("red", false)]
    [InlineData("#20232A80", false)]
    [InlineData(" #20232A", false)]
    [InlineData("#20232G", false)]
    [InlineData("#+2023A", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ColoursAreWrittenInOneWay(string? text, bool accepted) => Assert.Equal(accepted, StatusBarContrast.TryParse(text, out _));

    [Theory]
    [InlineData("Segoe UI", true)]
    [InlineData("Cascadia Mono PL-Light", true)]
    [InlineData("\uFF2D\uFF33 \u30B4\u30B7\u30C3\u30AF", true)]
    [InlineData("", false)]
    [InlineData(" Segoe UI", false)]
    [InlineData("Segoe UI ", false)]
    [InlineData("Segoe UI, Arial", false)]
    [InlineData("./#Evil", false)]
    [InlineData("file:///C:/x.ttf#Evil", false)]
    [InlineData("\\\\server\\share\\#Evil", false)]
    [InlineData("pack://application", false)]
    [InlineData("Segoe\u00A0UI", false)]
    [InlineData("Segoe\u202EUI", false)]
    [InlineData("Segoe\u200BUI", false)]
    [InlineData("Segoe\tUI", false)]
    [InlineData("{Binding}", false)]
    public void AFontIsAPlainFamilyName(string name, bool accepted)
    {
        Assert.Equal(accepted, StatusBarAppearance.IsValidFontFamily(name));
        Assert.Equal(accepted, Look(look => look with { FontFamily = name }).Validate().IsEmpty);
    }

    [Fact]
    public void AFontNameIsBoundedAndWellFormed()
    {
        Assert.True(StatusBarAppearance.IsValidFontFamily(new string('a', 64)));
        Assert.False(StatusBarAppearance.IsValidFontFamily(new string('a', 65)));
        Assert.False(StatusBarAppearance.IsValidFontFamily("a" + (char)0xD800));
        Assert.False(StatusBarAppearance.IsValidFontFamily(null));
    }

    [Fact]
    public void MonitorSelectionsAreConsistentAndBounded()
    {
        StatusBarConfiguration With(StatusBarMonitorSelection selection) => StatusBarConfiguration.Default with { Monitors = selection };
        Assert.Empty(With(StatusBarMonitorSelection.All).Validate());
        Assert.Empty(With(StatusBarMonitorSelection.Selected(@"\\?\DISPLAY#DEL4123#5&2a&UID4353#{e6f07b5f}")).Validate());
        Assert.Empty(With(StatusBarMonitorSelection.Selected(new string('a', 512))).Validate());
        foreach (StatusBarMonitorSelection selection in new[]
        {
            StatusBarMonitorSelection.Selected(string.Empty),
            StatusBarMonitorSelection.Selected(new string('a', 513)),
            StatusBarMonitorSelection.Selected("a b"),
            StatusBarMonitorSelection.Selected("a\u00E9"),
            new StatusBarMonitorSelection(StatusBarMonitorMode.Selected, null),
            new StatusBarMonitorSelection(StatusBarMonitorMode.Primary, "x"),
            new StatusBarMonitorSelection(StatusBarMonitorMode.All, "x"),
            new StatusBarMonitorSelection((StatusBarMonitorMode)7, null),
        })
        {
            Assert.Equal(StatusBarSetting.Monitors, Assert.Single(With(selection).Validate()).Setting);
        }
    }

    [Fact]
    public void UndefinedChoicesAreRejected()
    {
        Assert.Equal(StatusBarSetting.Position, Assert.Single((StatusBarConfiguration.Default with { Edge = (StatusBarEdge)9 }).Validate()).Setting);
        Assert.Equal(StatusBarSetting.Theme, Assert.Single(Look(look => look with { Theme = (StatusBarTheme)9 }).Validate()).Setting);
    }

    [Fact]
    public void ALayoutHoldsAtMostItsLimitAndEachPluginOnceIgnoringCase()
    {
        ImmutableArray<PluginId> ids = [.. Enumerable.Range(0, 65).Select(i => Id($"p{i}.ps1"))];
        Assert.Null(new StatusBarLayout(ids[..20], ids[20..40], ids[40..64]).Validate());
        Assert.NotNull(new StatusBarLayout(ids, [], []).Validate());
        Assert.NotNull(new StatusBarLayout([Id("a.ps1")], [Id("A.PS1")], []).Validate());
        Assert.NotNull(new StatusBarLayout([Id(".hidden/a.ps1")], [], []).Validate());
        Assert.NotNull(new StatusBarLayout([Id("a.exe")], [], []).Validate());
    }

    [Fact]
    public void WidgetsAreAddedMovedOrderedAndRemoved()
    {
        StatusBarLayout layout = StatusBarLayout.Empty
            .Add(Id("a.ps1"), StatusBarGroup.Left)
            .Add(Id("b.ps1"), StatusBarGroup.Left)
            .Add(Id("c.ps1"), StatusBarGroup.Right);
        Assert.Equal(layout, layout.Add(Id("A.ps1"), StatusBarGroup.Right));
        Assert.Equal((StatusBarGroup.Left, 1), layout.Find(Id("B.PS1")));
        Assert.Equal([Id("b.ps1"), Id("a.ps1")], layout.MoveBy(Id("a.ps1"), 1).Left);
        Assert.Equal(layout, layout.MoveBy(Id("a.ps1"), -1));
        Assert.Equal(layout, layout.MoveBy(Id("b.ps1"), 1));
        Assert.Equal(layout, layout.MoveBy(Id("b.ps1"), int.MaxValue));
        Assert.Equal(layout, layout.MoveBy(Id("x.ps1"), 1));
        StatusBarLayout moved = layout.MoveTo(Id("a.ps1"), StatusBarGroup.Right);
        Assert.Equal([Id("b.ps1")], moved.Left);
        Assert.Equal([Id("c.ps1"), Id("a.ps1")], moved.Right);
        Assert.Equal(layout, layout.MoveTo(Id("a.ps1"), StatusBarGroup.Left));
        StatusBarLayout removed = layout.Remove(Id("A.PS1"));
        Assert.Equal([Id("b.ps1")], removed.Left);
        Assert.Equal(removed, removed.Remove(Id("a.ps1")));
        Assert.Equal(layout.GetHashCode(), layout.Add(Id("a.ps1"), StatusBarGroup.Left).GetHashCode());
        Assert.NotEqual(layout, moved);

        StatusBarLayout full = new([.. Enumerable.Range(0, 64).Select(i => Id($"p{i}.ps1"))], [], []);
        Assert.Equal(full, full.Add(Id("more.ps1"), StatusBarGroup.Right));
        Assert.Equal(64, full.MoveTo(Id("p0.ps1"), StatusBarGroup.Center).Count);
    }

    // The same identities in other groups, or in another order, are another layout.
    [Fact]
    public void LayoutsDifferByGroupAndOrder()
    {
        Assert.NotEqual(new StatusBarLayout([Id("a.ps1")], [], []), new StatusBarLayout([], [Id("a.ps1")], []));
        Assert.NotEqual(new StatusBarLayout([Id("a.ps1"), Id("b.ps1")], [], []), new StatusBarLayout([Id("b.ps1"), Id("a.ps1")], [], []));
        Assert.Equal(StatusBarLayout.Empty, new StatusBarLayout(default, default, default));
    }
}
