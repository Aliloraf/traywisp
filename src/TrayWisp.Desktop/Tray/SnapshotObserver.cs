using TrayWisp.Runtime.Scheduling;

namespace TrayWisp.Desktop.Tray;

// Follows the scheduler's snapshots on a background task and hands the latest one to the UI thread. Coalesced: at most one
// delivery is queued on the dispatcher at any time, and it applies whatever snapshot is the latest when it runs, never a
// queue of intermediate revisions. After Stop, a delivery that was already queued applies nothing.
internal sealed class SnapshotObserver(PluginScheduler scheduler, IUiDispatcher dispatcher, Action<PluginSchedulerSnapshot> apply, Action<Exception>? failed = null) : IDisposable
{
    private PluginSchedulerSnapshot? _latest;
    private int _queued;
    private volatile bool _stopped;
    private bool _stopRequested;
    private CancellationTokenSource? _cancellation;
    private Task _loop = Task.CompletedTask;

    // Dispatcher posts made so far (for tests: bounded by the number of deliveries, not by the number of revisions).
    public int Posts => Volatile.Read(ref _posts);

    private int _posts;

    public void Start()
    {
        _cancellation = new CancellationTokenSource();
        _loop = RunAsync(_cancellation.Token);
    }

    // Stops delivering (on the UI thread: a queued delivery then does nothing) and waits for the background loop to end.
    public async Task StopAsync()
    {
        _stopped = true;
        if (_stopRequested || _cancellation is not { } cancellation)
        {
            return;
        }

        // From here on only this call releases the source, when neither the delivery of its cancellation nor the loop uses it.
        _stopRequested = true;
        await cancellation.CancelAsync().ConfigureAwait(false);

        // Never throws: cancellation is the loop's expected end, and a failure has been reported (RunAsync).
        await _loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        cancellation.Dispose();
    }

    // Stops delivering. Releases the cancellation source only when StopAsync was never called and the loop has ended.
    public void Dispose()
    {
        _stopped = true;
        if (!_stopRequested && _cancellation is not null && _loop.IsCompleted)
        {
            _cancellation.Dispose();
            _cancellation = null;
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        // Never on the UI thread: waiting and the hand-off run on the thread pool.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            PluginSchedulerSnapshot snapshot = scheduler.Snapshot;
            Deliver(snapshot);
            while (!cancellationToken.IsCancellationRequested)
            {
                snapshot = await scheduler.WaitForChangeAsync(snapshot.Revision, cancellationToken).ConfigureAwait(false);
                Deliver(snapshot);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The wait was cancelled: the expected end.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && failed is not null)
        {
            // Nothing follows the scheduler any more: reported at once, not only when the host stops.
            failed(exception);
            throw;
        }
    }

    private void Deliver(PluginSchedulerSnapshot snapshot)
    {
        Volatile.Write(ref _latest, snapshot);
        if (Interlocked.Exchange(ref _queued, 1) == 0)
        {
            Interlocked.Increment(ref _posts);
            dispatcher.Post(Drain);
        }
    }

    // On the UI thread. The flag is cleared before the latest snapshot is read, so a snapshot written after the read queues
    // another delivery.
    private void Drain()
    {
        Interlocked.Exchange(ref _queued, 0);
        PluginSchedulerSnapshot? snapshot = Volatile.Read(ref _latest);
        if (!_stopped && snapshot is not null)
        {
            apply(snapshot);
        }
    }
}
