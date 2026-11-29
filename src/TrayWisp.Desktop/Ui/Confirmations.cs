using TrayWisp.Desktop.Tray;

namespace TrayWisp.Desktop.Ui;

// One native confirmation window. Implemented by WpfHostUi; tests use a fake. Every member is called on the UI thread.
internal interface IConfirmationWindow
{
    // Raised when the window has closed, by the user or by Close. A closed window is never used again.
    event Action? Closed;

    // Raised when the user pressed the confirming (true) or the cancelling (false) button. The window does not close itself.
    event Action<bool>? Answered;

    void Present();

    // Returns only when the window has ended (at most one Closed was raised); throws while it may still exist.
    void Close();
}

// The host's confirmation: at most one window. It answers "yes" in one case only: the user pressed the confirming button of a
// window that had not been answered, withdrawn or cancelled, and that window then closed without a failure. Everything else
// answers "no" first and closes the window afterwards, so a window that cannot be shown or closed can never confirm anything
// later. Such a window stays owned, no other one is created meanwhile, and closing it is tried again by the next request, the
// next answer and CloseAll.
internal sealed class Confirmations(Func<ConfirmationContent, IConfirmationWindow> create, IUiDispatcher dispatcher, Action<Exception> closeFailed)
{
    private Pending? _current;

    public int Count => _current is null ? 0 : 1;

    public Task<bool> ConfirmAsync(ConfirmationContent content, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(false);
        }

        // The previous window must have ended before another one is created.
        CloseAll();
        var pending = new Pending(create(content), cancellationToken);
        pending.OnClosed = () => Ended(pending);
        pending.OnAnswered = confirmed => Answer(pending, confirmed);
        pending.Window.Closed += pending.OnClosed;
        pending.Window.Answered += pending.OnAnswered;
        _current = pending;

        // The callback only queues: it neither blocks nor touches the window on another thread. Unregister does not wait for
        // a callback that is running.
        pending.Registration = cancellationToken.UnsafeRegister(_ => dispatcher.Post(() => Withdraw(pending)), null);
        try
        {
            pending.Window.Present();
        }
        catch
        {
            // Not (fully) shown: the action fails with this failure, and the window must not be answerable later.
            Withdraw(pending);
            throw;
        }

        return pending.Result.Task;
    }

    // Answers "no" and closes the window. A failure is thrown, and the window stays owned.
    public void CloseAll()
    {
        if (_current is { } pending)
        {
            Complete(pending, confirmed: false);
            Close(pending);
        }
    }

    // As CloseAll, for this window only; a failure is reported.
    private void Withdraw(Pending pending)
    {
        Complete(pending, confirmed: false);
        if (!ReferenceEquals(_current, pending))
        {
            return;
        }

        try
        {
            Close(pending);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            closeFailed(exception);
        }
    }

    private void Answer(Pending pending, bool confirmed)
    {
        if (pending.Answering)
        {
            // Pressed again while the first press closes the window: that one decides.
            return;
        }

        bool ended = false;
        pending.Answering = true;
        try
        {
            Close(pending);
            ended = true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            closeFailed(exception);
        }
        finally
        {
            pending.Answering = false;
            Complete(pending, confirmed && ended);
        }
    }

    // The window ended. While an answer is closing it, Answer decides; otherwise the user closed it, which is a "no".
    private void Ended(Pending pending)
    {
        Release(pending);
        if (!pending.Answering)
        {
            Complete(pending, confirmed: false);
        }
    }

    private void Close(Pending pending)
    {
        pending.Window.Close();
        Release(pending);
    }

    private void Release(Pending pending)
    {
        if (ReferenceEquals(_current, pending))
        {
            _current = null;
            pending.Window.Closed -= pending.OnClosed;
            pending.Window.Answered -= pending.OnAnswered;
        }
    }

    // The first answer stands.
    private static void Complete(Pending pending, bool confirmed)
    {
        pending.Registration.Unregister();
        pending.Result.TrySetResult(confirmed && !pending.Token.IsCancellationRequested);
    }

    private sealed class Pending(IConfirmationWindow window, CancellationToken token)
    {
        public IConfirmationWindow Window { get; } = window;

        public CancellationToken Token { get; } = token;

        public TaskCompletionSource<bool> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenRegistration Registration { get; set; }

        public Action? OnClosed { get; set; }

        public Action<bool>? OnAnswered { get; set; }

        public bool Answering { get; set; }
    }
}
