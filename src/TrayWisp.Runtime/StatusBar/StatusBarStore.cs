using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.StatusBar;
using TrayWisp.Core.Trust;
using TrayWisp.Runtime.Diagnostics;
using TrayWisp.Runtime.Trust;

namespace TrayWisp.Runtime.StatusBar;

/// <summary>Settings for <see cref="StatusBarStore"/>.</summary>
public sealed record StatusBarStoreOptions
{
    /// <summary>The default settings.</summary>
    public static StatusBarStoreOptions Default { get; } = new();

    /// <summary>The longest permitted <see cref="LockTimeout"/>: 1 minute.</summary>
    public static TimeSpan MaxLockTimeout { get; } = TimeSpan.FromMinutes(1);

    /// <summary>How long to wait for the settings lock (default 5 s, at most <see cref="MaxLockTimeout"/>).</summary>
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Identifies the stored settings of one plugin root, as they were read or saved. A save names the revision it was edited
/// from and is refused when the stored settings are others meanwhile. Not a permission, and it holds no settings.
/// </summary>
public sealed class StatusBarRevision : IEquatable<StatusBarRevision>
{
    private readonly string _value;

    private StatusBarRevision(string value)
    {
        _value = value;
    }

    /// <summary>No settings are stored for the root.</summary>
    public static StatusBarRevision None { get; } = new(string.Empty);

    internal static StatusBarRevision Of(PluginRoot root, StatusBarConfiguration? bar) =>
        bar is null ? None : new StatusBarRevision(Convert.ToHexString(SHA256.HashData(StatusBarSerializer.Serialize(root, bar))));

    /// <inheritdoc />
    public bool Equals(StatusBarRevision? other) => other is not null && _value == other._value;

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as StatusBarRevision);

    /// <inheritdoc />
    public override int GetHashCode() => _value.GetHashCode(StringComparison.Ordinal);
}

/// <summary>The outcome of <see cref="StatusBarStore.Read"/>.</summary>
public enum StatusBarReadStatus
{
    /// <summary>No settings exist for the root: the status bar is disabled. Nothing was created.</summary>
    Missing,

    /// <summary>Valid settings were read.</summary>
    Loaded,

    /// <summary>The file is invalid, too large or names too many roots. It was not changed.</summary>
    Corrupt,

    /// <summary>The file has a schema version this TrayWisp does not support. It was not changed.</summary>
    UnsupportedVersion,

    /// <summary>The settings could not be read (unsafe or inaccessible location, lock timeout, read failure).</summary>
    Unavailable,
}

/// <summary>The result of <see cref="StatusBarStore.Read"/>.</summary>
public sealed class StatusBarReadResult
{
    internal StatusBarReadResult(StatusBarReadStatus status, StatusBarConfiguration? configuration, StatusBarRevision? revision, StorageDiagnostic? diagnostic)
    {
        Status = status;
        Configuration = configuration;
        Revision = revision;
        Diagnostics = diagnostic is null ? [] : [diagnostic];
    }

    /// <summary>The outcome.</summary>
    public StatusBarReadStatus Status { get; }

    /// <summary>Whether the settings are known: valid, or none exist.</summary>
    public bool Succeeded => Configuration is not null;

    /// <summary>The settings, the disabled default when none exist, or <see langword="null"/> when they are not known.</summary>
    public StatusBarConfiguration? Configuration { get; }

    /// <summary>The revision to save an edit of them with, or <see langword="null"/> when they are not known.</summary>
    public StatusBarRevision? Revision { get; }

    /// <summary>At most one diagnostic explaining a failure or missing settings.</summary>
    public ImmutableArray<StorageDiagnostic> Diagnostics { get; }
}

/// <summary>The outcome of <see cref="StatusBarStore.Save"/>.</summary>
public enum StatusBarWriteStatus
{
    /// <summary>The settings were saved.</summary>
    Saved,

    /// <summary>Exactly these settings were already stored. Nothing was written.</summary>
    Unchanged,

    /// <summary>The stored settings of the root are not the ones the edit started from. Nothing was written.</summary>
    Conflict,

    /// <summary>The settings themselves are not acceptable, or do not fit into the file. Nothing was written.</summary>
    Rejected,

    /// <summary>The file could not be updated (unsafe or inaccessible location, lock timeout, corrupt or unsupported file, write failure). Unchanged.</summary>
    Unavailable,
}

/// <summary>The result of <see cref="StatusBarStore.Save"/>.</summary>
public sealed class StatusBarWriteResult
{
    internal StatusBarWriteResult(StatusBarWriteStatus status, StatusBarRevision? revision, StorageDiagnostic? diagnostic)
    {
        Status = status;
        Revision = revision;
        Diagnostics = diagnostic is null ? [] : [diagnostic];
    }

    /// <summary>The outcome.</summary>
    public StatusBarWriteStatus Status { get; }

    /// <summary>Whether the stored settings are now the ones given. This says nothing about what is shown.</summary>
    public bool Succeeded => Status is StatusBarWriteStatus.Saved or StatusBarWriteStatus.Unchanged;

    /// <summary>The stored revision after success; otherwise <see langword="null"/>.</summary>
    public StatusBarRevision? Revision { get; }

    /// <summary>At most one diagnostic explaining a failure.</summary>
    public ImmutableArray<StorageDiagnostic> Diagnostics { get; }
}

/// <summary>
/// The persistent status bar settings: one versioned JSON file (<c>status-bar.json</c>) in the settings directory, with one
/// entry per plugin root, synchronized between threads and processes with its own lock file and replaced atomically through
/// a flushed temporary file in the same directory. See docs/status-bar.md ("Settings file").
/// </summary>
/// <remarks>
/// <para>The settings are presentation only, never an authorization. The file holds no source, output, approvals,
/// fingerprints, actions, arguments or credentials, and saving it touches neither the preferences nor the approvals.</para>
/// <para>A corrupt or unsupported file is reported and never repaired, replaced or cleared.</para>
/// <para>Supported on Windows only. Instances are thread-safe and may share a directory with other instances and processes.</para>
/// </remarks>
public sealed class StatusBarStore
{
    /// <summary>Most plugin roots with settings: 16.</summary>
    public const int MaxRoots = 16;

    /// <summary>Largest settings file read or written: 256 KiB.</summary>
    public const int MaxBytes = 256 * 1024;

    /// <summary>The settings file name.</summary>
    public const string FileName = "status-bar.json";

    private const string What = "status bar settings";

    private readonly PluginRoot _directory;
    private readonly TimeSpan _lockTimeout;
    private readonly StatusBarStoreTestHooks? _hooks;

    /// <summary>Creates a store kept in <paramref name="directoryPath"/>, which is created when settings are first saved.</summary>
    /// <param name="directoryPath">A fully qualified local directory path with normalized segments (the <see cref="PluginRoot"/> syntax rules).</param>
    /// <param name="options">Settings; <see cref="StatusBarStoreOptions.Default"/> when <see langword="null"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="directoryPath"/> is not acceptable.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The lock timeout is out of range.</exception>
    public StatusBarStore(string directoryPath, StatusBarStoreOptions? options = null)
        : this(directoryPath, options, hooks: null)
    {
    }

    internal StatusBarStore(string directoryPath, StatusBarStoreOptions? options, StatusBarStoreTestHooks? hooks)
    {
        ArgumentNullException.ThrowIfNull(directoryPath);
        options ??= StatusBarStoreOptions.Default;
        if (options.LockTimeout < TimeSpan.Zero || options.LockTimeout > StatusBarStoreOptions.MaxLockTimeout)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The lock timeout must be between zero and StatusBarStoreOptions.MaxLockTimeout.");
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

    /// <summary>The settings file path.</summary>
    public string FilePath => StorageFiles.Combine(_directory, FileName);

    private string LockPath => FilePath + ".lock";

    /// <summary>Reads the settings of one plugin root. Never creates, repairs or clears settings.</summary>
    /// <remarks>When a settings file exists, its lock file is created if it is missing.</remarks>
    /// <exception cref="OperationCanceledException">The operation was cancelled.</exception>
    public StatusBarReadResult Read(string rootPath, CancellationToken cancellationToken = default)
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
            // No settings file: nothing to lock, and nothing (not even a lock file) is created.
            using SafeFileHandle? probe = WindowsFileApi.Open(FilePath, WindowsFileApi.OpenMode.Inspect, out int error);
            if (probe is null && error is WindowsFileApi.ErrorFileNotFound or WindowsFileApi.ErrorPathNotFound)
            {
                return Missing();
            }
        }

        problem = AcquireLock(createMissing: false, cancellationToken, out SettingsLock? settingsLock);
        if (problem is not null)
        {
            return problem.Code == StorageDiagnosticCode.StorageDirectoryMissing ? Missing() : ReadFailed(problem);
        }

        using (settingsLock)
        {
            _hooks?.Locked?.Invoke();
            problem = ReadFile(out Dictionary<PluginRoot, StatusBarConfiguration>? bars, out _);
            if (problem is not null)
            {
                return ReadFailed(problem);
            }

            return bars!.TryGetValue(root!, out StatusBarConfiguration? bar)
                ? new StatusBarReadResult(StatusBarReadStatus.Loaded, bar, StatusBarRevision.Of(root!, bar), diagnostic: null)
                : Missing();
        }
    }

    /// <summary>
    /// Saves the complete settings of one plugin root, reading and replacing the file under the lock. The settings of other
    /// roots are kept as they are stored then. Nothing is written when the root's stored settings are not
    /// <paramref name="expected"/>: an edit never overwrites settings it did not start from.
    /// </summary>
    /// <param name="rootPath">The plugin root.</param>
    /// <param name="configuration">The settings.</param>
    /// <param name="expected">The revision the edit started from.</param>
    /// <param name="cancellationToken">Cancels the operation until the new file starts being written; from then on the result says what was saved.</param>
    /// <exception cref="OperationCanceledException">The operation was cancelled before anything was written.</exception>
    public StatusBarWriteResult Save(string rootPath, StatusBarConfiguration configuration, StatusBarRevision expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rootPath);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(expected);
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
        {
            return Failed(StatusBarWriteStatus.Unavailable, UnsupportedPlatform());
        }

        if (!TryRoot(rootPath, out PluginRoot? root, out StorageDiagnostic? problem))
        {
            return Failed(StatusBarWriteStatus.Rejected, problem!);
        }

        ImmutableArray<StatusBarProblem> problems = configuration.Validate();
        return problems.IsEmpty
            ? SaveOnWindows(root!, configuration, expected, cancellationToken)
            : Failed(StatusBarWriteStatus.Rejected, StorageFiles.Error(StorageDiagnosticCode.StatusBarRejected, "The status bar settings were not saved. " + problems[0].Message));
    }

    [SupportedOSPlatform("windows")]
    private StatusBarWriteResult SaveOnWindows(PluginRoot root, StatusBarConfiguration configuration, StatusBarRevision expected, CancellationToken cancellationToken)
    {
        StorageDiagnostic? problem = AcquireLock(createMissing: true, cancellationToken, out SettingsLock? settingsLock);
        if (problem is not null)
        {
            return Failed(StatusBarWriteStatus.Unavailable, problem);
        }

        using (settingsLock)
        {
            _hooks?.Locked?.Invoke();
            problem = ReadFile(out Dictionary<PluginRoot, StatusBarConfiguration>? bars, out bool exists);
            if (problem is not null || bars is null)
            {
                // Corrupt, unsupported or unreadable settings are never replaced.
                return Failed(StatusBarWriteStatus.Unavailable, problem!);
            }

            StatusBarRevision revision = StatusBarRevision.Of(root, configuration);
            StatusBarRevision stored = StatusBarRevision.Of(root, bars.GetValueOrDefault(root));
            if (stored.Equals(revision))
            {
                return new StatusBarWriteResult(StatusBarWriteStatus.Unchanged, revision, diagnostic: null);
            }

            if (!stored.Equals(expected))
            {
                return Failed(StatusBarWriteStatus.Conflict, StorageFiles.Error(StorageDiagnosticCode.StatusBarConflict, "The status bar settings were not saved: the stored settings were changed (for example by another TrayWisp) since they were read."));
            }

            // Roots are compared ignoring case; the entry takes the spelling it is saved with.
            bars.Remove(root);
            bars.Add(root, configuration);
            if (bars.Count > MaxRoots)
            {
                return Failed(StatusBarWriteStatus.Rejected, StorageFiles.Error(StorageDiagnosticCode.StatusBarTooManyRoots, $"The status bar settings were not saved: the file already holds settings for the maximum of {MaxRoots} plugin roots. Remove entries that are no longer needed from the file."));
            }

            byte[] content = StatusBarSerializer.Serialize(bars);
            if (content.Length > MaxBytes)
            {
                return Failed(StatusBarWriteStatus.Rejected, StorageFiles.Error(StorageDiagnosticCode.StatusBarTooLarge, $"The status bar settings were not saved: the file would become larger than {MaxBytes} bytes."));
            }

            // The last point at which cancellation is observed.
            cancellationToken.ThrowIfCancellationRequested();
            problem = Publish(settingsLock!, content, exists);
            return problem is null
                ? new StatusBarWriteResult(StatusBarWriteStatus.Saved, revision, diagnostic: null)
                : Failed(StatusBarWriteStatus.Unavailable, problem);
        }
    }

    // Validates (and, for writing, creates) the directory chain and holds the directory, then takes the exclusive lock file.
    [SupportedOSPlatform("windows")]
    private StorageDiagnostic? AcquireLock(bool createMissing, CancellationToken cancellationToken, out SettingsLock? held)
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
            problem = WaitForLock(cancellationToken, out lockFile) ?? StorageFiles.CheckFile(lockFile!, LockPath, "status bar lock file");
            if (problem is null)
            {
                held = new SettingsLock(directory!, lockFile!);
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
                    StorageDiagnosticCode.StatusBarLockFailed,
                    $"The status bar lock file {TrustPaths.Quote(LockPath)} could not be opened: {TrustPaths.Quote(WindowsFileApi.Describe(error))}");
            }

            TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
            if (elapsed >= _lockTimeout)
            {
                return StorageFiles.Error(
                    StorageDiagnosticCode.StatusBarLockFailed,
                    string.Create(CultureInfo.InvariantCulture, $"The status bar settings are in use by another TrayWisp operation; their lock was not acquired within {_lockTimeout.TotalMilliseconds:0} ms."));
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
    private StorageDiagnostic? ReadFile(out Dictionary<PluginRoot, StatusBarConfiguration>? bars, out bool exists)
    {
        bars = null;
        exists = false;
        SafeFileHandle? handle = WindowsFileApi.Open(FilePath, WindowsFileApi.OpenMode.ReadStore, out int error);
        if (handle is null)
        {
            if (error is WindowsFileApi.ErrorFileNotFound)
            {
                bars = [];
                return null;
            }

            return StorageFiles.Error(
                error == WindowsFileApi.ErrorAccessDenied && Directory.Exists(FilePath) ? StorageDiagnosticCode.StorageFileUnsafe : StorageDiagnosticCode.StatusBarUnreadable,
                $"The status bar settings {TrustPaths.Quote(FilePath)} could not be opened: {TrustPaths.Quote(WindowsFileApi.Describe(error))}");
        }

        using (handle)
        {
            exists = true;
            StorageDiagnostic? unsafeFile = StorageFiles.CheckFile(handle, FilePath, "status bar settings file");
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
                return StorageFiles.Error(StorageDiagnosticCode.StatusBarUnreadable, $"The status bar settings {TrustPaths.Quote(FilePath)} could not be read: {TrustPaths.Quote(exception.Message)}");
            }

            if (total > MaxBytes)
            {
                return StorageFiles.Error(StorageDiagnosticCode.StatusBarTooLarge, $"The status bar settings {TrustPaths.Quote(FilePath)} are larger than {MaxBytes} bytes. They were not changed.");
            }

            StorageDiagnostic? problem = StatusBarSerializer.Parse(content.AsSpan(0, total), out Dictionary<PluginRoot, StatusBarConfiguration> parsed);
            bars = problem is null ? parsed : null;
            return problem;
        }
    }

    // Writes a new file in the same directory (created exclusively, checked through its handle, flushed), re-checks the held
    // directory, and renames it over the settings, which are never truncated or overwritten in place. On failure the previous
    // settings are unchanged and the temporary file is deleted.
    [SupportedOSPlatform("windows")]
    private StorageDiagnostic? Publish(SettingsLock held, byte[] content, bool replace)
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
                StorageDiagnostic? unsafeTemporary = StorageFiles.CheckFile(stream.SafeFileHandle, temporary, "temporary status bar settings file");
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

    // The settings must never live where plugins do.
    private bool TryRoot(string rootPath, out PluginRoot? root, out StorageDiagnostic? problem)
    {
        problem = null;
        if (!PluginRoot.TryCreate(rootPath, out root))
        {
            problem = StorageFiles.Error(StorageDiagnosticCode.StatusBarRejected, "The plugin root is not a supported path, so it has no status bar settings.");
        }
        else if (root.Overlaps(_directory))
        {
            problem = StorageFiles.Error(StorageDiagnosticCode.StatusBarRejected, $"The plugin root {TrustPaths.Quote(root.Value)} overlaps the settings directory {TrustPaths.Quote(_directory.Value)}. Keep them apart.");
        }

        return problem is null;
    }

    private StorageDiagnostic WriteError(string detail) =>
        StorageFiles.Error(StorageDiagnosticCode.StatusBarWriteFailed, $"The status bar settings {TrustPaths.Quote(FilePath)} could not be updated: {TrustPaths.Quote(detail)}. The previous settings are unchanged.");

    private static StorageDiagnostic UnsupportedPlatform() => StorageFiles.Error(StorageDiagnosticCode.UnsupportedPlatform, "Status bar settings are only supported on Windows.");

    private static StatusBarWriteResult Failed(StatusBarWriteStatus status, StorageDiagnostic diagnostic) => new(status, revision: null, diagnostic);

    private StatusBarReadResult Missing() =>
        new(StatusBarReadStatus.Missing, StatusBarConfiguration.Default, StatusBarRevision.None, new StorageDiagnostic(PluginDiagnosticSeverity.Info, StorageDiagnosticCode.StatusBarNotFound, $"No status bar settings for this plugin folder exist in {TrustPaths.Quote(_directory.Value)} yet; the status bar is disabled."));

    private static StatusBarReadResult ReadFailed(StorageDiagnostic diagnostic)
    {
        StatusBarReadStatus status = diagnostic.Code switch
        {
            StorageDiagnosticCode.StatusBarCorrupt or StorageDiagnosticCode.StatusBarTooLarge or StorageDiagnosticCode.StatusBarTooManyRoots => StatusBarReadStatus.Corrupt,
            StorageDiagnosticCode.StatusBarUnsupportedVersion => StatusBarReadStatus.UnsupportedVersion,
            _ => StatusBarReadStatus.Unavailable,
        };
        return new StatusBarReadResult(status, configuration: null, revision: null, diagnostic);
    }

    // The settings lock of one operation: the held directory and the exclusive lock file, released together.
    [SupportedOSPlatform("windows")]
    private sealed class SettingsLock(SafeFileHandle directory, SafeFileHandle lockFile) : IDisposable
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
internal sealed class StatusBarStoreTestHooks
{
    // After the settings lock has been acquired, before the file is read.
    public Action? Locked { get; init; }

    // After the new settings have been written and flushed to their temporary file, before they are published.
    public Action<string>? BeforePublish { get; init; }
}
