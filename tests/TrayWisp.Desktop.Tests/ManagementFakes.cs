using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Core.Trust;
using TrayWisp.Desktop.Management;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Diagnostics;
using TrayWisp.Runtime.Preferences;
using TrayWisp.Runtime.Tests.Scheduling;
using TrayWisp.Runtime.Trust;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// The trust store, preferences and history as management sees them, on the scheduler's fake trust store. Every plugin has a
// source (in memory); an approval succeeds only for the fingerprint of the current source, as the real service guarantees.
internal sealed class FakeManagementServices(SchedulerHarness scheduling) : IManagementServices
{
    private readonly Lock _lock = new();
    private readonly Dictionary<PluginId, byte[]> _sources = [];
    private readonly List<string> _calls = [];
    private readonly HashSet<int> _threads = [];
    private readonly HashSet<PluginId> _disabled = [];

    // The calls made so far, in order: "Review a.ps1", "Approve a.ps1", ...
    public ImmutableArray<string> Calls
    {
        get
        {
            lock (_lock)
            {
                return [.. _calls];
            }
        }
    }

    public ImmutableArray<int> Threads
    {
        get
        {
            lock (_lock)
            {
                return [.. _threads];
            }
        }
    }

    public int Count(string call) => Calls.Count(item => item.StartsWith(call + " ", StringComparison.Ordinal));

    // The calls complete although they were cancelled, as work that had already been committed (or ignores its token) does.
    public bool IgnoreCancellation { get; set; }

    // Gates block the named call until released. A "result" gate blocks after the change has been committed.
    public Gate? ReviewGate { get; set; }

    public Gate? ApproveGate { get; set; }

    public Gate? ApproveResultGate { get; set; }

    public Gate? RevokeGate { get; set; }

    public Gate? SaveGate { get; set; }

    public Gate? HistoryGate { get; set; }

    public Func<PluginId, PluginSourceReview>? ReviewResult { get; set; }

    public Func<PluginApprovalStatus?>? ApproveFails { get; set; }

    public bool ApproveInvalidates { get; set; }

    public Func<Exception?>? ApproveThrows { get; set; }

    public PluginRevocationStatus? RevokeFails { get; set; }

    public PreferenceWriteStatus? SaveFails { get; set; }

    public Func<Exception?>? SaveThrows { get; set; }

    public PreferenceReadResult Preferences { get; set; } = Loaded();

    public RunHistoryReadResult History { get; set; } = new(RunHistoryReadStatus.NoHistory, [], 0, diagnostic: null);

    // The preferences saved so far, as the real store would keep them.
    public ImmutableArray<PluginId> SavedDisabled
    {
        get
        {
            lock (_lock)
            {
                return [.. _disabled.Order()];
            }
        }
    }

    public CancellationToken LastToken { get; private set; }

    public static PreferenceReadResult Loaded(params string[] disabled) =>
        new(PreferenceReadStatus.Loaded, PluginEnablement.Except(disabled.Select(PluginId.Create)), diagnostic: null);

    public static PreferenceReadResult Corrupt() =>
        new(PreferenceReadStatus.Corrupt, PluginEnablement.AllDisabled, new StorageDiagnostic(PluginDiagnosticSeverity.Error, StorageDiagnosticCode.PreferencesCorrupt, "not valid"));

    public void SetSource(string id, string source) => SetSource(id, Encoding.UTF8.GetBytes(source));

    public void SetSource(string id, byte[] source)
    {
        lock (_lock)
        {
            _sources[PluginId.Create(id)] = source;
        }
    }

    public void ReleaseAll()
    {
        foreach (Gate? gate in new[] { ReviewGate, ApproveGate, ApproveResultGate, RevokeGate, SaveGate, HistoryGate })
        {
            gate?.Release();
        }
    }

    public PluginSourceReview ReviewSource(PluginId id, CancellationToken cancellationToken)
    {
        Enter("Review " + id.Value, cancellationToken);
        byte[] bytes = Source(id);
        ReviewGate?.Wait(cancellationToken);
        ThrowIfCancelled(cancellationToken);
        return ReviewResult?.Invoke(id) ?? Review(id, bytes);
    }

    public PluginApprovalResult Approve(PluginId id, ContentFingerprint reviewed, CancellationToken cancellationToken)
    {
        Enter($"Approve {id.Value} {reviewed.Value}", cancellationToken);
        ApproveGate?.Wait(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (ApproveThrows?.Invoke() is { } exception)
        {
            throw exception;
        }

        PluginTrustKey key = Key(id);
        if (ApproveFails?.Invoke() is { } status)
        {
            if (ApproveInvalidates)
            {
                scheduling.Ops.Revoke(id.Value);
            }

            return new PluginApprovalResult(status, key, current: null, approval: null, ApproveInvalidates, [new TrustDiagnostic(PluginDiagnosticSeverity.Error, TrustDiagnosticCode.StoreWriteFailed, "failed")]);
        }

        if (Fingerprint(Source(id)) != reviewed)
        {
            return new PluginApprovalResult(PluginApprovalStatus.FingerprintMismatch, key, current: null, approval: null, approvalInvalidated: false, [new TrustDiagnostic(PluginDiagnosticSeverity.Error, TrustDiagnosticCode.FingerprintMismatch, "changed")]);
        }

        PluginApprovalIdentity identity = scheduling.Ops.Approve(id.Value);
        ApproveResultGate?.Wait(CancellationToken.None);
        return new PluginApprovalResult(PluginApprovalStatus.Approved, key, current: null, new PluginApproval(key, reviewed, identity.Generation, DateTimeOffset.UnixEpoch), approvalInvalidated: false, []);
    }

    public PluginRevocationResult Revoke(PluginId id, CancellationToken cancellationToken)
    {
        Enter("Revoke " + id.Value, cancellationToken);
        RevokeGate?.Wait(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (RevokeFails is { } status)
        {
            return new PluginRevocationResult(status, Key(id), revoked: null, [new TrustDiagnostic(PluginDiagnosticSeverity.Error, TrustDiagnosticCode.StoreWriteFailed, "failed")]);
        }

        bool existed = scheduling.Ops.ApprovalOf(id.Value) is not null;
        scheduling.Ops.Revoke(id.Value);
        return new PluginRevocationResult(existed ? PluginRevocationStatus.Revoked : PluginRevocationStatus.NotApproved, Key(id), revoked: null, []);
    }

    public PluginTrustDecision CheckTrust(PluginId id, CancellationToken cancellationToken)
    {
        Enter("Check " + id.Value, cancellationToken);
        return scheduling.Ops.CheckTrust(scheduling.Root, id, cancellationToken);
    }

    public PreferenceReadResult ReadPreferences(CancellationToken cancellationToken)
    {
        Enter("ReadPreferences", cancellationToken);
        SaveGate?.Wait(cancellationToken);
        ThrowIfCancelled(cancellationToken);
        return Preferences;
    }

    public PreferenceWriteResult SavePreference(PluginId id, bool enabled, CancellationToken cancellationToken)
    {
        Enter($"Save {id.Value} {enabled}", cancellationToken);
        SaveGate?.Wait(cancellationToken);
        ThrowIfCancelled(cancellationToken);
        if (SaveThrows?.Invoke() is { } exception)
        {
            throw exception;
        }

        if (SaveFails is { } status)
        {
            return new PreferenceWriteResult(status, new StorageDiagnostic(PluginDiagnosticSeverity.Error, StorageDiagnosticCode.PreferencesWriteFailed, "failed"));
        }

        lock (_lock)
        {
            bool changed = enabled ? _disabled.Remove(id) : _disabled.Add(id);
            return new PreferenceWriteResult(changed ? PreferenceWriteStatus.Saved : PreferenceWriteStatus.Unchanged, diagnostic: null);
        }
    }

    public RunHistoryReadResult ReadHistory(CancellationToken cancellationToken)
    {
        Enter("History", cancellationToken);
        HistoryGate?.Wait(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return History;
    }

    public static ContentFingerprint Fingerprint(byte[] source) => ContentFingerprint.FromHash(SHA256.HashData(source));

    public PluginSourceReview Review(PluginId id, byte[] bytes)
    {
        PluginSourceText text = PluginSourceText.Create(bytes, PluginFileNameParser.Parse(id.FileName).FileName!.Language);
        return new PluginSourceReview(
            text.IsDisplayable ? PluginSourceReviewStatus.Reviewable : PluginSourceReviewStatus.NotReviewable,
            Key(id),
            new PluginFingerprint(Key(id), Fingerprint(bytes), bytes.Length),
            @"C:\plugins\" + id.Value.Replace('/', '\\'),
            text,
            text.IsDisplayable ? [] : [new TrustDiagnostic(PluginDiagnosticSeverity.Warning, TrustDiagnosticCode.SourceNotReviewable, "cannot be shown")]);
    }

    private byte[] Source(PluginId id)
    {
        lock (_lock)
        {
            return _sources.GetValueOrDefault(id) ?? Encoding.UTF8.GetBytes("source of " + id.Value);
        }
    }

    private void ThrowIfCancelled(CancellationToken cancellationToken)
    {
        if (!IgnoreCancellation)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private void Enter(string call, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _calls.Add(call);
            _threads.Add(Environment.CurrentManagedThreadId);
            LastToken = cancellationToken;
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    private PluginTrustKey Key(PluginId id) => new(scheduling.Root, id);
}

// The management window and its confirmation. A confirmation stays pending until the test answers it.
internal sealed class FakeManagementUi : IManagementUi
{
    private TaskCompletionSource<bool>? _pending;

    public List<FakeManagementWindow> Windows { get; } = [];

    public List<ConfirmationContent> Confirmations { get; } = [];

    public ConfirmationContent LastConfirmation => Confirmations[^1];

    public bool IsConfirmationOpen => _pending is { Task.IsCompleted: false };

    // The user's answer arrives although the confirmation was withdrawn.
    public bool IgnoreCancellation { get; set; }

    public bool FailCreate { get; set; }

    public bool FailPresent { get; set; }

    public bool FailClose { get; set; }

    public bool FailCloseConfirmation { get; set; }

    public int ConfirmationCloses { get; private set; }

    // Runs in the confirmation's cancellation callback: a test makes it throw.
    public Action? ConfirmationCancelled { get; set; }

    public IEnumerable<FakeManagementWindow> Live => Windows.Where(window => !window.IsClosed);

    public IManagementWindow CreateWindow(ManagementViewModel viewModel)
    {
        if (FailCreate)
        {
            throw new InvalidOperationException("create");
        }

        var window = new FakeManagementWindow(this, viewModel);
        Windows.Add(window);
        Assert.True(Live.Count() <= 1, "Two management windows existed at once.");
        return window;
    }

    public Task<bool> ConfirmAsync(ConfirmationContent content, CancellationToken cancellationToken)
    {
        Assert.False(IsConfirmationOpen, "Two management confirmations were open at once.");
        Confirmations.Add(content);
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        cancellationToken.Register(() =>
        {
            if (!IgnoreCancellation)
            {
                pending.TrySetResult(false);
            }

            ConfirmationCancelled?.Invoke();
        });
        _pending = pending;
        return pending.Task;
    }

    public void Answer(bool confirmed) => _pending!.TrySetResult(confirmed);

    public void CloseConfirmation()
    {
        ConfirmationCloses++;
        if (FailCloseConfirmation)
        {
            throw new NotSupportedException("confirmation");
        }

        _pending?.TrySetResult(false);
    }
}

internal sealed class FakeManagementWindow(FakeManagementUi ui, ManagementViewModel viewModel) : IManagementWindow
{
    private Action? _closed;

    public event Action? Closed
    {
        add => _closed += value;
        remove => _closed -= value;
    }

    public ManagementViewModel ViewModel { get; } = viewModel;

    public int Handlers => _closed?.GetInvocationList().Length ?? 0;

    public int Presented { get; private set; }

    public int CloseAttempts { get; private set; }

    public bool IsClosed { get; private set; }

    public void Present()
    {
        Assert.False(IsClosed, "A closed window was used again.");
        if (ui.FailPresent)
        {
            throw new InvalidOperationException("present");
        }

        Presented++;
    }

    public void Close()
    {
        CloseAttempts++;
        if (ui.FailClose)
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
