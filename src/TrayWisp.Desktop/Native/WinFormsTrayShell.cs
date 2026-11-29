using System.Drawing;
using TrayWisp.Desktop.Tray;
using Forms = System.Windows.Forms;

namespace TrayWisp.Desktop.Native;

// The notification area through Windows Forms' NotifyIcon (docs/desktop-tray.md, "Native implementation"). NotifyIcon owns
// its hidden message window, validates its own callback messages, and re-adds its icon when Explorer broadcasts
// TaskbarCreated, so TrayWisp adds no registration logic of its own; it only listens for TaskbarCreated to record that the
// notification area was recreated. Must be created and used on one STA thread with a message loop (the WPF UI thread).
internal sealed class WinFormsTrayShell : ITrayShell
{
    private readonly IconFactory _icons;
    private readonly List<WinFormsTrayIcon> _live = [];
    private readonly TaskbarListener _listener;
    private readonly SynchronizationContext _context;
    private bool _listenerDisposed;
    private bool _closing;
    private bool _disposed;

    // showIcons is false only in tests, so that no real icon is ever added to the notification area by a test run.
    public WinFormsTrayShell(SynchronizationContext context, IconFactory? icons = null, bool showIcons = true)
    {
        ShowIcons = showIcons;
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            throw new InvalidOperationException("The notification area must be used from an STA thread.");
        }

        _context = context;
        _icons = icons ?? new IconFactory();
        _listener = new TaskbarListener(() => NotificationAreaRestarted?.Invoke());
    }

    public event Action? NotificationAreaRestarted;

    internal IconFactory Icons => _icons;

    internal bool ShowIcons { get; }

    internal IReadOnlyList<WinFormsTrayIcon> LiveIcons => _live;

    public ITrayIcon CreateIcon(string key, Func<MenuModel> menu, Action<MenuCommand> command)
    {
        ObjectDisposedException.ThrowIf(_closing, this);
        var icon = new WinFormsTrayIcon(this, key, menu, command, _context);
        _live.Add(icon);
        return icon;
    }

    public void ShowNotification(string title, string text, NotificationKind kind)
    {
        // Shown by the host icon (the first one created), which always exists while TrayWisp runs.
        if (_live.FirstOrDefault(icon => icon.Key == TrayHost.HostIconKey) is { } host)
        {
            host.ShowBalloon(title, text, kind);
        }
    }

    internal void Removed(WinFormsTrayIcon icon) => _live.Remove(icon);

    // Icons first (they reference the shared icon handles), then the shared resources.
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _closing = true;

        // Every step is attempted. The shared icon handles are released only when no icon uses them any more; what failed
        // stays owned, and Dispose may be called again.
        var steps = new NativeSteps();
        foreach (WinFormsTrayIcon icon in _live.ToList())
        {
            steps.Run(icon.Dispose);
        }

        if (!_listenerDisposed)
        {
            steps.Run(() =>
            {
                _listener.Dispose();
                _listenerDisposed = true;
            });
        }

        if (_live.Count == 0)
        {
            steps.Run(_icons.Dispose);
        }

        _disposed = !steps.Failed;
        steps.ThrowIfFailed();
    }

    // A hidden top-level window (message-only windows do not receive broadcasts) that observes TaskbarCreated.
    private sealed class TaskbarListener : Forms.NativeWindow, IDisposable
    {
        private readonly uint _taskbarCreated = NativeMethods.RegisterWindowMessage("TaskbarCreated");
        private readonly Action _restarted;

        public TaskbarListener(Action restarted)
        {
            _restarted = restarted;
            CreateHandle(new Forms.CreateParams { Caption = "TrayWisp notification area listener" });
        }

        public void Dispose() => DestroyHandle();

        protected override void WndProc(ref Forms.Message m)
        {
            if (_taskbarCreated != 0 && (uint)m.Msg == _taskbarCreated)
            {
                _restarted();
            }

            base.WndProc(ref m);
        }
    }
}

// One notification-area icon with its context menu. The menu's items are created only while it is open (see MenuBuilder)
// and released after it closes.
internal sealed class WinFormsTrayIcon : ITrayIcon
{
    private readonly WinFormsTrayShell _shell;
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ContextMenuStrip _menu;
    private readonly MenuBuilder _builder;
    private readonly Queue<Action> _teardown;
    private bool _active = true;
    private bool _disposed;

    public WinFormsTrayIcon(WinFormsTrayShell shell, string key, Func<MenuModel> menu, Action<MenuCommand> command, SynchronizationContext context)
    {
        _shell = shell;
        Key = key;
        _menu = new Forms.ContextMenuStrip { ShowItemToolTips = true };
        _builder = new MenuBuilder(_menu, menu, command, shell.Icons, context, () => _active && !_disposed);
        _notifyIcon = new Forms.NotifyIcon { ContextMenuStrip = _menu };

        // What disposal does, in this order; a step that fails is kept for the next Dispose.
        _teardown = new Queue<Action>(
        [
            () => _notifyIcon.Visible = false,
            () => _notifyIcon.ContextMenuStrip = null,
            () => _notifyIcon.Icon = null,
            _notifyIcon.Dispose,
            () =>
            {
                if (!_menu.IsDisposed)
                {
                    _menu.Close();
                }
            },
            _builder.Dispose,
            _menu.Dispose,
        ]);
    }

    public string Key { get; }

    internal Forms.ContextMenuStrip Menu => _menu;

    internal MenuBuilder Builder => _builder;

    internal Forms.NotifyIcon NotifyIcon => _notifyIcon;

    public void Update(IconVisual visual, string toolTip)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _notifyIcon.Icon = _shell.Icons.Get(visual);
        _notifyIcon.Text = DisplayText.Truncate(toolTip, TrayPresenter.MaxToolTipLength);
        if (_shell.ShowIcons && !_notifyIcon.Visible)
        {
            _notifyIcon.Visible = true;
        }
    }

    public void Deactivate()
    {
        _active = false;
        if (!_disposed)
        {
            var steps = new NativeSteps();
            steps.Run(_menu.Close);
            steps.Run(_builder.Clear);
            steps.ThrowIfFailed();
        }
    }

    internal void ShowBalloon(string title, string text, NotificationKind kind)
    {
        if (_disposed || !_notifyIcon.Visible)
        {
            return;
        }

        Forms.ToolTipIcon icon = kind switch
        {
            NotificationKind.Error => Forms.ToolTipIcon.Error,
            NotificationKind.Warning => Forms.ToolTipIcon.Warning,
            _ => Forms.ToolTipIcon.Info,
        };

        // The shell's limits: 63 characters of title, 255 of text.
        _notifyIcon.ShowBalloonTip(10_000, DisplayText.Truncate(title, 63), DisplayText.Truncate(text, 255), icon);
    }

    // Inert at once, whatever fails. The shell forgets the icon only when every native step has succeeded.
    public void Dispose()
    {
        _active = false;
        _disposed = true;
        if (_teardown.Count == 0)
        {
            return;
        }

        var steps = new NativeSteps();
        for (int remaining = _teardown.Count; remaining > 0; remaining--)
        {
            Action step = _teardown.Dequeue();
            if (!steps.Run(step))
            {
                _teardown.Enqueue(step);
            }
        }

        if (!steps.Failed)
        {
            _shell.Removed(this);
        }

        steps.ThrowIfFailed();
    }

    // Teardown steps still to be done, replaced by tests to inject failures.
    internal Queue<Action> Teardown => _teardown;
}

// Runs native teardown steps independently of each other: every step is attempted, and the first failure is thrown at the end.
internal sealed class NativeSteps
{
    private System.Runtime.ExceptionServices.ExceptionDispatchInfo? _first;

    public bool Failed => _first is not null;

    public bool Run(Action step)
    {
        try
        {
            step();
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _first ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception);
            return false;
        }
    }

    public void ThrowIfFailed() => _first?.Throw();
}

// Builds a menu's native items from a MenuModel when the menu opens, one level at a time (a submenu's items are created
// when it opens), and releases every item and handler after the menu has closed. Clicks are delivered through the UI
// thread's synchronization context after the menu has closed, only while the icon is active, and only for the entry the
// item was created for.
internal sealed class MenuBuilder : IDisposable
{
    private const string Placeholder = "\u2026";

    private readonly Forms.ToolStripDropDown _root;
    private readonly Func<MenuModel> _provider;
    private readonly Action<MenuCommand> _command;
    private readonly IconFactory _icons;
    private readonly SynchronizationContext _context;
    private readonly Func<bool> _active;
    private Font? _hostFont;
    private int _generation;
    private int _liveItems;

    public MenuBuilder(Forms.ToolStripDropDown root, Func<MenuModel> provider, Action<MenuCommand> command, IconFactory icons, SynchronizationContext context, Func<bool> active)
    {
        _root = root;
        _provider = provider;
        _command = command;
        _icons = icons;
        _context = context;
        _active = active;
        _root.Opening += OnOpening;
        _root.Closed += OnClosed;
    }

    // Native items that exist now, across all levels (for tests).
    public int LiveItems => _liveItems;

    // Builds the top level from the current model (also called by tests in place of a real opening).
    internal void Open()
    {
        _generation++;
        Clear();
        Fill(_root.Items, _provider().Entries);
    }

    internal void OpenSubmenu(Forms.ToolStripMenuItem item) => OnSubmenuOpening(item, EventArgs.Empty);

    public void Clear() => Clear(_root.Items);

    public void Dispose()
    {
        _root.Opening -= OnOpening;
        _root.Closed -= OnClosed;
        Clear();
        _hostFont?.Dispose();
        _hostFont = null;
    }

    private void OnOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_active())
        {
            e.Cancel = true;
            return;
        }

        Open();
        e.Cancel = _root.Items.Count == 0;
    }

    // The click of an item is processed after Closed, so the items are released later, unless the menu was opened again.
    private void OnClosed(object? sender, Forms.ToolStripDropDownClosedEventArgs e)
    {
        int generation = _generation;
        _context.Post(
            static state =>
            {
                (MenuBuilder builder, int generation) = ((MenuBuilder, int))state!;
                if (builder._generation == generation && !builder._root.Visible)
                {
                    builder.Clear();
                }
            },
            (this, generation));
    }

    private void Fill(Forms.ToolStripItemCollection items, IEnumerable<MenuEntry> entries)
    {
        foreach (MenuEntry entry in entries)
        {
            Forms.ToolStripItem item;
            if (entry.IsSeparator)
            {
                item = new Forms.ToolStripSeparator();
            }
            else
            {
                var menuItem = new Forms.ToolStripMenuItem(DisplayText.MenuText(entry.Text))
                {
                    Enabled = entry.IsEnabled,
                    Checked = entry.IsChecked,
                    ToolTipText = entry.ToolTip,
                    AutoToolTip = false,
                    Tag = entry,
                };
                if (entry.Origin == MenuOrigin.Host)
                {
                    // Plugin entries never get TrayWisp's glyph or its bold font.
                    menuItem.Image = _icons.HostGlyph();
                    if (entry.IsEmphasized)
                    {
                        menuItem.Font = _hostFont ??= new Font(_root.Font, FontStyle.Bold);
                    }
                }

                if (!entry.Children.IsEmpty)
                {
                    menuItem.DropDownItems.Add(new Forms.ToolStripMenuItem(Placeholder) { Enabled = false });
                    _liveItems++;
                    menuItem.DropDownOpening += OnSubmenuOpening;
                }
                else if (entry.Command is not null)
                {
                    menuItem.Click += OnClick;
                }

                item = menuItem;
            }

            items.Add(item);
            _liveItems++;
        }
    }

    private void OnSubmenuOpening(object? sender, EventArgs e)
    {
        if (sender is not Forms.ToolStripMenuItem { Tag: MenuEntry entry } item || !_active())
        {
            return;
        }

        if (item.DropDownItems.Count == 1 && item.DropDownItems[0] is Forms.ToolStripMenuItem { Tag: null })
        {
            Clear(item.DropDownItems);
            Fill(item.DropDownItems, entry.Children);
        }
    }

    private void OnClick(object? sender, EventArgs e)
    {
        if (sender is not Forms.ToolStripMenuItem { Tag: MenuEntry { Command: { } command } } || !_active())
        {
            return;
        }

        // After the menu has closed, on the UI thread, and only if the icon is still active then.
        _context.Post(
            static state =>
            {
                (MenuBuilder builder, MenuCommand command) = ((MenuBuilder, MenuCommand))state!;
                if (builder._active())
                {
                    builder._command(command);
                }
            },
            (this, command));
    }

    private void Clear(Forms.ToolStripItemCollection items)
    {
        foreach (Forms.ToolStripItem item in items.Cast<Forms.ToolStripItem>().ToList())
        {
            if (item is Forms.ToolStripMenuItem menuItem)
            {
                menuItem.Click -= OnClick;
                menuItem.DropDownOpening -= OnSubmenuOpening;
                Clear(menuItem.DropDownItems);
                menuItem.Tag = null;
                menuItem.Image = null;
            }

            items.Remove(item);
            item.Dispose();
            _liveItems--;
        }
    }
}
