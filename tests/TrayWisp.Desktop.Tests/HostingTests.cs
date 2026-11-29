using TrayWisp.Desktop.Hosting;
using TrayWisp.Runtime.Tests.Plugins;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// Startup arguments, single-instance ownership and host configuration.
public sealed class HostingTests
{
    [Fact]
    public void StartupArgumentsAreParsedExactly()
    {
        DesktopOptions? options = DesktopOptions.Parse(["--root", @"C:\plugins", "--data-dir=D:\\data", "--python", @"C:\Python\python.exe"], out string? error);
        Assert.Null(error);
        Assert.Equal(@"C:\plugins", options!.Root!.Value);
        Assert.Equal(@"D:\data", options.DataDirectory!.Value);
        Assert.Equal(@"C:\Python\python.exe", options.PythonPath);
        Assert.Null(options.PowerShellPath);
        Assert.True(DesktopOptions.Parse(["--help"], out _)!.Help);
        Assert.False(DesktopOptions.Parse([], out _)!.Help);
    }

    [Theory]
    [InlineData("--root", "plugins")]
    [InlineData("--root", @"C:plugins")]
    [InlineData("--root", @"\\server\share\plugins")]
    [InlineData("--root", @"\\?\C:\plugins")]
    [InlineData("--root", @"C:\plugins\..\x")]
    [InlineData("--root", @"%LOCALAPPDATA%\TrayWisp")]
    [InlineData("--data-dir", @"C:\data:stream")]
    [InlineData("--node", "node.exe")]
    [InlineData("--node", @"C:\node\node.cmd")]
    public void UnsupportedPathsAreRejectedBeforeAnythingIsAccessed(string option, string value)
    {
        Assert.Null(DesktopOptions.Parse([option, value], out string? error));
        Assert.DoesNotContain(value, error!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--root")]
    [InlineData("--root", "--data-dir", @"C:\x")]
    [InlineData("--root", @"C:\a", "--root", @"C:\b")]
    [InlineData("--unknown")]
    [InlineData("C:\\plugins")]
    [InlineData("--Root", @"C:\a")]
    public void MalformedArgumentsAreRejected(params string[] args) => Assert.Null(DesktopOptions.Parse(args, out _));

    [Fact]
    public void OversizedArgumentListsAreRejected()
    {
        Assert.Null(DesktopOptions.Parse([.. Enumerable.Repeat("--root", DesktopOptions.MaxArguments + 1)], out _));
        Assert.Null(DesktopOptions.Parse(["--root", @"C:\" + new string('a', DesktopOptions.MaxArgumentLength)], out _));
        Assert.Null(DesktopOptions.Parse(["--root", "C:\\a\0b"], out _));
    }

    [Fact]
    public void OnlyOneHostOwnsTheInstanceLockAtATime()
    {
        string name = @"Local\TrayWisp.Desktop.Tests." + Guid.NewGuid().ToString("N");
        using var acquired = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        SingleInstanceLock? owned = null;
        Exception? ownerFailure = null;

        // The owner keeps its thread (as the UI thread does) until it is told to release.
        var owner = new Thread(() =>
        {
            try
            {
                owned = SingleInstanceLock.TryAcquire(name);
                acquired.Set();
                release.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
                owned?.Dispose();
            }
            catch (Exception exception)
            {
                ownerFailure = exception;
                acquired.Set();
            }
        });
        owner.Start();
        Assert.True(acquired.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.NotNull(owned);
        Assert.False(owned.PreviousOwnerAbandoned);

        // A second host gets nothing, and the owner's lock cannot be released from another thread.
        RunOnThread(() => Assert.Null(SingleInstanceLock.TryAcquire(name)));
        Assert.Throws<InvalidOperationException>(owned.Dispose);
        RunOnThread(() => Assert.Null(SingleInstanceLock.TryAcquire(name)));

        release.Set();
        Assert.True(owner.Join(TimeSpan.FromSeconds(30)));
        Assert.Null(ownerFailure);
        RunOnThread(() =>
        {
            using SingleInstanceLock next = SingleInstanceLock.TryAcquire(name)!;
            Assert.False(next.PreviousOwnerAbandoned);
        });
    }

    [Fact]
    public void TheLockIsReleasedOnItsOwningThreadAndAnAbandonedLockIsTakenOver()
    {
        string name = @"Local\TrayWisp.Desktop.Tests." + Guid.NewGuid().ToString("N");
        RunOnThread(() =>
        {
            SingleInstanceLock owned = SingleInstanceLock.TryAcquire(name)!;
            owned.Dispose();
            owned.Dispose();
            using SingleInstanceLock again = SingleInstanceLock.TryAcquire(name)!;
            Assert.False(again.PreviousOwnerAbandoned);
        });

        // A thread that ends while owning the mutex abandons it; the next host takes it over and says so. The abandoned lock is
        // kept reachable: if it were collected, its last handle would be closed and the mutex would no longer exist.
        SingleInstanceLock? abandoned = null;
        RunOnThread(() => abandoned = SingleInstanceLock.TryAcquire(name));
        Assert.NotNull(abandoned);
        RunOnThread(() =>
        {
            using SingleInstanceLock taken = SingleInstanceLock.TryAcquire(name)!;
            Assert.True(taken.PreviousOwnerAbandoned);
        });
        GC.KeepAlive(abandoned);
    }

    [Fact]
    public void TheDefaultConfigurationUsesTheDocumentedLocationsAndCreatesNothing()
    {
        using var directory = new TemporaryDirectory();
        string local = directory.CreateDirectory("local");
        string[] before = Directory.GetFileSystemEntries(directory.Path, "*", SearchOption.AllDirectories);

        HostConfiguration? configuration = HostConfiguration.Create(new DesktopOptions(), () => local, out string? error);
        Assert.Null(error);
        Assert.Equal(Path.Combine(local, "TrayWisp", "plugins"), configuration!.State.Root);
        Assert.Equal(Path.Combine(local, "TrayWisp", "trust", "approvals.json"), configuration.State.TrustStorePath);
        Assert.Equal(Path.Combine(local, "TrayWisp", "diagnostics"), configuration.State.DiagnosticsDirectory);
        Assert.True(configuration.State.RootIsDefault && configuration.State.DataDirectoryIsDefault);

        // The plugin folder does not exist: a warning, never created; no store or data folder is created either.
        Assert.Contains(configuration.Warnings, warning => warning.Contains("does not exist", StringComparison.Ordinal));
        Assert.Equal(before, Directory.GetFileSystemEntries(directory.Path, "*", SearchOption.AllDirectories));
        Assert.Equal(Core.Scheduling.SchedulerLifecycle.NotStarted, configuration.Scheduler.Snapshot.Lifecycle);
    }

    [Fact]
    public void ExplicitLocationsAreValidatedAndStorageMustNotOverlapThePluginFolder()
    {
        using var directory = new TemporaryDirectory();
        string root = directory.CreateDirectory("plugins");
        Core.Trust.PluginRoot plugins = Core.Trust.PluginRoot.Create(root);

        HostConfiguration? ok = HostConfiguration.Create(new DesktopOptions { Root = plugins, DataDirectory = Core.Trust.PluginRoot.Create(directory.Combine("data")) }, () => null, out string? error);
        Assert.Null(error);
        Assert.Empty(ok!.Warnings);
        Assert.False(ok.State.RootIsDefault);

        Assert.Null(HostConfiguration.Create(new DesktopOptions { Root = plugins, DataDirectory = plugins }, () => null, out error));
        Assert.Contains("overlaps", error, StringComparison.Ordinal);
        Assert.Null(HostConfiguration.Create(new DesktopOptions { Root = Core.Trust.PluginRoot.Create(directory.Combine("data/trust/plugins")), DataDirectory = Core.Trust.PluginRoot.Create(directory.Combine("data")) }, () => null, out error));
        Assert.Contains("overlaps", error, StringComparison.Ordinal);

        // No default exists without the local application data folder.
        Assert.Null(HostConfiguration.Create(new DesktopOptions { Root = plugins }, () => null, out error));
        Assert.Contains("--data-dir", error, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnsafePluginFolderOrStoreFolderFailsClosed()
    {
        using var directory = new TemporaryDirectory();
        string file = directory.WriteFile("not-a-folder", "x");
        Assert.Null(HostConfiguration.Create(new DesktopOptions { Root = Core.Trust.PluginRoot.Create(file), DataDirectory = Core.Trust.PluginRoot.Create(directory.Combine("data")) }, () => null, out string? error));
        Assert.Contains("cannot be used", error, StringComparison.Ordinal);

        string root = directory.CreateDirectory("plugins");
        string data = directory.CreateDirectory("data");
        File.WriteAllText(Path.Combine(data, "trust"), "a file where the store folder should be");
        Assert.Null(HostConfiguration.Create(new DesktopOptions { Root = Core.Trust.PluginRoot.Create(root), DataDirectory = Core.Trust.PluginRoot.Create(data) }, () => null, out error));
        Assert.Contains("approval store folder", error, StringComparison.Ordinal);
    }

    private static void RunOnThread(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException("Failed on the test thread: " + failure);
        }
    }
}
