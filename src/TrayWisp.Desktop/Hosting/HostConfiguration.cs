using System.Collections.Immutable;
using System.Reflection;
using TrayWisp.Core.Trust;
using TrayWisp.Desktop.Management;
using TrayWisp.Desktop.StatusBar;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Diagnostics;
using TrayWisp.Runtime.Execution;
using TrayWisp.Runtime.Plugins;
using TrayWisp.Runtime.Preferences;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.StatusBar;
using TrayWisp.Runtime.Trust;

namespace TrayWisp.Desktop.Hosting;

// The validated host configuration and the long-lived services built from it: one trust service, one execution service
// using it, and one scheduler using that execution service (so the engine, the scheduler and output actions all check trust
// with the same instance). Built on a thread-pool thread: validation touches the file system.
internal sealed class HostConfiguration
{
    private HostConfiguration(HostState state, PluginScheduler scheduler, HostManagementServices management, PreferenceReadResult preferences, IStatusBarStore statusBarStore, StatusBarReadResult statusBar, ImmutableArray<string> warnings)
    {
        State = state;
        Scheduler = scheduler;
        Management = management;
        Preferences = preferences;
        StatusBarStore = statusBarStore;
        StatusBar = statusBar;
        Warnings = warnings;
    }

    public HostState State { get; }

    public PluginScheduler Scheduler { get; }

    // What management uses: the same trust service as the scheduler and the engine, the preference store and the run history.
    public HostManagementServices Management { get; }

    // The preferences the scheduler was created with. When they could not be read, every plugin is disabled.
    public PreferenceReadResult Preferences { get; }

    // The status bar settings of the plugin root, and what they were at startup. Unknown settings show no bar.
    public IStatusBarStore StatusBarStore { get; }

    public StatusBarReadResult StatusBar { get; }

    // Conditions that do not prevent startup, such as a missing plugin folder (the scheduler keeps retrying).
    public ImmutableArray<string> Warnings { get; }

    public static string Version =>
        typeof(HostConfiguration).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    // Validates the whole request, in the CLI's order, before anything is created: locations (syntax only), the storage
    // overlap check, the plugin root (drive type, directory chain, then short names; read-only, never created), the trust
    // store directory (read-only), and only then the services. Unsafe configuration fails; a missing or temporarily
    // inaccessible plugin root is a warning, because the scheduler's reconciliation recovers when it becomes available.
    public static HostConfiguration? Create(DesktopOptions options, Func<string?> localApplicationData, out string? error)
    {
        error = null;
        PluginRoot? baseDirectory = null;
        if (options.Root is null || options.DataDirectory is null)
        {
            string? local = localApplicationData();
            if (string.IsNullOrEmpty(local) || !PluginRoot.TryCreate(local.TrimEnd('\\', '/') + "\\TrayWisp", out baseDirectory))
            {
                error = "The per-user local application data folder is not available or not a supported local path, so there is no default plugin folder or data folder. Use --root and --data-dir.";
                return null;
            }
        }

        PluginRoot root = options.Root ?? Child(baseDirectory!, "plugins");
        PluginRoot data = options.DataDirectory ?? baseDirectory!;
        PluginRoot trust = Child(data, "trust");
        PluginRoot diagnostics = Child(data, "diagnostics");
        PluginRoot settings = Child(data, "settings");
        foreach ((string what, PluginRoot directory) in new[] { ("trust store", trust), ("diagnostics", diagnostics), ("settings", settings) })
        {
            if (root.Overlaps(directory))
            {
                error = $"The {what} folder {DisplayText.Identity(directory.Value)} overlaps the plugin folder {DisplayText.Identity(root.Value)}. Keep plugins and TrayWisp's data apart: choose another --root or --data-dir.";
                return null;
            }
        }

        var warnings = ImmutableArray.CreateBuilder<string>();
        PluginRootCheckResult rootCheck = PluginRootValidation.Check(root.Value);
        switch (rootCheck.Status)
        {
            case PluginRootStatus.Valid:
                break;
            case PluginRootStatus.NotFound:
                warnings.Add($"The plugin folder {DisplayText.Identity(root.Value)} does not exist. TrayWisp never creates it: create it yourself (for example with New-Item -ItemType Directory). TrayWisp keeps checking for it.");
                break;
            case PluginRootStatus.Inaccessible:
                warnings.Add($"The plugin folder {DisplayText.Identity(root.Value)} cannot be examined now (TW{(int)rootCheck.Diagnostics[0].Code}). TrayWisp keeps retrying.");
                break;
            default:
                error = $"The plugin folder {DisplayText.Identity(root.Value)} cannot be used: {(rootCheck.Diagnostics.IsEmpty ? rootCheck.Status.ToString() : $"TW{(int)rootCheck.Diagnostics[0].Code} {DisplayText.Text(rootCheck.Diagnostics[0].Message)}")}";
                return null;
        }

        StorageLocationReport store = StorageLocation.Check(trust.Value);
        if (store.Status is not (StorageLocationStatus.Ready or StorageLocationStatus.Missing))
        {
            error = $"The approval store folder {DisplayText.Identity(trust.Value)} cannot be used ({store.Status}): {(store.Diagnostics.IsEmpty ? string.Empty : DisplayText.Text(store.Diagnostics[0].Message))}";
            return null;
        }

        string storePath = trust.Value + "\\approvals.json";
        PluginScheduler scheduler;
        HostManagementServices management;
        PreferenceReadResult preferences;
        var preferenceStore = new PluginPreferenceStore(settings.Value);
        var statusBarStore = new StatusBarStore(settings.Value);
        StatusBarReadResult statusBar = statusBarStore.Read(root.Value);
        try
        {
            var trustService = new PluginTrustService(storePath);
            var execution = new PluginExecutionService(trustService, new PluginExecutionOptions
            {
                PowerShellPath = options.PowerShellPath,
                PythonPath = options.PythonPath,
                NodePath = options.NodePath,
            });

            // Before the scheduler exists: a plugin disabled earlier must not run once before its preference is known. When the
            // preferences cannot be read, every plugin is disabled (fail closed) until they can.
            preferences = preferenceStore.Read(root.Value);
            scheduler = new PluginScheduler(execution, root.Value, new PluginSchedulerOptions { InitialEnablement = preferences.Enablement });
            management = new HostManagementServices(trustService, preferenceStore, new PluginRunHistory(diagnostics.Value), root.Value);
        }
        catch (ArgumentException)
        {
            error = $"The approval store path {DisplayText.Identity(storePath)} or another configured path is not acceptable (for example it is reached through a short 8.3 name). Use full paths.";
            return null;
        }

        var state = new HostState(Version, root.Value, options.Root is null, data.Value, options.DataDirectory is null, storePath, diagnostics.Value)
        {
            SettingsDirectory = settings.Value,
            PreferencesPath = preferenceStore.FilePath,
            StatusBarPath = statusBarStore.FilePath,
        };
        return new HostConfiguration(state, scheduler, management, preferences, new HostStatusBarStore(statusBarStore, root.Value), statusBar, warnings.ToImmutable());
    }

    private static PluginRoot Child(PluginRoot parent, string name) =>
        PluginRoot.Create(parent.IsDriveRoot ? parent.Value + name : parent.Value + "\\" + name);
}
