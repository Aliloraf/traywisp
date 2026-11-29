using TrayWisp.Core.Plugins;
using TrayWisp.Core.Trust;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Diagnostics;
using TrayWisp.Runtime.Preferences;
using TrayWisp.Runtime.Trust;

namespace TrayWisp.Desktop.Management;

// Everything management does to the trust store, the preferences and the file system, for the host's one plugin root. Every
// member blocks and is called on the thread pool only. Tests use a fake.
internal interface IManagementServices
{
    PluginSourceReview ReviewSource(PluginId id, CancellationToken cancellationToken);

    PluginApprovalResult Approve(PluginId id, ContentFingerprint reviewed, CancellationToken cancellationToken);

    PluginRevocationResult Revoke(PluginId id, CancellationToken cancellationToken);

    PluginTrustDecision CheckTrust(PluginId id, CancellationToken cancellationToken);

    PreferenceReadResult ReadPreferences(CancellationToken cancellationToken);

    PreferenceWriteResult SavePreference(PluginId id, bool enabled, CancellationToken cancellationToken);

    RunHistoryReadResult ReadHistory(CancellationToken cancellationToken);
}

// The production services: the host's one trust service (the one its scheduler and engine use), its preference store and a
// read-only view of the CLI's run history. No subprocess, no second trust service.
internal sealed class HostManagementServices(PluginTrustService trust, PluginPreferenceStore preferences, PluginRunHistory history, string root) : IManagementServices
{
    public PluginTrustService Trust { get; } = trust;

    public PluginSourceReview ReviewSource(PluginId id, CancellationToken cancellationToken) => Trust.ReviewSource(root, id, cancellationToken);

    public PluginApprovalResult Approve(PluginId id, ContentFingerprint reviewed, CancellationToken cancellationToken) => Trust.Approve(root, id, reviewed, cancellationToken);

    public PluginRevocationResult Revoke(PluginId id, CancellationToken cancellationToken) => Trust.Revoke(root, id, cancellationToken);

    public PluginTrustDecision CheckTrust(PluginId id, CancellationToken cancellationToken) => Trust.CheckTrust(root, id, cancellationToken);

    public PreferenceReadResult ReadPreferences(CancellationToken cancellationToken) => preferences.Read(root, cancellationToken);

    public PreferenceWriteResult SavePreference(PluginId id, bool enabled, CancellationToken cancellationToken) => preferences.SetEnabled(root, id, enabled, cancellationToken);

    public RunHistoryReadResult ReadHistory(CancellationToken cancellationToken) => history.Read(PluginRunHistory.MaxRecords, cancellationToken);
}

// The management windows: at most one management window and one management confirmation, apart from the tray's own windows.
// Every member is called on the UI thread.
internal interface IManagementUi
{
    IManagementWindow CreateWindow(ManagementViewModel viewModel);

    // Completes with true only when the user explicitly confirmed; closing, cancelling or the token give false.
    Task<bool> ConfirmAsync(ConfirmationContent content, CancellationToken cancellationToken);

    // Closes a pending confirmation, answering "no"; a failure is thrown, and the window stays owned.
    void CloseConfirmation();
}

// The management window. Every member is called on the UI thread.
internal interface IManagementWindow
{
    // Raised when the window has closed, by the user or by Close. A closed window is never used again.
    event Action? Closed;

    // Shows the window, or brings it to the front.
    void Present();

    // Returns only when the window has ended (at most one Closed was raised); throws while it may still exist.
    void Close();
}

// What the host needs to offer plugin management.
internal sealed record ManagementSetup(IManagementServices Services, IManagementUi Ui, PreferenceReadResult Preferences);
