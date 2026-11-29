using System.Security.Principal;

namespace TrayWisp.Desktop.Hosting;

// Prevents a second persistent Desktop host for the same Windows user in the same session: a named mutex in the session's
// Local\ namespace, named after the user's SID. It is owned by the thread that acquired it (the UI thread) and must be
// released there. It coordinates Desktop hosts only: not CLI invocations, other sessions or other users. A process of the
// same user could create the name first; that only prevents TrayWisp from starting (denial of service, not elevation).
internal sealed class SingleInstanceLock : IDisposable
{
    private readonly Mutex _mutex;
    private readonly int _owner;
    private bool _released;

    private SingleInstanceLock(Mutex mutex, bool abandoned)
    {
        _mutex = mutex;
        _owner = Environment.CurrentManagedThreadId;
        PreviousOwnerAbandoned = abandoned;
    }

    // The previous owner ended without releasing the mutex (for example it crashed). Ownership was still acquired.
    public bool PreviousOwnerAbandoned { get; }

    public static string DefaultName()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return @"Local\TrayWisp.Desktop." + (identity.User?.Value ?? "unknown-user");
    }

    // Returns the lock, or null when another host owns it now. Never waits.
    public static SingleInstanceLock? TryAcquire(string name)
    {
        var mutex = new Mutex(initiallyOwned: false, name);
        try
        {
            if (mutex.WaitOne(TimeSpan.Zero))
            {
                return new SingleInstanceLock(mutex, abandoned: false);
            }
        }
        catch (AbandonedMutexException)
        {
            // The wait succeeded and this thread owns the mutex now.
            return new SingleInstanceLock(mutex, abandoned: true);
        }

        mutex.Dispose();
        return null;
    }

    // Releases ownership; only on the owning thread (a mutex is thread-affine).
    public void Dispose()
    {
        if (_released)
        {
            return;
        }

        if (Environment.CurrentManagedThreadId != _owner)
        {
            throw new InvalidOperationException("The single-instance lock must be released on the thread that acquired it.");
        }

        _released = true;
        _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}
