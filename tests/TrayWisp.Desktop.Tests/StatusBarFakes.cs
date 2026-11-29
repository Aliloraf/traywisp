using System.Collections.Immutable;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.StatusBar;
using TrayWisp.Core.Trust;
using TrayWisp.Desktop.StatusBar;
using TrayWisp.Desktop.Tray;
using TrayWisp.Desktop.Ui;
using TrayWisp.Runtime.Diagnostics;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.StatusBar;
using TrayWisp.Runtime.Tests.Scheduling;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// The status bar settings of one root, in memory, with the real store's revision rule.
internal sealed class FakeStatusBarStore : IStatusBarStore
{
    private static readonly PluginRoot Root = PluginRoot.Create(@"C:\plugins");
    private readonly Lock _lock = new();
    private StatusBarConfiguration? _stored;

    public StatusBarConfiguration? Stored
    {
        get
        {
            lock (_lock)
            {
                return _stored;
            }
        }

        set
        {
            lock (_lock)
            {
                _stored = value;
            }
        }
    }

    public int Reads { get; private set; }

    public int Saves { get; private set; }

    // A gate blocks before, a "result" gate after the change has been committed.
    public Gate? SaveGate { get; set; }

    public Gate? ResultGate { get; set; }

    public StatusBarWriteStatus? SaveFails { get; set; }

    public Func<Exception?>? SaveThrows { get; set; }

    public StatusBarReadStatus? ReadFails { get; set; }

    public bool IgnoreCancellation { get; set; }

    public static StatusBarRevision Revision(StatusBarConfiguration? configuration) => StatusBarRevision.Of(Root, configuration);

    public static StatusBarReadResult Loaded(StatusBarConfiguration configuration) => new(StatusBarReadStatus.Loaded, configuration, Revision(configuration), diagnostic: null);

    public static StatusBarReadResult Missing() => new(StatusBarReadStatus.Missing, StatusBarConfiguration.Default, StatusBarRevision.None, diagnostic: null);

    public static StatusBarReadResult Failed(StatusBarReadStatus status = StatusBarReadStatus.Corrupt) =>
        new(status, null, null, new StorageDiagnostic(PluginDiagnosticSeverity.Error, StorageDiagnosticCode.StatusBarCorrupt, "not valid"));

    public void Release()
    {
        SaveGate?.Release();
        ResultGate?.Release();
    }

    public StatusBarReadResult Read(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            Reads++;
            return ReadFails is { } status ? Failed(status) : _stored is { } stored ? Loaded(stored) : Missing();
        }
    }

    public StatusBarWriteResult Save(StatusBarConfiguration configuration, StatusBarRevision expected, CancellationToken cancellationToken)
    {
        SaveGate?.Wait(IgnoreCancellation ? CancellationToken.None : cancellationToken);
        if (!IgnoreCancellation)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (SaveThrows?.Invoke() is { } exception)
        {
            throw exception;
        }

        StatusBarWriteResult result;
        lock (_lock)
        {
            Saves++;
            if (SaveFails is { } status)
            {
                result = new StatusBarWriteResult(status, null, new StorageDiagnostic(PluginDiagnosticSeverity.Error, StorageDiagnosticCode.StatusBarWriteFailed, "failed"));
            }
            else if (!Revision(_stored).Equals(expected))
            {
                result = new StatusBarWriteResult(StatusBarWriteStatus.Conflict, null, new StorageDiagnostic(PluginDiagnosticSeverity.Error, StorageDiagnosticCode.StatusBarConflict, "changed"));
            }
            else
            {
                _stored = configuration;
                result = new StatusBarWriteResult(StatusBarWriteStatus.Saved, Revision(configuration), diagnostic: null);
            }
        }

        ResultGate?.Wait(CancellationToken.None);
        return result;
    }
}

// Monitors, foreground window, theme, fonts and windows. Records every window ever created, so leaks and duplicates are observable.
internal sealed class FakeBarPlatform : IBarPlatform
{
    private Action? _displays;
    private Action? _appearance;

    public event Action? DisplaysChanged
    {
        add => _displays += value;
        remove => _displays -= value;
    }

    public event Action? AppearanceChanged
    {
        add => _appearance += value;
        remove => _appearance -= value;
    }

    public List<FakeBarWindow> Windows { get; } = [];

    public List<FakeBarSettingsWindow> Settings { get; } = [];

    public IEnumerable<FakeBarWindow> Live => Windows.Where(window => !window.IsClosed);

    public FakeBarWindow Window => Live.Single();

    public List<StatusBarMonitor> Monitors { get; set; } = [Primary()];

    public StatusBarForeground? Foreground { get; set; }

    public Exception? ForegroundThrows { get; set; }

    public Exception? MonitorsThrow { get; set; }

    public ThemeKind Theme { get; set; } = ThemeKind.Dark;

    public ImmutableArray<string> Fonts { get; set; } = ["Consolas", "Segoe UI"];

    public bool IsPerMonitorAware { get; set; } = true;

    public int MonitorReads { get; private set; }

    public int ForegroundReads { get; private set; }

    public bool Notifying { get; private set; }

    public int Starts { get; private set; }

    public bool FailStart { get; set; }

    public bool FailStop { get; set; }

    // Per created window; Create by the number of windows created so far.
    public bool FailCreate { get; set; }

    public bool FailPlace { get; set; }

    public bool FailApply { get; set; }

    public bool FailShow { get; set; }

    public bool FailHide { get; set; }

    public bool FailClose { get; set; }

    public bool FailDeactivate { get; set; }

    public bool FailMenu { get; set; }

    // A menu whose opening fails exists nevertheless.
    public bool FailMenuPartly { get; set; }

    // Closing a menu fails: it stays.
    public bool FailMenuClose { get; set; }

    public bool FailSettings { get; set; }

    public bool FailSettingsClose { get; set; }

    // Windows resizes the window after it was placed (as a change of DPI does), this many times per window.
    public int Resists { get; set; }

    // The same when the window is shown.
    public int ResistsShow { get; set; }

    // No window's frame can be read.
    public bool NoBounds { get; set; }

    // What must never happen, also where the code under test would swallow a failed assertion.
    public List<string> Violations { get; } = [];

    public int DisplayHandlers => _displays?.GetInvocationList().Length ?? 0;

    public static StatusBarMonitor Primary() => Monitor("A", 0, 0, 1920, 1080, primary: true);

    public static StatusBarMonitor Monitor(string id, int left, int top, int width, int height, bool primary = false, int dpi = 96, int taskbar = 40) =>
        new(@"\\?\DISPLAY#" + id, @"\\.\DISPLAY_" + id + (left < 0 ? "_" : string.Empty), "Monitor " + id, new StatusBarRect(left, top, left + width, top + height), new StatusBarRect(left, top, left + width, top + height - taskbar), dpi, primary);

    public void ClearFailures()
    {
        FailStart = FailStop = FailCreate = FailPlace = FailApply = FailShow = FailHide = FailClose = FailDeactivate = FailMenu = FailMenuPartly = FailMenuClose = NoBounds = FailSettings = FailSettingsClose = false;
        MonitorsThrow = null;
    }

    public void RaiseDisplays() => _displays?.Invoke();

    public void RaiseAppearance() => _appearance?.Invoke();

    public void StartNotifications()
    {
        if (FailStart)
        {
            throw new System.ComponentModel.Win32Exception(5);
        }

        Assert.False(Notifying, "Display notifications were started twice.");
        Starts++;
        Notifying = true;
    }

    public void StopNotifications()
    {
        if (FailStop)
        {
            throw new InvalidOperationException("stop");
        }

        Notifying = false;
    }

    public StatusBarMonitorInventory GetMonitors()
    {
        MonitorReads++;
        return MonitorsThrow is null ? StatusBarMonitorInventory.Create(Monitors) : throw MonitorsThrow;
    }

    public StatusBarForeground? GetForeground()
    {
        ForegroundReads++;
        return ForegroundThrows is null ? Foreground : throw ForegroundThrows;
    }

    public BarTheme GetTheme() => new(Theme, new OutputColor(0, 0, 0), new OutputColor(255, 255, 255), new OutputColor(0x1A, 0xEB, 0xFF));

    public ImmutableArray<string> GetFonts() => Fonts;

    public IBarWindow CreateWindow()
    {
        if (FailCreate)
        {
            throw new System.ComponentModel.Win32Exception(1158);
        }

        var window = new FakeBarWindow(this);
        Windows.Add(window);
        Assert.True(Live.Count() <= StatusBarMonitorPolicy.MaxBars, "More than the maximum number of bars existed at once.");
        return window;
    }

    public IStatusBarSettingsWindow CreateSettingsWindow(StatusBarSettingsViewModel viewModel)
    {
        var window = new FakeBarSettingsWindow(this, viewModel);
        Settings.Add(window);
        Assert.True(Settings.Count(item => !item.IsClosed) <= 1, "Two settings windows existed at once.");
        return window;
    }
}

internal sealed class FakeBarWindow(FakeBarPlatform platform) : IBarWindow
{
    private Action? _closed;
    private Action? _geometry;
    private Action<BarInput>? _input;
    private StatusBarRect? _bounds;

    public event Action? Closed
    {
        add => _closed += value;
        remove => _closed -= value;
    }

    public event Action? GeometryChanged
    {
        add => _geometry += value;
        remove => _geometry -= value;
    }

    public event Action<BarInput>? Input
    {
        add => _input += value;
        remove => _input -= value;
    }

    public StatusBarRect? Bounds
    {
        get => platform.NoBounds ? null : _bounds;
        set => _bounds = value;
    }

    public int Resists { get; set; } = platform.Resists;

    public int ResistsShow { get; set; } = platform.ResistsShow;

    public List<StatusBarRect> Placed { get; } = [];

    // Where the window was each time it was shown.
    public List<StatusBarRect?> ShownAt { get; } = [];

    public List<BarView> Views { get; } = [];

    public BarView View => Views[^1];

    public BarStyle? Style { get; private set; }

    public bool OnTop { get; private set; }

    public bool IsShown { get; private set; }

    public int Shows { get; private set; }

    public int Hides { get; private set; }

    public int CloseAttempts { get; private set; }

    public bool IsClosed { get; private set; }

    public bool IsDeactivated { get; private set; }

    public MenuModel? Menu { get; private set; }

    public BarAnchor? MenuAnchor { get; private set; }

    public Action<MenuCommand>? MenuCommand { get; private set; }

    public Action? MenuClosed { get; private set; }

    public int MenuCloseAttempts { get; private set; }

    public int Handlers => (_closed?.GetInvocationList().Length ?? 0) + (_geometry?.GetInvocationList().Length ?? 0) + (_input?.GetInvocationList().Length ?? 0);

    public BarWidgetView Widget(string id) => View.All.Single(widget => widget.Id == PluginId.Create(id));

    // What the user does. Ignored once the window is inert, as the adapter guarantees.
    public void Raise(BarInput input)
    {
        if (!IsDeactivated)
        {
            _input?.Invoke(input);
        }
    }

    // As a late native callback might.
    public void RaiseLate(BarInput input) => _input?.Invoke(input);

    public void Click(string id, int segment = 0)
    {
        BarWidgetView widget = Widget(id);
        Raise(new BarWidgetInput(widget.Id, widget.Segments.IsEmpty ? null : widget.Segments[segment], WantsMenu: false));
    }

    public void OpenWidgetMenu(string id) => Raise(new BarWidgetInput(PluginId.Create(id), null, WantsMenu: true));

    // A click on a menu entry: the menu closes, and the command is delivered; or the other way round (WPF does both).
    public void ClickMenu(MenuEntry entry, bool commandFirst = false)
    {
        Action<MenuCommand> command = MenuCommand!;
        Action closed = MenuClosed!;
        if (!commandFirst)
        {
            EndMenu();
        }

        if (!IsDeactivated)
        {
            command(entry.Command!);
        }

        if (commandFirst && MenuClosed == closed)
        {
            EndMenu();
        }
        else if (commandFirst)
        {
            // Another menu, or none, by now.
            closed();
        }
    }

    public void EndMenu()
    {
        Action? closed = MenuClosed;
        Menu = null;
        MenuClosed = null;
        closed?.Invoke();
    }

    public void ChangeDpi(StatusBarRect suggested)
    {
        Bounds = suggested;
        _geometry?.Invoke();
    }

    public void Place(StatusBarRect frame)
    {
        AssertNotClosed();
        if (platform.FailPlace)
        {
            throw new System.ComponentModel.Win32Exception(1400);
        }

        Placed.Add(frame);
        Bounds = frame;
        if (Resists > 0)
        {
            Resists--;
            Bounds = frame with { Bottom = frame.Bottom + 7 };
            _geometry?.Invoke();
        }
    }

    public void Apply(BarView view, BarStyle style, bool alwaysOnTop)
    {
        AssertNotClosed();
        if (platform.FailApply)
        {
            throw new InvalidOperationException("apply");
        }

        Views.Add(view);
        Style = style;
        OnTop = alwaysOnTop;
    }

    public void Show()
    {
        AssertNotClosed();
        Assert.NotEmpty(Placed);
        Assert.NotEmpty(Views);
        if (platform.FailShow)
        {
            throw new System.ComponentModel.Win32Exception(8);
        }

        if (Bounds != Placed[^1])
        {
            platform.Violations.Add("A window was shown elsewhere than at its frame.");
        }

        Shows++;
        ShownAt.Add(Bounds);
        IsShown = true;
        if (ResistsShow > 0)
        {
            ResistsShow--;
            Bounds = Placed[^1] with { Left = Placed[^1].Left + 11 };
            _geometry?.Invoke();
        }
    }

    public void Hide()
    {
        Hides++;
        if (platform.FailHide)
        {
            throw new InvalidOperationException("hide");
        }

        IsShown = false;
    }

    public void OpenMenu(BarAnchor anchor, MenuModel menu, Action<MenuCommand> command, Action closed)
    {
        AssertNotClosed();
        if (platform.Windows.Any(window => window.Menu is not null))
        {
            platform.Violations.Add("Two bar menus existed at once.");
        }

        if (!platform.FailMenu || platform.FailMenuPartly)
        {
            Menu = menu;
            MenuAnchor = anchor;
            MenuCommand = command;
            MenuClosed = closed;
        }

        if (platform.FailMenu)
        {
            throw new InvalidOperationException("menu");
        }
    }

    // As the interface says: it does not make the callbacks inert, so that a test sees who does.
    public void CloseMenu()
    {
        if (Menu is null)
        {
            return;
        }

        MenuCloseAttempts++;
        if (platform.FailMenuClose)
        {
            throw new InvalidOperationException("menu close");
        }

        EndMenu();
    }

    public void Deactivate()
    {
        IsDeactivated = true;
        if (platform.FailDeactivate)
        {
            throw new InvalidOperationException("deactivate");
        }
    }

    public void Close()
    {
        CloseAttempts++;
        Assert.False(IsClosed, "A window was closed twice.");
        if (platform.FailClose)
        {
            throw new InvalidOperationException("close");
        }

        CloseItself();
    }

    public void CloseItself()
    {
        IsClosed = true;
        IsShown = false;
        _closed?.Invoke();
    }

    private void AssertNotClosed()
    {
        if (IsClosed)
        {
            platform.Violations.Add("A closed window was used again.");
        }
    }
}

internal sealed class FakeBarSettingsWindow(FakeBarPlatform platform, StatusBarSettingsViewModel viewModel) : IStatusBarSettingsWindow
{
    private Action? _closed;

    public event Action? Closed
    {
        add => _closed += value;
        remove => _closed -= value;
    }

    public StatusBarSettingsViewModel ViewModel { get; } = viewModel;

    public int Presented { get; private set; }

    public bool IsClosed { get; private set; }

    public int Handlers => _closed?.GetInvocationList().Length ?? 0;

    public void Present()
    {
        Assert.False(IsClosed, "A closed window was used again.");
        if (platform.FailSettings)
        {
            throw new InvalidOperationException("present");
        }

        Presented++;
    }

    public void Close()
    {
        if (platform.FailSettingsClose)
        {
            throw new NotSupportedException("close");
        }

        CloseByUser();
    }

    public void CloseByUser()
    {
        IsClosed = true;
        _closed?.Invoke();
    }
}

internal static class BarConfig
{
    public static PluginId Id(string value) => PluginId.Create(value);

    // An enabled bar with these widgets: "left|center|right", each a comma-separated list of identities.
    public static StatusBarConfiguration With(string layout, StatusBarMonitorSelection? monitors = null)
    {
        string[] groups = layout.Split('|');
        ImmutableArray<PluginId> Group(int index) => index < groups.Length && groups[index].Length > 0 ? [.. groups[index].Split(',').Select(PluginId.Create)] : [];
        return new StatusBarConfiguration
        {
            IsEnabled = true,
            Layout = new StatusBarLayout(Group(0), Group(1), Group(2)),
            Monitors = monitors ?? StatusBarMonitorSelection.Primary,
        };
    }

    public static StatusBarReadResult Loaded(string layout, StatusBarMonitorSelection? monitors = null) => FakeStatusBarStore.Loaded(With(layout, monitors));
}
