using System.Collections.Immutable;
using System.Drawing;
using TrayWisp.Core.Plugins;
using TrayWisp.Desktop.Native;
using TrayWisp.Desktop.Tray;
using Xunit;
using Forms = System.Windows.Forms;

namespace TrayWisp.Desktop.Tests;

// The Windows Forms adapter without Explorer: icons are created hidden (showIcons: false), so no test ever adds a real icon
// to the notification area. What is verified here is resource ownership, lazy menu construction, mnemonic and click
// handling, STA affinity and the native tooltip limit; the shell's own behavior (placement, overflow, Explorer restarts,
// balloon display) needs manual testing.
public sealed class NativeAdapterTests
{
    private static void OnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "The STA test thread did not finish.");
        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException("Failed on the STA thread: " + failure);
        }
    }

    private static MenuModel Model(MenuCommand command) => new(
    [
        MenuEntry.Host("Plugin: a.ps1", enabled: false, emphasized: true),
        MenuEntry.Separator(MenuOrigin.Host),
        MenuEntry.Item("Save & Exit", MenuOrigin.Plugin, command, toolTip: "tip"),
        MenuEntry.Item("Sub", MenuOrigin.Plugin, children: [MenuEntry.Item("Leaf", MenuOrigin.Plugin, command), MenuEntry.Item("Other", MenuOrigin.Plugin)]),
        MenuEntry.Item("Checked", MenuOrigin.Plugin, isChecked: true, enabled: false),
        MenuEntry.Host("Refresh now", command, emphasized: true),
    ]);

    [Fact]
    public void TheShellRequiresAnStaThread()
    {
        Exception? thrown = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var shell = new WinFormsTrayShell(new ManualSynchronizationContext(), new IconFactory(16), showIcons: false);
            }
            catch (InvalidOperationException exception)
            {
                thrown = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        Assert.IsType<InvalidOperationException>(thrown);
    }

    [Fact]
    public void IconsAreSharedPerStateAndTheirHandlesReleasedOnDispose()
    {
        OnSta(() =>
        {
            var factory = new IconFactory(16);
            Icon normal = factory.Get(IconVisual.Normal);
            Assert.Same(normal, factory.Get(IconVisual.Normal));
            foreach (IconVisual visual in Enum.GetValues<IconVisual>())
            {
                factory.Get(visual);
            }

            Assert.Equal(Enum.GetValues<IconVisual>().Length, factory.OwnedHandles);
            factory.Dispose();
            Assert.Equal(0, factory.OwnedHandles);
            Assert.Throws<ObjectDisposedException>(() => factory.Get(IconVisual.Normal));
        });
    }

    [Fact]
    public void EveryStateHasADistinctShape()
    {
        OnSta(() =>
        {
            // Compared in grey scale (shape, not colour): no two states look alike.
            var shapes = new Dictionary<IconVisual, string>();
            foreach (IconVisual visual in Enum.GetValues<IconVisual>())
            {
                using Bitmap bitmap = IconFactory.Draw(visual, 32);
                var pixels = new System.Text.StringBuilder();
                for (int y = 0; y < 32; y += 2)
                {
                    for (int x = 0; x < 32; x += 2)
                    {
                        Color c = bitmap.GetPixel(x, y);
                        pixels.Append(c.A < 128 ? '.' : (c.R + c.G + c.B) / 3 > 160 ? 'o' : '#');
                    }
                }

                shapes[visual] = pixels.ToString();
            }

            Assert.Equal(shapes.Count, shapes.Values.Distinct().Count());
        });
    }

    [Fact]
    public void MenusAreBuiltLazilyAndReleasedAfterClosing()
    {
        OnSta(() =>
        {
            var context = new ManualSynchronizationContext();
            using var shell = new WinFormsTrayShell(context, new IconFactory(16), showIcons: false);
            var command = new HostMenuCommand(HostCommandKind.Reconcile);
            int provided = 0;
            var icon = (WinFormsTrayIcon)shell.CreateIcon("plugin:a.ps1", () => { provided++; return Model(command); }, _ => { });
            Assert.Equal(0, provided);
            Assert.Equal(0, icon.Builder.LiveItems);

            icon.Builder.Open();
            Assert.Equal(1, provided);

            // Top level only, with a placeholder for the submenu.
            Assert.Equal(7, icon.Builder.LiveItems);
            Forms.ToolStripMenuItem sub = icon.Menu.Items.OfType<Forms.ToolStripMenuItem>().Single(item => item.Text == "Sub");
            Assert.Single(sub.DropDownItems);
            icon.Builder.OpenSubmenu(sub);
            Assert.Equal(["Leaf", "Other"], sub.DropDownItems.Cast<Forms.ToolStripItem>().Select(item => item.Text));
            Assert.Equal(8, icon.Builder.LiveItems);

            // Opening again rebuilds from the latest model; clearing releases everything.
            icon.Builder.Open();
            Assert.Equal(2, provided);
            Assert.Equal(7, icon.Builder.LiveItems);
            icon.Builder.Clear();
            Assert.Equal(0, icon.Builder.LiveItems);
            Assert.Empty(icon.Menu.Items);
            icon.Dispose();
            Assert.Empty(shell.LiveIcons);
        });
    }

    [Fact]
    public void MnemonicsHostMarksAndToolTipsAreApplied()
    {
        OnSta(() =>
        {
            using var shell = new WinFormsTrayShell(new ManualSynchronizationContext(), new IconFactory(16), showIcons: false);
            var icon = (WinFormsTrayIcon)shell.CreateIcon("plugin:a.ps1", () => Model(new HostMenuCommand(HostCommandKind.Reconcile)), _ => { });
            icon.Builder.Open();
            Forms.ToolStripMenuItem[] items = [.. icon.Menu.Items.OfType<Forms.ToolStripMenuItem>()];

            Forms.ToolStripMenuItem plugin = items.Single(item => item.Text == "Save && Exit");
            Assert.Null(plugin.Image);
            Assert.False(plugin.Font.Bold);
            Assert.Equal("tip", plugin.ToolTipText);

            Forms.ToolStripMenuItem host = items.Single(item => item.Text == "Refresh now");
            Assert.NotNull(host.Image);
            Assert.True(host.Font.Bold);
            Assert.True(items.Single(item => item.Text == "Checked").Checked);
            Assert.False(items.Single(item => item.Text == "Checked").Enabled);
            Assert.True(icon.Menu.ShowItemToolTips);
            icon.Dispose();
        });
    }

    [Fact]
    public void ClicksAreDeliveredAfterTheMenuClosesAndNeverAfterDeactivation()
    {
        OnSta(() =>
        {
            var context = new ManualSynchronizationContext();
            using var shell = new WinFormsTrayShell(context, new IconFactory(16), showIcons: false);
            var command = new HostMenuCommand(HostCommandKind.Reconcile);
            var received = new List<MenuCommand>();
            var icon = (WinFormsTrayIcon)shell.CreateIcon("plugin:a.ps1", () => Model(command), received.Add);
            icon.Builder.Open();
            Forms.ToolStripMenuItem item = icon.Menu.Items.OfType<Forms.ToolStripMenuItem>().Single(candidate => candidate.Text == "Save && Exit");

            item.PerformClick();
            Assert.Empty(received);
            context.RunAll();
            Assert.Same(command, Assert.Single(received));

            // A click whose delivery is still queued when the icon is deactivated (shutdown) is dropped.
            item.PerformClick();
            icon.Deactivate();
            context.RunAll();
            Assert.Single(received);
            Assert.Equal(0, icon.Builder.LiveItems);
            icon.Dispose();
        });
    }

    [Fact]
    public void UpdatesUseSharedIconsAndTheNativeToolTipLimit()
    {
        OnSta(() =>
        {
            using var shell = new WinFormsTrayShell(new ManualSynchronizationContext(), new IconFactory(16), showIcons: false);
            var icon = (WinFormsTrayIcon)shell.CreateIcon("plugin:a.ps1", () => new MenuModel([]), _ => { });
            icon.Update(IconVisual.Failed, new string('x', 300));
            Assert.Same(shell.Icons.Get(IconVisual.Failed), icon.NotifyIcon.Icon);
            Assert.Equal(TrayPresenter.MaxToolTipLength, icon.NotifyIcon.Text.Length);
            Assert.False(icon.NotifyIcon.Visible);

            // The limit TrayWisp relies on is the framework's own.
            icon.NotifyIcon.Text = new string('y', TrayPresenter.MaxToolTipLength);
            Assert.Throws<ArgumentOutOfRangeException>(() => icon.NotifyIcon.Text = new string('y', TrayPresenter.MaxToolTipLength + 1));
            icon.Dispose();
            Assert.Throws<ObjectDisposedException>(() => icon.Update(IconVisual.Normal, "x"));
        });
    }

    [Fact]
    public void DisposingTheShellReleasesIconsBeforeSharedResources()
    {
        OnSta(() =>
        {
            var factory = new IconFactory(16);
            var shell = new WinFormsTrayShell(new ManualSynchronizationContext(), factory, showIcons: false);
            var icons = new List<WinFormsTrayIcon>();
            for (int i = 0; i < 5; i++)
            {
                var icon = (WinFormsTrayIcon)shell.CreateIcon($"plugin:p{i}.ps1", () => new MenuModel([MenuEntry.Item("x", MenuOrigin.Plugin)]), _ => { });
                icon.Update((IconVisual)(i % 5 + 2), "t");
                icon.Builder.Open();
                icons.Add(icon);
            }

            shell.Dispose();
            Assert.Empty(shell.LiveIcons);
            Assert.All(icons, icon => Assert.Equal(0, icon.Builder.LiveItems));
            Assert.Equal(0, factory.OwnedHandles);
            Assert.Throws<ObjectDisposedException>(() => shell.CreateIcon("x", () => new MenuModel([]), _ => { }));
        });
    }

    [Fact]
    public void AMenuOfAnUntrackedPluginShowsOnlyHostEntries()
    {
        OnSta(() =>
        {
            var context = new ManualSynchronizationContext();
            using var shell = new WinFormsTrayShell(context, new IconFactory(16), showIcons: false);
            ImmutableArray<MenuEntry> entries = TrayPresenter.PluginMenu(PluginId.Create("gone.ps1"), plugin: null).Entries;
            var icon = (WinFormsTrayIcon)shell.CreateIcon("plugin:gone.ps1", () => new MenuModel(entries), _ => { });
            icon.Builder.Open();
            Assert.Equal(["Plugin: gone.ps1", "This plugin is no longer tracked."], icon.Menu.Items.Cast<Forms.ToolStripItem>().Select(item => item.Text));
        });
    }

    [Fact]
    public void AFailedNativeTeardownStepStopsNoOtherAndIsRetried()
    {
        OnSta(() =>
        {
            var factory = new IconFactory(16);
            var context = new ManualSynchronizationContext();
            var shell = new WinFormsTrayShell(context, factory, showIcons: false);
            var command = new HostMenuCommand(HostCommandKind.Exit);
            int delivered = 0;
            var icons = new List<WinFormsTrayIcon>();
            for (int i = 0; i < 3; i++)
            {
                var icon = (WinFormsTrayIcon)shell.CreateIcon($"plugin:p{i}.ps1", () => Model(command), _ => delivered++);
                icon.Update(IconVisual.Normal, "t");
                icon.Builder.Open();
                icons.Add(icon);
            }

            // The first icon's first two native steps fail once each.
            int failures = 0;
            WinFormsTrayIcon failing = icons[0];
            for (int i = 0; i < 2; i++)
            {
                bool failed = false;
                Action step = failing.Teardown.Dequeue();
                failing.Teardown.Enqueue(() =>
                {
                    if (!failed)
                    {
                        failed = true;
                        failures++;
                        throw new System.ComponentModel.Win32Exception(1400);
                    }

                    step();
                });
            }

            Forms.ToolStripItem click = failing.Menu.Items.Cast<Forms.ToolStripItem>().Single(item => item.Text == "Refresh now");
            click.PerformClick();
            Assert.Equal(1, context.Pending);

            // Everything else is released, the failing icon stays owned (and inert), and its icon handles stay valid for it.
            Assert.Throws<System.ComponentModel.Win32Exception>(shell.Dispose);
            Assert.Equal(2, failures);
            Assert.Same(failing, Assert.Single(shell.LiveIcons));
            Assert.All(icons, icon => Assert.Equal(0, icon.Builder.LiveItems));
            Assert.True(failing.Menu.IsDisposed);
            Assert.True(factory.OwnedHandles > 0);
            context.RunAll();
            Assert.Equal(0, delivered);
            Assert.Throws<ObjectDisposedException>(() => failing.Update(IconVisual.Failed, "t"));
            Assert.Throws<ObjectDisposedException>(() => shell.CreateIcon("x", () => Model(command), _ => { }));

            // The next attempt finishes exactly what was left.
            shell.Dispose();
            Assert.Empty(shell.LiveIcons);
            Assert.Equal(0, factory.OwnedHandles);
            Assert.Equal(2, failures);
            shell.Dispose();
        });
    }

    [Fact]
    public void ADeactivatedIconStaysInertAndItsMenuIsEmptied()
    {
        OnSta(() =>
        {
            using var shell = new WinFormsTrayShell(new ManualSynchronizationContext(), new IconFactory(16), showIcons: false);
            var icon = (WinFormsTrayIcon)shell.CreateIcon(TrayHost.HostIconKey, () => Model(new HostMenuCommand(HostCommandKind.Exit)), _ => { });
            icon.Builder.Open();
            Assert.True(icon.Builder.LiveItems > 0);
            icon.Deactivate();
            icon.Deactivate();
            Assert.Equal(0, icon.Builder.LiveItems);
        });
    }

    [Fact]
    public void IndependentStepsAreAllAttemptedAndTheFirstFailureIsThrown()
    {
        var ran = new List<int>();
        var steps = new NativeSteps();
        Assert.True(steps.Run(() => ran.Add(1)));
        Assert.False(steps.Run(() => throw new InvalidOperationException("first")));
        Assert.False(steps.Run(() => throw new NotSupportedException("second")));
        Assert.True(steps.Run(() => ran.Add(2)));
        Assert.Equal([1, 2], ran);
        Assert.Equal("first", Assert.Throws<InvalidOperationException>(steps.ThrowIfFailed).Message);
    }
}
