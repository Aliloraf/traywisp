using TrayWisp.Desktop.Tray;

namespace TrayWisp.Desktop.Ui;

// One native information window. Implemented by WpfHostUi; tests use a fake. Every member is called on the UI thread.
internal interface IInformationWindow
{
    // Raised when the window has closed, by the user or by Close. A closed window is never used again.
    event Action? Closed;

    // Replaces everything the window shows.
    void SetContent(InfoContent content);

    // Shows the window, or brings it to the front.
    void Present();

    // Returns only when the window has ended (at most one Closed was raised); throws while it may still exist.
    void Close();
}

// The host's information windows: at most one per InformationKind (so at most three), reused for whatever is asked next and
// never one per plugin, however many plugin identities come and go. Nothing is kept about a window's earlier content or
// about a closed window: the only references are the current windows and the one Closed handler each of them has. A window is
// owned until it has ended (Close returned, or Closed was raised): one that could not be closed keeps its place, is reused by
// the next request of its kind, and is closed by the next attempt, so failures never add windows.
internal sealed class InformationWindows(Func<IInformationWindow> create, Action<Exception>? closeFailed = null)
{
    private readonly Dictionary<InformationKind, (IInformationWindow Window, Action Handler)> _windows = [];

    public int Count => _windows.Count;

    public void Show(InformationKind kind, InfoContent content)
    {
        if (!_windows.TryGetValue(kind, out (IInformationWindow Window, Action Handler) current))
        {
            IInformationWindow window = create();
            current = (window, () => Forget(kind, window));
            window.Closed += current.Handler;
            _windows.Add(kind, current);
        }

        try
        {
            current.Window.SetContent(content);
            current.Window.Present();
        }
        catch
        {
            // A window that cannot be shown is closed, and the next request creates another one. If it cannot be closed
            // either, it stays owned. The caller gets the presentation's failure; the one of the cleanup is reported.
            try
            {
                Release(kind, current.Window);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                closeFailed?.Invoke(exception);
            }

            throw;
        }
    }

    // Closes every window, each independently of the others; the first failure is thrown after all were attempted. A window
    // that could not be closed stays owned, for another call.
    public void CloseAll()
    {
        Exception? failure = null;
        foreach ((InformationKind kind, (IInformationWindow window, _)) in _windows.ToList())
        {
            try
            {
                Release(kind, window);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                failure ??= exception;
            }
        }

        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }
    }

    // Closes the window unless it has already ended. It is forgotten when it has ended: by its Closed event, or here once
    // Close has returned, never before.
    private void Release(InformationKind kind, IInformationWindow window)
    {
        if (Owns(kind, window))
        {
            window.Close();
            Forget(kind, window);
        }
    }

    private bool Owns(InformationKind kind, IInformationWindow window) =>
        _windows.TryGetValue(kind, out (IInformationWindow Window, Action Handler) current) && ReferenceEquals(current.Window, window);

    private void Forget(InformationKind kind, IInformationWindow window)
    {
        if (Owns(kind, window))
        {
            window.Closed -= _windows[kind].Handler;
            _windows.Remove(kind);
        }
    }
}
