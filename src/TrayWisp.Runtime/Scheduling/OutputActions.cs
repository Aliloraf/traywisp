using System.Collections.Immutable;
using TrayWisp.Core.Execution;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Core.Trust;
using TrayWisp.Runtime.Execution;

namespace TrayWisp.Runtime.Scheduling;

/// <summary>
/// The provenance of one output action: the exact menu item of the exact published output that produced it, with the
/// plugin identity, approval identity, run and lifecycle revision of that publication. A binding is created only from a
/// <see cref="ScheduledPlugin"/> of a scheduler snapshot, and it is not a permission: every activation checks, against the
/// scheduler's current state, that the binding still describes the plugin's current published output, and makes an
/// authoritative trust check of <see cref="Approval"/>. See docs/output-actions.md.
/// </summary>
public sealed class OutputActionBinding
{
    private OutputActionBinding(ScheduledPlugin plugin, PublishedPluginOutput output, MenuItem item)
    {
        PluginId = plugin.Id;
        LifecycleRevision = plugin.LifecycleRevision;
        PublishedOutput = output;
        Item = item;
        Action = item.Action!;
    }

    /// <summary>The producing plugin.</summary>
    public PluginId PluginId { get; }

    /// <summary>The approval identity the producing run was authorized under and its output verified against.</summary>
    public PluginApprovalIdentity Approval => PublishedOutput.Approval;

    /// <summary>The run that produced the output.</summary>
    public long RunId => PublishedOutput.RunId;

    /// <summary>The plugin's <see cref="ScheduledPlugin.LifecycleRevision"/> when the output was observed.</summary>
    public long LifecycleRevision { get; }

    /// <summary>The menu item (or header title item) whose action this is, as an object of that output.</summary>
    public MenuItem Item { get; }

    /// <summary>The inert action request of <see cref="Item"/>.</summary>
    public OutputAction Action { get; }

    // The publication itself: a binding is current only while the plugin's published output is this very object.
    internal PublishedPluginOutput PublishedOutput { get; }

    /// <summary>
    /// Binds the action of <paramref name="item"/> to the published output of <paramref name="plugin"/>. Returns
    /// <see langword="null"/> when the plugin has no published output, the item has no action, or the item is not an object
    /// of that output (a header title or a menu node at any depth).
    /// </summary>
    public static OutputActionBinding? Create(ScheduledPlugin plugin, MenuItem item)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        ArgumentNullException.ThrowIfNull(item);
        if (plugin.Output is not { } output || item.Action is null || !Contains(output.Output, item))
        {
            return null;
        }

        return new OutputActionBinding(plugin, output, item);
    }

    // Whether the item is one of the output's own objects (compared by reference). The output is bounded by the parser's
    // node limits, so the walk is bounded too.
    internal static bool Contains(PluginOutput output, MenuItem item)
    {
        foreach (OutputTitle title in output.Titles)
        {
            if (ReferenceEquals(title.Item, item))
            {
                return true;
            }
        }

        var pending = new Stack<ImmutableArray<MenuNode>>();
        pending.Push(output.Items);
        while (pending.Count > 0)
        {
            foreach (MenuNode node in pending.Pop())
            {
                if (node is MenuItem menuItem)
                {
                    if (ReferenceEquals(menuItem, item))
                    {
                        return true;
                    }

                    if (!menuItem.Children.IsEmpty)
                    {
                        pending.Push(menuItem.Children);
                    }
                }
            }
        }

        return false;
    }
}

/// <summary>Whether an <see cref="OutputActionBinding"/> still describes the producing plugin's current state.</summary>
public enum OutputActionBindingStatus
{
    /// <summary>
    /// The plugin is tracked and eligible, its lifecycle revision is unchanged, and its current published output is exactly
    /// the bound publication (same object, so the same run and approval identity).
    /// </summary>
    Current,

    /// <summary>The scheduler is not running (not started, stopping or stopped).</summary>
    NotRunning,

    /// <summary>The scheduler launches nothing more: it faulted or its cleanup registry is full.</summary>
    ExecutionHalted,

    /// <summary>The scheduler does not track the plugin (removed, renamed) or the binding belongs to another scheduler.</summary>
    UnknownPlugin,

    /// <summary>An earlier run or action of the plugin could not confirm its process cleanup.</summary>
    CleanupBlocked,

    /// <summary>The plugin is not eligible: disabled, uncertain, awaiting a trust check, not approved or unavailable.</summary>
    NotEligible,

    /// <summary>
    /// The plugin's output was replaced or withdrawn, or its lifecycle revision or approval changed (revocation,
    /// reapproval, content change, disabling, suspension) since the binding was created.
    /// </summary>
    Stale,

    /// <summary>The plugin has a run or another action in progress, or no execution slot is free.</summary>
    Busy,
}

/// <summary>The outcome of <see cref="PluginScheduler.HandOffUrlActionAsync"/>.</summary>
public enum UrlActionStatus
{
    /// <summary>The handoff was called, once, and reported success. It does not mean that a page loaded.</summary>
    HandedOff,

    /// <summary>The handoff was called, once, and reported failure (see <see cref="UrlActionResult.Problem"/>).</summary>
    HandoffFailed,

    /// <summary>The binding is not current (see <see cref="UrlActionResult.BindingStatus"/>); the handoff was not called.</summary>
    Rejected,

    /// <summary>The authoritative trust check did not approve exactly the bound approval; the handoff was not called.</summary>
    TrustDenied,

    /// <summary>The URL does not meet the URL action policy (see <see cref="OutputActionPolicy"/>); the handoff was not called.</summary>
    UnsupportedTarget,

    /// <summary>The action was cancelled before the handoff; the handoff was not called.</summary>
    Cancelled,
}

/// <summary>
/// Hands one URL to the operating system. Called by <see cref="PluginScheduler.HandOffUrlActionAsync"/> on a thread-pool
/// thread, at most once per action, immediately after that action's final authorization.
/// </summary>
/// <param name="url">The URL, for this call only.</param>
/// <param name="problem">Why the handoff failed, when it returned <see langword="false"/>.</param>
public delegate bool UrlHandoff(ValidatedUrl url, out string? problem);

/// <summary>The result of one URL action. It carries no URL and authorizes nothing: a later activation is checked anew.</summary>
public sealed class UrlActionResult
{
    internal UrlActionResult(UrlActionStatus status, OutputActionBindingStatus bindingStatus, PluginTrustStatus? trustStatus, ImmutableArray<TrustDiagnostic> trustDiagnostics, string? problem)
    {
        Status = status;
        BindingStatus = bindingStatus;
        TrustStatus = trustStatus;
        TrustDiagnostics = trustDiagnostics;
        Problem = problem;
    }

    /// <summary>The outcome.</summary>
    public UrlActionStatus Status { get; }

    /// <summary>The binding's state at the last check.</summary>
    public OutputActionBindingStatus BindingStatus { get; }

    /// <summary>The status of the authoritative trust check, when it was made.</summary>
    public PluginTrustStatus? TrustStatus { get; }

    /// <summary>The trust check's diagnostics (<c>TW500</c>–<c>TW599</c>).</summary>
    public ImmutableArray<TrustDiagnostic> TrustDiagnostics { get; }

    /// <summary>Why the URL was refused (fixed text) or the handoff failed (the handoff's own text).</summary>
    public string? Problem { get; }
}

/// <summary>
/// An absolute <c>http</c> or <c>https</c> URL that passed <see cref="OutputActionPolicy"/> as part of an authorized URL
/// action. Created only by <see cref="PluginScheduler.HandOffUrlActionAsync"/>, for one call of its handoff.
/// </summary>
public sealed class ValidatedUrl
{
    internal ValidatedUrl(string value)
    {
        Value = value;
    }

    /// <summary>
    /// The URL exactly as the plugin wrote it (<see cref="Uri.OriginalString"/>): never decoded, rewritten or completed. Hand
    /// off this string, never <see cref="Uri.ToString"/>.
    /// </summary>
    public string Value { get; }
}

/// <summary>The outcome of <see cref="PluginScheduler.RunCommandActionAsync"/>.</summary>
public enum CommandActionStatus
{
    /// <summary>The program exited with code 0 and the cleanup of its processes was confirmed.</summary>
    Succeeded,

    /// <summary>The program exited by itself with a code other than 0; cleanup was confirmed.</summary>
    NonZeroExitCode,

    /// <summary>The program did not end within the timeout and was terminated; cleanup was confirmed.</summary>
    TimedOut,

    /// <summary>The action was cancelled (by the caller, an invalidation of the plugin or shutdown) before or while it ran.</summary>
    Cancelled,

    /// <summary>The program could not be started; nothing ran.</summary>
    StartFailed,

    /// <summary>
    /// The program was started, but supervision or capture failed or its output exceeded the capture limit; it was
    /// terminated and cleanup was confirmed.
    /// </summary>
    Failed,

    /// <summary>
    /// The cleanup of the program's processes could not be confirmed: processes may still be running. The plugin is blocked
    /// for the scheduler's lifetime and one execution slot stays reserved.
    /// </summary>
    CleanupIncomplete,

    /// <summary>The executable is not a supported target (see <see cref="OutputActionPolicy"/>); nothing was started.</summary>
    UnsupportedTarget,

    /// <summary>The action asks for a terminal (<c>terminal=true</c>), which is not supported; nothing was started.</summary>
    UnsupportedTerminal,

    /// <summary>The binding is not current (see <see cref="CommandActionResult.BindingStatus"/>); nothing was started.</summary>
    Rejected,

    /// <summary>The authoritative launch-time trust check did not approve exactly the bound approval; nothing was started.</summary>
    TrustDenied,

    /// <summary>Not Windows; nothing was started.</summary>
    UnsupportedPlatform,
}

/// <summary>
/// The result of one command action. It holds no standard output, standard error, arguments or environment values: command
/// output is not plugin output and is never parsed or kept.
/// </summary>
public sealed class CommandActionResult
{
    internal CommandActionResult(
        CommandActionStatus status,
        OutputActionBindingStatus bindingStatus,
        PluginTrustStatus? trustStatus,
        ImmutableArray<TrustDiagnostic> trustDiagnostics,
        ImmutableArray<ExecutionDiagnostic> executionDiagnostics,
        string? executablePath,
        int? exitCode,
        PluginProcessCleanup cleanup,
        TimeSpan elapsed,
        string? problem,
        RefreshRequestStatus? followUpRefresh)
    {
        Status = status;
        BindingStatus = bindingStatus;
        TrustStatus = trustStatus;
        TrustDiagnostics = trustDiagnostics;
        ExecutionDiagnostics = executionDiagnostics;
        ExecutablePath = executablePath;
        ExitCode = exitCode;
        Cleanup = cleanup;
        Elapsed = elapsed;
        Problem = problem;
        FollowUpRefresh = followUpRefresh;
    }

    /// <summary>The outcome.</summary>
    public CommandActionStatus Status { get; }

    /// <summary>Whether a process was started for the action (cleanup then says what became of it).</summary>
    public bool Started => Cleanup.Status != ProcessCleanupStatus.NotStarted;

    /// <summary>The binding's state when the action was reserved.</summary>
    public OutputActionBindingStatus BindingStatus { get; }

    /// <summary>The launch-time trust check's status, when it was made.</summary>
    public PluginTrustStatus? TrustStatus { get; }

    /// <summary>The launch-time trust check's diagnostics.</summary>
    public ImmutableArray<TrustDiagnostic> TrustDiagnostics { get; }

    /// <summary>Execution diagnostics of the supervised process (<c>TW600</c>–<c>TW699</c>), at most 64.</summary>
    public ImmutableArray<ExecutionDiagnostic> ExecutionDiagnostics { get; }

    /// <summary>The validated executable path (on-disk spelling) that was, or would have been, launched.</summary>
    public string? ExecutablePath { get; }

    /// <summary>The exit code, when the program's exit was observed.</summary>
    public int? ExitCode { get; }

    /// <summary>What became of the processes.</summary>
    public PluginProcessCleanup Cleanup { get; }

    /// <summary>Monotonic duration of the supervised process, when one was started.</summary>
    public TimeSpan Elapsed { get; }

    /// <summary>Why the target was refused, for <see cref="CommandActionStatus.UnsupportedTarget"/>. May quote the path.</summary>
    public string? Problem { get; }

    /// <summary>
    /// The outcome of the follow-up refresh request for the producing plugin (<c>refresh=true</c>), made only after
    /// <see cref="CommandActionStatus.Succeeded"/>, after an authoritative trust check of the bound approval and atomically
    /// with the check that the binding is still current: for example <see cref="RefreshRequestStatus.TrustDenied"/> when the
    /// approval was revoked while the program ran, <see cref="RefreshRequestStatus.Stale"/> when the plugin was invalidated
    /// meanwhile, or <see cref="RefreshRequestStatus.NotRunning"/> during shutdown. <see langword="null"/> when no refresh was
    /// requested (no <c>refresh=true</c>, any other outcome, or the caller cancelled the action).
    /// </summary>
    public RefreshRequestStatus? FollowUpRefresh { get; }
}

/// <summary>
/// The conservative Phase 7 policy for output action targets. See docs/output-actions.md. These are checks of the target's
/// form only: they never authorize an action, which also requires a current binding and an authoritative trust check.
/// </summary>
public static class OutputActionPolicy
{
    /// <summary>The timeout of a command action unless the host chooses another: 30 seconds.</summary>
    public static TimeSpan DefaultCommandTimeout { get; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Whether a URL action's target is acceptable: <see cref="Uri.OriginalString"/> is an absolute, well-formed URI with
    /// scheme <c>http</c> or <c>https</c> (in the text itself), a non-empty host, no user information (no embedded
    /// credentials), and only printable ASCII characters. The parser already enforces most of this; it is checked again at
    /// activation, from the text that would be handed off.
    /// </summary>
    public static bool IsSupportedUrl(UrlAction action, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(action);
        problem = CheckUrl(action.Url.OriginalString);
        return problem is null;
    }

    /// <summary>
    /// Whether a command action's executable is of a supported form: a fully qualified path on a local drive to an
    /// <c>.exe</c> file, without <c>.</c> or <c>..</c> segments, doubled separators, alternate data streams, device or UNC
    /// prefixes. Bare names, <c>PATH</c> lookup, environment variables, relative paths and scripts (<c>.bat</c>,
    /// <c>.cmd</c>, <c>.ps1</c>, ...) are not supported. The file itself is validated only when the action runs.
    /// </summary>
    public static bool IsSupportedExecutablePath(string executable, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(executable);
        problem = ConfiguredExecutable.TryParse(executable, out _)
            ? null
            : "Output actions can only run a program given by its fully qualified local path to an .exe file; bare names, PATH lookup, environment variables, "
              + "relative and network paths, and scripts are not supported.";
        return problem is null;
    }

    internal static string? CheckUrl(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '%' && (i + 2 >= text.Length || !char.IsAsciiHexDigit(text[i + 1]) || !char.IsAsciiHexDigit(text[i + 2])))
            {
                return "The URL contains a malformed percent escape.";
            }

            if (c is <= ' ' or > '~')
            {
                return "The URL contains white space, control characters or characters outside printable ASCII.";
            }

            if (c is '"' or '<' or '>' or '\\' or '^' or '`' or '{' or '|' or '}')
            {
                return "The URL contains characters that RFC 3986 does not allow in a URI.";
            }
        }

        bool http = text.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
        bool https = text.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        if ((!http && !https) || !Uri.TryCreate(text, UriKind.Absolute, out Uri? uri))
        {
            return "Only absolute http and https URLs can be opened.";
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return "Only absolute http and https URLs can be opened.";
        }

        if (string.IsNullOrEmpty(uri.Host))
        {
            return "The URL has no host.";
        }

        if (uri.UserInfo.Length > 0)
        {
            return "URLs with embedded user names or passwords are not opened.";
        }

        if (!uri.IsWellFormedOriginalString() || uri.IsFile || uri.IsUnc)
        {
            return "The URL is not a well-formed absolute URL.";
        }

        return null;
    }
}
