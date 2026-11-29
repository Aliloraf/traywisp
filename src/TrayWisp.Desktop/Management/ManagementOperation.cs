using System.Diagnostics.CodeAnalysis;
using TrayWisp.Core.Plugins;

namespace TrayWisp.Desktop.Management;

internal enum ManagementOperationKind
{
    ReviewSource,
    ReadHistory,
    Approve,
    Revoke,
    CheckApproval,
    EnablePlugin,
    DisablePlugin,
    ReloadPreferences,
    SaveStatusBar,
    ReloadStatusBar,
}

internal enum ManagementPhase
{
    // Waiting for the user's confirmation. Nothing has been changed, and cancelling changes nothing.
    Confirming,

    // Working on the thread pool. A change may be committed at any moment, whether or not it is cancelled.
    Working,
}

// One management operation, bound to the identity and request that started it, with its own cancellation. The source exists
// before the work is dispatched; it is released exactly once, when the operation has ended and no delivery of its cancellation
// is running. Thread-safe; Cancel never blocks and never throws, and runs callbacks on the thread pool.
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The source is released by End, when nothing uses it any more; a caller could not know when that is.")]
internal sealed class ManagementOperation
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _source = new();
    private Task _delivery = Task.CompletedTask;
    private bool _cancelled;
    private bool _delivering;
    private bool _ended;
    private bool _released;
    private volatile bool _cancellationFailed;

    public ManagementOperation(ManagementOperationKind kind, PluginId? plugin, ManagementPhase phase)
    {
        Kind = kind;
        Plugin = plugin;
        Phase = phase;
        Token = _source.Token;
    }

    public ManagementOperationKind Kind { get; }

    // The plugin the operation is about, whatever is selected later; null when it is about no single plugin.
    public PluginId? Plugin { get; }

    // The scheduler's tracking of the plugin that a review, or the approval of one, belongs to; null for anything else.
    public long? TrackingInstance { get; init; }

    // UI thread only.
    public ManagementPhase Phase { get; set; }

    // A newer request of the user contradicts this operation (a disable of the plugin whose enabling is being saved): whatever
    // was committed, the operation applies nothing. Never unset. UI thread only.
    public bool IsSuperseded { get; set; }

    public CancellationToken Token { get; }

    public bool IsCancelled
    {
        get
        {
            lock (_gate)
            {
                return _cancelled;
            }
        }
    }

    // A callback of the token threw while the cancellation was delivered.
    public bool CancellationFailed => _cancellationFailed;

    // For tests: the source has been disposed.
    public bool IsReleased
    {
        get
        {
            lock (_gate)
            {
                return _released;
            }
        }
    }

    // Completes when a delivery of the cancellation, if any, has ended. Never faults.
    public Task Delivery
    {
        get
        {
            lock (_gate)
            {
                return _delivery;
            }
        }
    }

    public void Cancel()
    {
        lock (_gate)
        {
            if (_cancelled || _ended)
            {
                return;
            }

            _cancelled = true;
            _delivering = true;
            _delivery = DeliverAsync();
        }
    }

    // The operation's work has ended: nothing uses the token any more.
    public void End()
    {
        lock (_gate)
        {
            _ended = true;
            TryRelease();
        }
    }

    private async Task DeliverAsync()
    {
        try
        {
            await _source.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _cancellationFailed = true;
        }
        finally
        {
            lock (_gate)
            {
                _delivering = false;
                TryRelease();
            }
        }
    }

    // As the scheduler does: the event of a cancelled source (allocated by a wait of the trust or preference store) is closed
    // explicitly, because Dispose does not close it after a CancelAsync that found no callback.
    private void TryRelease()
    {
        if (!_ended || _delivering || _released)
        {
            return;
        }

        _released = true;
        if (_cancelled)
        {
            Token.WaitHandle.Dispose();
        }

        _source.Dispose();
    }
}
