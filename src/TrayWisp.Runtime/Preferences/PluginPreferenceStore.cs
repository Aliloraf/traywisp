using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Core.Trust;
using TrayWisp.Runtime.Diagnostics;
using TrayWisp.Runtime.Trust;

namespace TrayWisp.Runtime.Preferences;

/// <summary>Settings for <see cref="PluginPreferenceStore"/>.</summary>
public sealed record PluginPreferenceOptions
{
    /// <summary>The default settings.</summary>
    public static PluginPreferenceOptions Default { get; } = new();

    /// <summary>The longest permitted <see cref="LockTimeout"/>: 1 minute.</summary>
    public static TimeSpan MaxLockTimeout { get; } = TimeSpan.FromMinutes(1);

    /// <summary>How long to wait for the preference lock (default 5 s, at most <see cref="MaxLockTimeout"/>).</summary>
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>The outcome of <see cref="PluginPreferenceStore.Read"/>.</summary>
public enum PreferenceReadStatus
{
    /// <summary>No preferences exist (no directory or no file): every plugin is enabled. Nothing was created.</summary>
    Missing,

    /// <summary>Valid preferences were read.</summary>
    Loaded,

    /// <summary>The file is invalid, too large or has too many records. It was not changed.</summary>
    Corrupt,

    /// <summary>The file has a schema version this TrayWisp does not support. It was not changed.</summary>
    UnsupportedVersion,

    /// <summary>The preferences could not be read (unsafe or inaccessible location, lock timeout, read failure).</summary>
    Unavailable,
}

/// <summary>The result of <see cref="PluginPreferenceStore.Read"/>.</summary>
public sealed class PreferenceReadResult
{
    internal PreferenceReadResult(PreferenceReadStatus status, PluginEnablement enablement, StorageDiagnostic? diagnostic)
    {
        Status = status;
        Enablement = enablement;
        Diagnostics = diagnostic is null ? [] : [diagnostic];
    }

    /// <summary>The outcome.</summary>
    public PreferenceReadStatus Status { get; }

    /// <summary>Whether the preferences are known: valid, or none exist.</summary>
    public bool Succeeded => Status is PreferenceReadStatus.Missing or PreferenceReadStatus.Loaded;

    /// <summary>
    /// What applies to the plugins of the root: the stored preferences, everything enabled when none exist, and everything
    /// disabled when they could not be read (fail closed).
    /// </summary>
    public PluginEnablement Enablement { get; }

    /// <summary>At most one diagnostic explaining a failure or missing preferences.</summary>
    public ImmutableArray<StorageDiagnostic> Diagnostics { get; }
}

/// <summary>The outcome of <see cref="PluginPreferenceStore.SetEnabled"/>.</summary>
public enum PreferenceWriteStatus
{
    /// <summary>The preference was saved.</summary>
    Saved,

    /// <summary>The stored preferences already said so. Nothing was written.</summary>
    Unchanged,

    /// <summary>The preference itself is not acceptable, or the store is full. Nothing was written.</summary>
    Rejected,

    /// <summary>The preferences could not be updated (unsafe or inaccessible location, lock timeout, corrupt or unsupported file, write failure). Unchanged.</summary>
    Unavailable,
}

/// <summary>The result of <see cref="PluginPreferenceStore.SetEnabled"/>.</summary>
public sealed class PreferenceWriteResult
{
    internal PreferenceWriteResult(PreferenceWriteStatus status, StorageDiagnostic? diagnostic)
    {
        Status = status;
        Diagnostics = diagnostic is null ? [] : [diagnostic];
    }

    /// <summary>The outcome.</summary>
    public PreferenceWriteStatus Status { get; }

    /// <summary>Whether the stored preferences now say what was requested.</summary>
    public bool Succeeded => Status is PreferenceWriteStatus.Saved or PreferenceWriteStatus.Unchanged;

    /// <summary>At most one diagnostic explaining a failure.</summary>
    public ImmutableArray<StorageDiagnostic> Diagnostics { get; }
}

/// <summary>
/// The persistent enabled/disabled preference of plugins: one versioned JSON file (<c>plugins.json</c>) in a host-controlled
/// directory, listing the disabled plugins per plugin root, synchronized between threads and processes with its own lock file
/// and replaced atomically through a flushed temporary file in the same directory. See docs/plugin-management.md
/// ("Preference storage").
/// </summary>
/// <remarks>
/// <para>A preference is never an authorization: it can keep a plugin from running, and nothing else. The file holds no
/// fingerprints, approvals, source, output, arguments or credentials.</para>
/// <para>A corrupt or unsupported file is reported and never repaired, replaced or cleared.</para>
/// <para>A record is kept until the plugin is enabled again, also while the plugin does not exist, so that a plugin that
/// reappears stays disabled. Nothing is evicted: at <see cref="MaxRecords"/> further plugins cannot be recorded.</para>
/// <para>Supported on Windows only. Instances are thread-safe and may share a directory with other instances and processes.</para>
/// </remarks>
public sealed class PluginPreferenceStore
{
    /// <summary>Most records (disabled plugins, over all roots) kept: 1,024.</summary>
    public const int MaxRecords = 1024;

    /// <summary>Largest preference file read or written: 1 MiB.</summary>
    public const int MaxBytes = 1024 * 1024;

    /// <summary>The preference file name.</summary>
    public const string FileName = "plugins.json";

    private const string What = "preferences";

    private readonly PluginRoot _directory;
    private readonly TimeSpan _lockTimeout;
    private readonly PreferenceTestHooks? _hooks;

    /// <summary>Creates a store kept in <paramref name="directoryPath"/>, which is created when the first preference is saved.</summary>
    /// <param name="directoryPath">A fully qualified local directory path with normalized segments (the <see cref="PluginRoot"/> syntax rules).</param>
    /// <param name="options">Settings; <see cref="PluginPreferenceOptions.Default"/> when <see langword="null"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="directoryPath"/> is not acceptable.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The lock timeout is out of range.</exception>
    public PluginPreferenceStore(string directoryPath, PluginPreferenceOptions? options = null)
        : this(directoryPath, options, hooks: null)
    {
    }

    internal PluginPreferenceStore(string directoryPath, PluginPreferenceOptions? options, PreferenceTestHooks? hooks)
    {
        ArgumentNullException.ThrowIfNull(directoryPath);
        options ??= PluginPreferenceOptions.Default;
        if (options.LockTimeout < TimeSpan.Zero || options.LockTimeout > PluginPreferenceOptions.MaxLockTimeout)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The lock timeout must be between zero and PluginPreferenceOptions.MaxLockTimeout.");
        }

        if (!PluginRoot.TryCreate(directoryPath, out PluginRoot? directory))
        {
            throw new ArgumentException("The settings directory must be a fully qualified path on a local drive, with normalized segments.", nameof(directoryPath));
        }

        _directory = directory;
        _lockTimeout = options.LockTimeout;
        _hooks = hooks;
    }

    /// <summary>The normalized settings directory.</summary>
    public string DirectoryPath => _directory.Value;

    /// <summary>The preference file path.</summary>
    public string FilePath => StorageFiles.Combine(_directory, FileName);

    private string LockPath => FilePath + ".lock";

    /// <summary>Reads the preferences of one plugin root. Never creates, repairs or clears preferences.</summary>
    /// <remarks>When a preference file exists, its lock file is created if it is missing.</remarks>
    /// <exception cref="OperationCanceledException">The operation was cancelled.</exception>
    public PreferenceReadResult Read(string rootPath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rootPath);
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
        {
            return ReadFailed(UnsupportedPlatform());
        }

        if (!TryRoot(rootPath, out PluginRoot? root, out StorageDiagnostic? problem))
        {
            return ReadFailed(problem!);
        }

        problem = StorageFiles.OpenDirectory(_directory, createMissing: false, What, out SafeFileHandle? held);
        if (problem is not null)
        {
            return problem.Code == StorageDiagnosticCode.StorageDirectoryMissing ? Missing() : ReadFailed(problem);
        }

        using (held)
        {
            // No preference file: nothing to lock, and nothing (not even a lock file) is created.
            using SafeFileHandle? probe = WindowsFileApi.Open(FilePath, WindowsFileApi.OpenMode.Inspect, out int error);
            if (probe is null && error is WindowsFileApi.ErrorFileNotFound or WindowsFileApi.ErrorPathNotFound)
            {
                return Missing();
            }
        }

        problem = AcquireLock(createMissing: false, cancellationToken, out PreferenceLock? preferenceLock);
        if (problem is not null)
        {
            return problem.Code == StorageDiagnosticCode.StorageDirectoryMissing ? Missing() : ReadFailed(problem);
        }

        using (preferenceLock)
        {
            _hooks?.Locked?.Invoke();
            problem = ReadFile(out HashSet<PluginTrustKey>? disabled, out bool exists);
            if (problem is not null)
            {
                return ReadFailed(problem);
            }

            return exists
                ? new PreferenceReadResult(PreferenceReadStatus.Loaded, PluginEnablement.Except(disabled!.Where(key => key.Root == root).Select(key => key.Id)), diagnostic: null)
                : Missing();
        }
    }

    /// <summary>
    /// Saves the preference of one plugin, reading and replacing the stored preferences under the lock, so that a change made
    /// by another process meanwhile is never lost.
    /// </summary>
    /// <param name="rootPath">The plugin root.</param>
    /// <param name="pluginId">The plugin's identity.</param>
    /// <param name="enabled">The preference. Enabled is the default and stores nothing.</param>
    /// <param name="cancellationToken">Cancels the operation until the new file starts being written; from then on the result says what was saved.</param>
    /// <exception cref="OperationCanceledException">The operation was cancelled before anything was written.</exception>
    public PreferenceWriteResult SetEnabled(string rootPath, PluginId pluginId, bool enabled, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rootPath);
        ArgumentNullException.ThrowIfNull(pluginId);
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
        {
            return new PreferenceWriteResult(PreferenceWriteStatus.Unavailable, UnsupportedPlatform());
        }

        if (!TryRoot(rootPath, out PluginRoot? root, out StorageDiagnostic? problem))
        {
            return new PreferenceWriteResult(PreferenceWriteStatus.Rejected, problem);
        }

        if (!PluginTrustKey.IsSupportedPluginId(pluginId))
        {
            return new PreferenceWriteResult(
                PreferenceWriteStatus.Rejected,
                StorageFiles.Error(StorageDiagnosticCode.PreferenceRejected, "The preference was not saved: the plugin identity is not supported."));
        }

        return SetOnWindows(new PluginTrustKey(root!, pluginId), enabled, cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    private PreferenceWriteResult SetOnWindows(PluginTrustKey key, bool enabled, CancellationToken cancellationToken)
    {
        StorageDiagnostic? problem = AcquireLock(createMissing: true, cancellationToken, out PreferenceLock? preferenceLock);
        if (problem is not null)
        {
            return new PreferenceWriteResult(PreferenceWriteStatus.Unavailable, problem);
        }

        using (preferenceLock)
        {
            _hooks?.Locked?.Invoke();
            problem = ReadFile(out HashSet<PluginTrustKey>? disabled, out bool exists);
            if (problem is not null)
            {
                // Corrupt, unsupported or unreadable preferences are never replaced.
                return new PreferenceWriteResult(PreferenceWriteStatus.Unavailable, problem);
            }

            if (disabled!.Contains(key) == !enabled)
            {
                return new PreferenceWriteResult(PreferenceWriteStatus.Unchanged, diagnostic: null);
            }

            if (enabled)
            {
                disabled.Remove(key);
            }
            else
            {
                disabled.Add(key);
            }

            if (disabled.Count > MaxRecords)
            {
                return new PreferenceWriteResult(
                    PreferenceWriteStatus.Rejected,
                    StorageFiles.Error(StorageDiagnosticCode.PreferencesTooManyRecords, $"The preference was not saved: the plugin preferences already hold the maximum of {MaxRecords} disabled plugins. Enable plugins that are no longer needed."));
            }

            byte[] content = PreferenceSerializer.Serialize(disabled);
            if (content.Length > MaxBytes)
            {
                return new PreferenceWriteResult(
                    PreferenceWriteStatus.Rejected,
                    StorageFiles.Error(StorageDiagnosticCode.PreferencesTooLarge, $"The preference was not saved: the plugin preferences would become larger than {MaxBytes} bytes."));
            }

            // The last point at which cancellation is observed.
            cancellationToken.ThrowIfCancellationRequested();
            problem = Publish(preferenceLock!, content, exists);
            return problem is null
                ? new PreferenceWriteResult(PreferenceWriteStatus.Saved, diagnostic: null)
                : new PreferenceWriteResult(PreferenceWriteStatus.Unavailable, problem);
        }
    }

    // Validates (and, for writing, creates) the directory chain and holds the directory, then takes the exclusive lock file.
    [SupportedOSPlatform("windows")]
    private StorageDiagnostic? AcquireLock(bool createMissing, CancellationToken cancellationToken, out PreferenceLock? held)
    {
        held = null;
        cancellationToken.ThrowIfCancellationRequested();
        StorageDiagnostic? problem = StorageFiles.OpenDirectory(_directory, createMissing, What, out SafeFileHandle? directory);
        if (problem is not null)
        {
            return problem;
        }

        SafeFileHandle? lockFile = null;
        try
        {
            problem = WaitForLock(cancellationToken, out lockFile) ?? StorageFiles.CheckFile(lockFile!, LockPath, "preference lock file");
            if (problem is null)
            {
                held = new PreferenceLock(directory!, lockFile!);
            }

            return problem;
        }
        finally
        {
            if (held is null)
            {
                lockFile?.Dispose();
                directory!.Dispose();
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private StorageDiagnostic? WaitForLock(CancellationToken cancellationToken, out SafeFileHandle? lockFile)
    {
        long start = Stopwatch.GetTimestamp();
        int delayMilliseconds = 10;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lockFile = WindowsFileApi.Open(LockPath, WindowsFileApi.OpenMode.Lock, out int error);
            if (lockFile is not null)
            {
                return null;
            }

            if (error is not (WindowsFileApi.ErrorSharingViolation or WindowsFileApi.ErrorLockViolation))
            {
                return StorageFiles.Error(
                    StorageDiagnosticCode.PreferencesLockFailed,
                    $"The preference lock file {TrustPaths.Quote(LockPath)} could not be opened: {TrustPaths.Quote(WindowsFileApi.Describe(error))}");
            }

            TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
            if (elapsed >= _lockTimeout)
            {
                return StorageFiles.Error(
                    StorageDiagnosticCode.PreferencesLockTimeout,
                    string.Create(CultureInfo.InvariantCulture, $"The plugin preferences are in use by another TrayWisp operation; their lock was not acquired within {_lockTimeout.TotalMilliseconds:0} ms."));
            }

            TimeSpan wait = TimeSpan.FromMilliseconds(Math.Min(delayMilliseconds, (_lockTimeout - elapsed).TotalMilliseconds));
            if (cancellationToken.WaitHandle.WaitOne(wait))
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            delayMilliseconds = Math.Min(delayMilliseconds * 2, 100);
        }
    }

    // Reads and strictly parses the file. Never reads more than MaxBytes + 1 bytes, whatever the file length says.
    [SupportedOSPlatform("windows")]
    private StorageDiagnostic? ReadFile(out HashSet<PluginTrustKey>? disabled, out bool exists)
    {
        disabled = null;
        exists = false;
        SafeFileHandle? handle = WindowsFileApi.Open(FilePath, WindowsFileApi.OpenMode.ReadStore, out int error);
        if (handle is null)
        {
            if (error is WindowsFileApi.ErrorFileNotFound)
            {
                disabled = [];
                return null;
            }

            return StorageFiles.Error(
                error == WindowsFileApi.ErrorAccessDenied && Directory.Exists(FilePath) ? StorageDiagnosticCode.StorageFileUnsafe : StorageDiagnosticCode.PreferencesUnreadable,
                $"The plugin preferences {TrustPaths.Quote(FilePath)} could not be opened: {TrustPaths.Quote(WindowsFileApi.Describe(error))}");
        }

        using (handle)
        {
            exists = true;
            StorageDiagnostic? unsafeFile = StorageFiles.CheckFile(handle, FilePath, "preference file");
            if (unsafeFile is not null)
            {
                return unsafeFile;
            }

            byte[] content = new byte[MaxBytes + 1];
            int total = 0;
            try
            {
                int read;
                while (total < content.Length && (read = RandomAccess.Read(handle, content.AsSpan(total), total)) > 0)
                {
                    total += read;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return StorageFiles.Error(StorageDiagnosticCode.PreferencesUnreadable, $"The plugin preferences {TrustPaths.Quote(FilePath)} could not be read: {TrustPaths.Quote(exception.Message)}");
            }

            if (total > MaxBytes)
            {
                return StorageFiles.Error(StorageDiagnosticCode.PreferencesTooLarge, $"The plugin preferences {TrustPaths.Quote(FilePath)} are larger than {MaxBytes} bytes. They were not changed.");
            }

            StorageDiagnostic? problem = PreferenceSerializer.Parse(content.AsSpan(0, total), out HashSet<PluginTrustKey> parsed);
            disabled = problem is null ? parsed : null;
            return problem;
        }
    }

    // Writes a new file in the same directory (created exclusively, checked through its handle, flushed), re-checks the held
    // directory, and renames it over the preferences, which are never truncated or overwritten in place. On failure the
    // previous preferences are unchanged and the temporary file is deleted.
    [SupportedOSPlatform("windows")]
    private StorageDiagnostic? Publish(PreferenceLock held, byte[] content, bool replace)
    {
        string temporary = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        bool created = false;
        bool published = false;
        try
        {
            using (var stream = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 0,
            }))
            {
                created = true;
                StorageDiagnostic? unsafeTemporary = StorageFiles.CheckFile(stream.SafeFileHandle, temporary, "temporary preference file");
                if (unsafeTemporary is not null)
                {
                    return unsafeTemporary;
                }

                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            _hooks?.BeforePublish?.Invoke(temporary);
            StorageDiagnostic? moved = StorageFiles.CheckHeldDirectory(held.Directory, _directory, What);
            if (moved is not null)
            {
                return moved;
            }

            if (!WindowsFileApi.TryMove(temporary, FilePath, replace, out int error))
            {
                return WriteError(WindowsFileApi.Describe(error));
            }

            published = true;
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return WriteError(exception.Message);
        }
        finally
        {
            if (created && !published)
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Left behind with a unique name; it is never read.
                }
            }
        }
    }

    // The preferences must never live where plugins do.
    private bool TryRoot(string rootPath, out PluginRoot? root, out StorageDiagnostic? problem)
    {
        problem = null;
        if (!PluginRoot.TryCreate(rootPath, out root))
        {
            problem = StorageFiles.Error(StorageDiagnosticCode.PreferenceRejected, "The plugin root is not a supported path, so it has no preferences.");
        }
        else if (root.Overlaps(_directory))
        {
            problem = StorageFiles.Error(StorageDiagnosticCode.PreferenceRejected, $"The plugin root {TrustPaths.Quote(root.Value)} overlaps the settings directory {TrustPaths.Quote(_directory.Value)}. Keep them apart.");
        }

        return problem is null;
    }

    private StorageDiagnostic WriteError(string detail) =>
        StorageFiles.Error(StorageDiagnosticCode.PreferencesWriteFailed, $"The plugin preferences {TrustPaths.Quote(FilePath)} could not be updated: {TrustPaths.Quote(detail)}. The previous preferences are unchanged.");

    private static StorageDiagnostic UnsupportedPlatform() => StorageFiles.Error(StorageDiagnosticCode.UnsupportedPlatform, "Plugin preferences are only supported on Windows.");

    private PreferenceReadResult Missing() =>
        new(PreferenceReadStatus.Missing, PluginEnablement.AllEnabled, new StorageDiagnostic(PluginDiagnosticSeverity.Info, StorageDiagnosticCode.PreferencesNotFound, $"No plugin preferences exist in {TrustPaths.Quote(_directory.Value)} yet; every plugin is enabled."));

    private static PreferenceReadResult ReadFailed(StorageDiagnostic diagnostic)
    {
        PreferenceReadStatus status = diagnostic.Code switch
        {
            StorageDiagnosticCode.PreferencesCorrupt or StorageDiagnosticCode.PreferencesTooLarge or StorageDiagnosticCode.PreferencesTooManyRecords => PreferenceReadStatus.Corrupt,
            StorageDiagnosticCode.PreferencesUnsupportedVersion => PreferenceReadStatus.UnsupportedVersion,
            _ => PreferenceReadStatus.Unavailable,
        };
        return new PreferenceReadResult(status, PluginEnablement.AllDisabled, diagnostic);
    }

    // The preference lock of one operation: the held directory and the exclusive lock file, released together.
    [SupportedOSPlatform("windows")]
    private sealed class PreferenceLock(SafeFileHandle directory, SafeFileHandle lockFile) : IDisposable
    {
        public SafeFileHandle Directory { get; } = directory;

        public void Dispose()
        {
            lockFile.Dispose();
            Directory.Dispose();
        }
    }
}

// Deterministic seams for tests of races and failures. Never set in production.
internal sealed class PreferenceTestHooks
{
    // After the preference lock has been acquired, before the file is read.
    public Action? Locked { get; init; }

    // After the new preferences have been written and flushed to their temporary file, before they are published.
    public Action<string>? BeforePublish { get; init; }
}
