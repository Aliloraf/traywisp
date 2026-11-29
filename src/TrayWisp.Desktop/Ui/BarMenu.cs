using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TrayWisp.Core.StatusBar;
using TrayWisp.Desktop.Native;
using TrayWisp.Desktop.Tray;

namespace TrayWisp.Desktop.Ui;

// A bar menu: a WPF context menu built from a MenuModel, one level at a time (a submenu's items are created when it opens), and
// released when it closes. Labels are TextBlocks, so '_' and '&' stay literal. Host entries get TrayWisp's glyph and, if
// emphasized, a bold label; plugin entries never get either.
//
// A click is delivered through the dispatcher, only while the menu's window is active, and only for the entry the item was created
// for. WPF hides the menu first, then raises the click (at render priority), and destroys the menu's native window, which raises
// Closed, later (at input priority, or after an animation) - or before the click, when something else ends the menu in between.
// So a menu the user closed still delivers its click, in either order. A menu TrayWisp closed (Close, Invalidate) delivers nothing
// any more, not even a click that is already queued.
internal class BarMenu
{
    private readonly ContextMenu _menu = new();
    private readonly Action<MenuCommand> _command;
    private readonly Action _closed;
    private readonly Func<bool> _active;
    private bool _invalid;
    private bool _ended;
    private bool _released;

    public BarMenu(MenuModel model, Action<MenuCommand> command, Action closed, Func<bool> active)
    {
        _command = command;
        _closed = closed;
        _active = active;
        Fill(_menu.Items, model.Entries);
        _menu.Opened += OnOpened;
        _menu.Closed += OnClosed;
    }

    internal ContextMenu Menu => _menu;

    // Items that exist now, across all levels (for tests).
    internal int LiveItems { get; private set; }

    public void Open(UIElement anchor, StatusBarEdge edge)
    {
        _menu.PlacementTarget = anchor;
        _menu.Placement = edge == StatusBarEdge.Bottom ? PlacementMode.Top : PlacementMode.Bottom;
        OpenNative();
    }

    // Nothing in it can be clicked any more, whether or not it can be closed. Never throws.
    public void Invalidate() => _invalid = true;

    // Closed by TrayWisp: inert at once, and ended when this returns. Throws while it may still be visible, and can be called again.
    public void Close()
    {
        Invalidate();
        if (!_ended)
        {
            CloseNative();
        }

        End();
        Release();
    }

    protected virtual void OpenNative() => _menu.IsOpen = true;

    // Confirmed by the popup's own window: after a failure, IsOpen can be false already while that window is still there, and
    // setting it again would do nothing.
    protected virtual void CloseNative()
    {
        var source = PresentationSource.FromVisual(_menu) as HwndSource;
        bool IsLive() => source is { IsDisposed: false } && NativeMethods.IsWindowVisible(source.Handle);
        try
        {
            _menu.IsOpen = false;
        }
        finally
        {
            if (IsLive())
            {
                source!.Dispose();
            }
        }

        if (_menu.IsOpen || IsLive())
        {
            throw new InvalidOperationException("The menu did not close.");
        }
    }

    // Also called by tests in place of a real opening.
    internal void OpenSubmenu(MenuItem item)
    {
        if (item.Tag is MenuEntry { Children.IsEmpty: false } entry && item.Items.Count == 1 && item.Items[0] is MenuItem { Tag: null })
        {
            Clear(item.Items);
            Fill(item.Items, entry.Children);
        }
    }

    internal void Click(MenuItem item)
    {
        if (item.Tag is not MenuEntry { Command: { } command } || !IsUsable)
        {
            return;
        }

        _menu.Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (IsUsable)
            {
                _command(command);
            }
        });
    }

    // The user asked for this menu: it takes the keyboard, so that it can be navigated and closes when the user clicks elsewhere.
    // The bar's own window is never activated. Best effort: Windows may refuse.
    private void OnOpened(object sender, RoutedEventArgs e)
    {
        // Closing hides it at once instead of fading it out, so that it can be confirmed.
        if (_menu.Parent is Popup popup)
        {
            popup.PopupAnimation = PopupAnimation.None;
        }

        if (PresentationSource.FromVisual(_menu) is HwndSource { Handle: not 0 } source)
        {
            NativeMethods.SetForegroundWindow(source.Handle);
        }

        _menu.Focus();
    }

    // Closed by the user. The click of an item can still follow, so the items are released after that.
    private void OnClosed(object sender, RoutedEventArgs e)
    {
        End();
        _menu.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, Release);
    }

    private bool IsUsable => !_invalid && _active();

    private void End()
    {
        if (_ended)
        {
            return;
        }

        _ended = true;
        _menu.Opened -= OnOpened;
        _menu.Closed -= OnClosed;
        _closed();
    }

    private void Release()
    {
        if (!_released)
        {
            _released = true;
            Clear(_menu.Items);
            _menu.PlacementTarget = null;
        }
    }

    private void Fill(ItemCollection items, IEnumerable<MenuEntry> entries)
    {
        foreach (MenuEntry entry in entries)
        {
            LiveItems++;
            if (entry.IsSeparator)
            {
                items.Add(new Separator());
                continue;
            }

            var text = new TextBlock { Text = entry.Text, MaxWidth = 560, TextTrimming = TextTrimming.CharacterEllipsis };
            var item = new MenuItem { Header = text, IsEnabled = entry.IsEnabled, IsChecked = entry.IsChecked, Tag = entry };
            AutomationProperties.SetName(item, entry.Text);
            if (entry.ToolTip is { Length: > 0 } toolTip)
            {
                BarToolTip.Set(item, toolTip);
                ToolTipService.SetShowOnDisabled(item, true);
            }

            if (entry.Origin == MenuOrigin.Host)
            {
                if (!entry.IsChecked)
                {
                    item.Icon = new Path { Data = Geometry.Parse("M 6,0 L 12,6 L 6,12 L 0,6 Z"), Fill = new SolidColorBrush(Color.FromRgb(106, 79, 200)), Width = 12, Height = 12 };
                }

                text.FontWeight = entry.IsEmphasized ? FontWeights.Bold : FontWeights.Normal;
            }

            if (!entry.Children.IsEmpty)
            {
                item.Items.Add(new MenuItem { IsEnabled = false });
                LiveItems++;
                item.SubmenuOpened += OnSubmenuOpened;
            }
            else if (entry.Command is not null)
            {
                item.Click += OnItemClick;
            }

            items.Add(item);
        }
    }

    private void OnSubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender) && IsUsable)
        {
            OpenSubmenu((MenuItem)sender);
        }
    }

    // Clicks bubble: only the clicked item's own.
    private void OnItemClick(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender))
        {
            Click((MenuItem)sender);
        }
    }

    private void Clear(ItemCollection items)
    {
        foreach (object? child in items)
        {
            LiveItems--;
            if (child is MenuItem item)
            {
                item.Click -= OnItemClick;
                item.SubmenuOpened -= OnSubmenuOpened;
                Clear(item.Items);
                item.Tag = null;
            }
        }

        items.Clear();
    }
}
