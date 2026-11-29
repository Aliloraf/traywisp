using System.Collections.Immutable;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.Tests.Scheduling;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// A UI thread stand-in: posted work runs only when the test pumps it, so the order of deliveries is deterministic.
internal sealed class ManualDispatcher : IUiDispatcher
{
    private readonly object _gate = new();
    private readonly Queue<Action> _queue = new();

    public int Pending
    {
        get
        {
            lock (_gate)
            {
                return _queue.Count;
            }
        }
    }

    public void Post(Action action)
    {
        lock (_gate)
        {
            _queue.Enqueue(action);
        }
    }

    // Runs everything queued so far, including work queued while running.
    public int RunAll()
    {
        int ran = 0;
        while (true)
        {
            Action? next;
            lock (_gate)
            {
                if (!_queue.TryDequeue(out next))
                {
                    return ran;
                }
            }

            next();
            ran++;
        }
    }
}

// A SynchronizationContext whose posts run when the test pumps them (for the native adapter tests).
internal sealed class ManualSynchronizationContext : SynchronizationContext
{
    private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();

    public int Pending => _queue.Count;

    public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));

    public void RunAll()
    {
        while (_queue.TryDequeue(out (SendOrPostCallback Callback, object? State) next))
        {
            next.Callback(next.State);
        }
    }
}

internal sealed class FakeTrayIcon(FakeTrayShell shell, string key, Func<MenuModel> menu, Action<MenuCommand> command) : ITrayIcon
{
    public string Key { get; } = key;

    public List<(IconVisual Visual, string ToolTip)> Updates { get; } = [];

    public bool Disposed { get; private set; }

    public bool Deactivated { get; private set; }

    public int UpdateAttempts { get; private set; }

    public (IconVisual Visual, string ToolTip) Current => Updates[^1];

    // What the user sees when opening the menu now.
    public MenuModel OpenMenu() => menu();

    // A click as the native adapter delivers it: ignored once the icon is deactivated or disposed.
    public void Click(MenuCommand menuCommand)
    {
        if (!Disposed && !Deactivated)
        {
            command(menuCommand);
        }
    }

    // A click delivered regardless of the icon's state, as a late native callback might be.
    public void LateClick(MenuCommand menuCommand) => command(menuCommand);

    public void Update(IconVisual visual, string toolTip)
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        Assert.True(toolTip.Length <= TrayPresenter.MaxToolTipLength, "A tooltip longer than the native limit was passed.");
        UpdateAttempts++;
        if (shell.FailUpdates || shell.FailUpdate?.Invoke(Key) == true)
        {
            throw new System.ComponentModel.Win32Exception(5);
        }

        Updates.Add((visual, toolTip));
    }

    // Inert even when the native step fails, as the adapter guarantees.
    public void Deactivate()
    {
        Deactivated = true;
        if (shell.FailDeactivate?.Invoke(Key) == true)
        {
            throw new InvalidOperationException("menu");
        }
    }

    public void Dispose()
    {
        Assert.False(Disposed, "An icon was disposed twice.");
        if (shell.FailDispose?.Invoke(Key) == true)
        {
            throw new System.ComponentModel.Win32Exception(6);
        }

        Disposed = true;
    }
}

// The notification area stand-in. Records every icon ever created, so leaks and duplicates are observable.
internal sealed class FakeTrayShell : ITrayShell
{
    public event Action? NotificationAreaRestarted;

    public List<FakeTrayIcon> Created { get; } = [];

    public List<(string Title, string Text, NotificationKind Kind)> Notifications { get; } = [];

    // When set, creating an icon with a key for which it returns true fails as the shell might.
    public Func<string, bool>? FailCreate { get; set; }

    public bool FailUpdates { get; set; }

    // The same, per icon key.
    public Func<string, bool>? FailUpdate { get; set; }

    public Func<string, bool>? FailDeactivate { get; set; }

    public Func<string, bool>? FailDispose { get; set; }

    public bool Disposed { get; private set; }

    public IEnumerable<FakeTrayIcon> Live => Created.Where(icon => !icon.Disposed);

    public FakeTrayIcon Host => Live.Single(icon => icon.Key == TrayHost.HostIconKey);

    public FakeTrayIcon Plugin(string id) => Live.Single(icon => icon.Key == "plugin:" + id);

    public ITrayIcon CreateIcon(string key, Func<MenuModel> menu, Action<MenuCommand> command)
    {
        if (FailCreate?.Invoke(key) == true)
        {
            throw new System.ComponentModel.Win32Exception(1400);
        }

        var icon = new FakeTrayIcon(this, key, menu, command);
        Created.Add(icon);
        return icon;
    }

    public void ShowNotification(string title, string text, NotificationKind kind) => Notifications.Add((title, text, kind));

    public void RaiseRestart() => NotificationAreaRestarted?.Invoke();

    public void Dispose() => Disposed = true;
}

// Confirmation and information windows. A confirmation stays pending until the test answers it.
internal sealed class FakeHostUi : IHostUi
{
    private TaskCompletionSource<bool>? _pending;

    public List<ConfirmationContent> Confirmations { get; } = [];

    public List<(InformationKind Kind, InfoContent Content)> Information { get; } = [];

    // Runs in the confirmation's cancellation callback: a test makes it block or throw.
    public Action? ConfirmationCancelled { get; set; }

    public bool FailCloseAll { get; set; }

    public int Closed { get; private set; }

    public bool IsConfirmationOpen => _pending is { Task.IsCompleted: false };

    public ConfirmationContent LastConfirmation => Confirmations[^1];

    public Task<bool> ConfirmAsync(ConfirmationContent content, CancellationToken cancellationToken)
    {
        Assert.False(IsConfirmationOpen, "Two confirmations were open at once.");
        Confirmations.Add(content);
        var pending = new TaskCompletionSource<bool>();
        cancellationToken.Register(() =>
        {
            ConfirmationCancelled?.Invoke();
            pending.TrySetResult(false);
        });
        _pending = pending;
        return pending.Task;
    }

    public void Answer(bool confirmed) => _pending!.TrySetResult(confirmed);

    public void ShowInformation(InformationKind kind, InfoContent content) => Information.Add((kind, content));

    public void CloseAll()
    {
        Closed++;
        if (FailCloseAll)
        {
            throw new InvalidOperationException("window");
        }

        _pending?.TrySetResult(false);
    }
}

internal sealed class FakeUrlLauncher : IUrlLauncher
{
    private readonly List<string> _opened = [];

    public bool Fail { get; set; }

    // When set, TryOpen records the call and then blocks until the test releases it, as a hung shell might.
    public Gate? Gate { get; set; }

    // When set, TryOpen records the call and then throws.
    public Exception? Throw { get; set; }

    public ImmutableArray<string> Opened
    {
        get
        {
            lock (_opened)
            {
                return [.. _opened];
            }
        }
    }

    public bool TryOpen(ValidatedUrl url, out string? problem)
    {
        problem = Fail ? "Windows error 1155" : null;
        if (!Fail)
        {
            lock (_opened)
            {
                _opened.Add(url.Value);
            }
        }

        Gate?.Wait(CancellationToken.None);
        if (Throw is { } exception)
        {
            throw exception;
        }

        return !Fail;
    }
}
