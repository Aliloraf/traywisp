using System.Runtime.Versioning;
using System.Text;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Core.Trust;
using TrayWisp.Runtime.Diagnostics;
using TrayWisp.Runtime.Preferences;
using TrayWisp.Runtime.Tests.Plugins;
using TrayWisp.Runtime.Tests.Trust;
using Xunit;

namespace TrayWisp.Runtime.Tests.Preferences;

// The persistent enabled/disabled preferences: format, strictness, bounds, scopes, locking, atomic replacement, path safety.
[SupportedOSPlatform("windows")]
public sealed class PluginPreferenceStoreTests : IDisposable
{
    private readonly TrustTestEnvironment _env = TrustTestEnvironment.Create();

    public PluginPreferenceStoreTests()
    {
        Directory = Path.Combine(_env.Base, "settings");
    }

    private string Directory { get; }

    private string FilePath => Path.Combine(Directory, PluginPreferenceStore.FileName);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _env.Dispose();

    private static PluginId Id(string value) => PluginId.Create(value);

    private PluginPreferenceStore Store(TimeSpan? lockTimeout = null, PreferenceTestHooks? hooks = null) =>
        new(Directory, new PluginPreferenceOptions { LockTimeout = lockTimeout ?? TimeSpan.FromSeconds(5) }, hooks);

    private PreferenceReadResult Read() => Store().Read(_env.Root, Token);

    private PreferenceWriteResult Set(string id, bool enabled, PluginPreferenceStore? store = null) => (store ?? Store()).SetEnabled(_env.Root, Id(id), enabled, Token);

    private void WriteFile(string content) => WriteFile(Encoding.UTF8.GetBytes(content));

    private void WriteFile(byte[] content)
    {
        System.IO.Directory.CreateDirectory(Directory);
        File.WriteAllBytes(FilePath, content);
    }

    private string Record(string id, string? root = null) => $$"""{"root":"{{(root ?? _env.Root).Replace("\\", "\\\\", StringComparison.Ordinal)}}","pluginId":"{{id}}"}""";

    private static string Document(params string[] records) => $$"""{"schemaVersion":1,"disabled":[{{string.Join(',', records)}}]}""";

    [Fact]
    public void MissingPreferencesEnableEverythingAndCreateNothing()
    {
        PreferenceReadResult read = Read();
        Assert.Equal(PreferenceReadStatus.Missing, read.Status);
        Assert.True(read.Succeeded);
        Assert.True(read.Enablement.IsEnabled(Id("a.ps1")));
        Assert.Equal(StorageDiagnosticCode.PreferencesNotFound, Assert.Single(read.Diagnostics).Code);
        Assert.False(System.IO.Directory.Exists(Directory));

        System.IO.Directory.CreateDirectory(Directory);
        Assert.Equal(PreferenceReadStatus.Missing, Read().Status);
        Assert.Empty(System.IO.Directory.GetFileSystemEntries(Directory));

        // Enabling is the default: nothing to store.
        Assert.Equal(PreferenceWriteStatus.Unchanged, Set("a.ps1", enabled: true).Status);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void DisabledPluginsAreSavedLoadedAndRemovedAgain()
    {
        Assert.Equal(PreferenceWriteStatus.Saved, Set("b.ps1", enabled: false).Status);
        Assert.Equal(PreferenceWriteStatus.Saved, Set("work/A.1m.py", enabled: false).Status);
        PreferenceReadResult read = Read();
        Assert.Equal(PreferenceReadStatus.Loaded, read.Status);
        Assert.Empty(read.Diagnostics);
        Assert.False(read.Enablement.IsEnabled(Id("B.PS1")));
        Assert.False(read.Enablement.IsEnabled(Id("work/a.1M.py")));
        Assert.True(read.Enablement.IsEnabled(Id("c.ps1")));

        Assert.Equal(PreferenceWriteStatus.Unchanged, Set("B.ps1", enabled: false).Status);
        Assert.Equal(PreferenceWriteStatus.Saved, Set("B.PS1", enabled: true).Status);
        Assert.True(Read().Enablement.IsEnabled(Id("b.ps1")));
        Assert.False(Read().Enablement.IsEnabled(Id("work/a.1m.py")));

        // No temporary file is left; the lock file is the only other file.
        Assert.Equal(["plugins.json", "plugins.json.lock"], System.IO.Directory.GetFiles(Directory).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void TheFileIsDeterministicAndHoldsNothingButRootsAndIdentities()
    {
        Set("b.ps1", enabled: false);
        Set("a.ps1", enabled: false);
        string[] ids = ["a.ps1", "b.ps1"];
        string expected = "{\n  \"schemaVersion\": 1,\n  \"disabled\": [\n"
            + string.Join(",\n", ids.Select(id => $"    {{\n      \"root\": \"{_env.Root.Replace("\\", "\\\\", StringComparison.Ordinal)}\",\n      \"pluginId\": \"{id}\"\n    }}"))
            + "\n  ]\n}\n";
        Assert.Equal(expected, File.ReadAllText(FilePath));
    }

    [Fact]
    public void PreferencesBelongToOneRoot()
    {
        string other = Path.Combine(_env.Base, "other");
        Set("a.ps1", enabled: false);
        Assert.Equal(PreferenceWriteStatus.Saved, Store().SetEnabled(other, Id("b.ps1"), enabled: false, Token).Status);
        Assert.False(Read().Enablement.IsEnabled(Id("a.ps1")));
        Assert.True(Read().Enablement.IsEnabled(Id("b.ps1")));
        PluginEnablement others = Store().Read(other.ToUpperInvariant(), Token).Enablement;
        Assert.True(others.IsEnabled(Id("a.ps1")));
        Assert.False(others.IsEnabled(Id("b.ps1")));
    }

    public static TheoryData<string> InvalidDocuments { get; } =
    [
        "",
        "[]",
        "null",
        "{",
        "{} {}",
        """{"schemaVersion":1}""",
        """{"disabled":[]}""",
        """{"schemaVersion":0,"disabled":[]}""",
        """{"schemaVersion":-1,"disabled":[]}""",
        """{"schemaVersion":1.0,"disabled":[]}""",
        """{"schemaVersion":1e0,"disabled":[]}""",
        """{"schemaVersion":"1","disabled":[]}""",
        """{"schemaVersion":1,"schemaVersion":1,"disabled":[]}""",
        """{"schemaVersion":1,"disabled":[],"disabled":[]}""",
        """{"schemaVersion":1,"disabled":[],"extra":1}""",
        """{"schemaVersion":1,"Disabled":[]}""",
        """{"schemaVersion":1,"disabled":{}}""",
        """{"schemaVersion":1,"disabled":[],}""",
        """{"schemaVersion":1,"disabled":[]/**/}""",
        """{"schemaVersion":1,"disabled":[1]}""",
        """{"schemaVersion":1,"disabled":[{}]}""",
        """{"schemaVersion":1,"disabled":[{"root":"C:\\p"}]}""",
        """{"schemaVersion":1,"disabled":[{"root":"C:\\p","pluginId":"a.ps1","x":1}]}""",
        """{"schemaVersion":1,"disabled":[{"root":"C:\\p","root":"C:\\p","pluginId":"a.ps1"}]}""",
        """{"schemaVersion":1,"disabled":[{"root":"C:\\p","pluginId":null}]}""",
        """{"schemaVersion":1,"disabled":[{"root":"C:\\p\\","pluginId":"a.ps1"}]}""",
        """{"schemaVersion":1,"disabled":[{"root":"relative","pluginId":"a.ps1"}]}""",
        """{"schemaVersion":1,"disabled":[{"root":"\\\\server\\share","pluginId":"a.ps1"}]}""",
        """{"schemaVersion":1,"disabled":[{"root":"C:\\p","pluginId":"..\\a.ps1"}]}""",
        """{"schemaVersion":1,"disabled":[{"root":"C:\\p","pluginId":"w\\a.ps1"}]}""",
        """{"schemaVersion":1,"disabled":[{"root":"C:\\p","pluginId":"a.exe"}]}""",
        """{"schemaVersion":1,"disabled":[{"root":"C:\\p","pluginId":"a.ps1"},{"root":"c:\\P","pluginId":"A.PS1"}]}""",
        """{"schemaVersion":1,"disabled":[{"root":"C:\\p","pluginId":"a\ud800.ps1"}]}""",
        """{"schemaVersion":1,"disabled":[{"root":"C:\\p","plugin\ud800Id":"a.ps1"}]}""",
        """{"schemaVersion":1,"dis\udc00abled":[]}""",
        """{"schemaVersion":1,"disabled":[[[[[[[[[[]]]]]]]]]]}""",
    ];

    [Theory]
    [MemberData(nameof(InvalidDocuments))]
    public void InvalidPreferencesFailClosedAndAreNeverOverwritten(string content)
    {
        WriteFile(content);
        byte[] before = File.ReadAllBytes(FilePath);

        PreferenceReadResult read = Read();
        Assert.Equal(PreferenceReadStatus.Corrupt, read.Status);
        Assert.False(read.Succeeded);
        Assert.False(read.Enablement.IsEnabled(Id("a.ps1")));
        Assert.Equal(StorageDiagnosticCode.PreferencesCorrupt, Assert.Single(read.Diagnostics).Code);

        foreach (bool enabled in new[] { true, false })
        {
            PreferenceWriteResult write = Set("a.ps1", enabled);
            Assert.Equal(PreferenceWriteStatus.Unavailable, write.Status);
            Assert.False(write.Succeeded);
        }

        Assert.Equal(before, File.ReadAllBytes(FilePath));
    }

    [Fact]
    public void InvalidUtf8IsRejectedAnywhere()
    {
        byte[] valid = Encoding.UTF8.GetBytes(Document(Record("abc.ps1")));
        int index = Array.IndexOf(valid, (byte)'b');
        valid[index] = 0xFF;
        WriteFile(valid);
        Assert.Equal(PreferenceReadStatus.Corrupt, Read().Status);
        WriteFile([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(Document())]);
        Assert.Equal(PreferenceReadStatus.Corrupt, Read().Status);
    }

    [Fact]
    public void ANewerVersionIsUnsupportedNotCorruptAndNeverOverwritten()
    {
        string newer = """{"schemaVersion":2,"whatever":{"x":[1,2]}}""";
        WriteFile(newer);
        PreferenceReadResult read = Read();
        Assert.Equal(PreferenceReadStatus.UnsupportedVersion, read.Status);
        Assert.False(read.Enablement.IsEnabled(Id("a.ps1")));
        Assert.Equal(PreferenceWriteStatus.Unavailable, Set("a.ps1", enabled: false).Status);
        Assert.Equal(newer, File.ReadAllText(FilePath));
    }

    [Fact]
    public void TheNumberOfRecordsIsBoundedAndNothingIsEvicted()
    {
        string[] records = [.. Enumerable.Range(0, PluginPreferenceStore.MaxRecords).Select(i => Record($"p{i}.ps1"))];
        WriteFile(Document(records));
        Assert.Equal(PreferenceReadStatus.Loaded, Read().Status);
        byte[] before = File.ReadAllBytes(FilePath);

        PreferenceWriteResult full = Set("more.ps1", enabled: false);
        Assert.Equal(PreferenceWriteStatus.Rejected, full.Status);
        Assert.Equal(StorageDiagnosticCode.PreferencesTooManyRecords, Assert.Single(full.Diagnostics).Code);
        Assert.Equal(before, File.ReadAllBytes(FilePath));

        // Enabling one makes room.
        Assert.Equal(PreferenceWriteStatus.Saved, Set("p0.ps1", enabled: true).Status);
        Assert.Equal(PreferenceWriteStatus.Saved, Set("more.ps1", enabled: false).Status);

        WriteFile(Document([.. records, Record("one-more.ps1")]));
        Assert.Equal(PreferenceReadStatus.Corrupt, Read().Status);
        Assert.Equal(StorageDiagnosticCode.PreferencesTooManyRecords, Assert.Single(Read().Diagnostics).Code);
    }

    [Fact]
    public void TheFileSizeIsBoundedOnReadingAndWriting()
    {
        string padding = new(' ', PluginPreferenceStore.MaxBytes - Document().Length);
        WriteFile(Document() + padding);
        Assert.Equal(PreferenceReadStatus.Loaded, Read().Status);
        WriteFile(Document() + padding + " ");
        Assert.Equal(PreferenceReadStatus.Corrupt, Read().Status);
        Assert.Equal(StorageDiagnosticCode.PreferencesTooLarge, Assert.Single(Read().Diagnostics).Code);
        Assert.Equal(PreferenceWriteStatus.Unavailable, Set("a.ps1", enabled: false).Status);

        // Records that fit in number but not in bytes.
        File.Delete(FilePath);
        string deep = string.Join('/', Enumerable.Repeat(new string('d', 250), 8));
        string[] records = [.. Enumerable.Range(0, 480).Select(i => Record($"{deep}/p{i}.ps1"))];
        WriteFile(Document(records));
        Assert.Equal(PreferenceReadStatus.Loaded, Read().Status);
        PreferenceWriteResult last = new(PreferenceWriteStatus.Saved, diagnostic: null);
        for (int i = 0; i < 60 && last.Succeeded; i++)
        {
            last = Set($"{deep}/q{i}.ps1", enabled: false);
        }

        Assert.Equal(PreferenceWriteStatus.Rejected, last.Status);
        Assert.Equal(StorageDiagnosticCode.PreferencesTooLarge, Assert.Single(last.Diagnostics).Code);
        Assert.Equal(PreferenceReadStatus.Loaded, Read().Status);
    }

    [Fact]
    public void UnsupportedIdentitiesAndOverlappingRootsAreRejected()
    {
        Assert.Equal(PreferenceWriteStatus.Rejected, Set(".hidden.ps1", enabled: false).Status);
        Assert.Equal(PreferenceWriteStatus.Rejected, Set("a" + (char)0xD800 + ".ps1", enabled: false).Status);
        Assert.Equal(PreferenceWriteStatus.Rejected, Store().SetEnabled("relative", Id("a.ps1"), enabled: false, Token).Status);
        foreach (string root in new[] { Directory, _env.Base, Path.Combine(Directory, "plugins") })
        {
            Assert.Equal(PreferenceWriteStatus.Rejected, Store().SetEnabled(root, Id("a.ps1"), enabled: false, Token).Status);
            PreferenceReadResult read = Store().Read(root, Token);
            Assert.Equal(PreferenceReadStatus.Unavailable, read.Status);
            Assert.False(read.Enablement.IsEnabled(Id("a.ps1")));
        }

        Assert.False(System.IO.Directory.Exists(Directory));
        Assert.Throws<ArgumentException>(() => new PluginPreferenceStore("relative"));
        Assert.Throws<ArgumentException>(() => new PluginPreferenceStore(@"\\server\share\settings"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PluginPreferenceStore(Directory, new PluginPreferenceOptions { LockTimeout = TimeSpan.FromMinutes(2) }));
    }

    [Fact]
    public void LinksHardLinksAndDirectoriesAreNotFollowedOrReplaced()
    {
        string outside = System.IO.Directory.CreateDirectory(Path.Combine(_env.Base, "outside")).FullName;
        string target = Path.Combine(outside, "target.json");
        File.WriteAllText(target, Document());

        if (TemporaryDirectory.TryCreateJunction(Directory, outside))
        {
            Assert.Equal(PreferenceReadStatus.Unavailable, Read().Status);
            Assert.Equal(PreferenceWriteStatus.Unavailable, Set("a.ps1", enabled: false).Status);
            System.IO.Directory.Delete(Directory);
        }

        System.IO.Directory.CreateDirectory(Directory);
        if (TemporaryDirectory.TryCreateFileSymbolicLink(FilePath, target))
        {
            Assert.Equal(PreferenceReadStatus.Unavailable, Read().Status);
            Assert.Equal(PreferenceWriteStatus.Unavailable, Set("a.ps1", enabled: false).Status);
            File.Delete(FilePath);
        }

        if (TrustTestEnvironment.TryCreateHardLink(FilePath, target))
        {
            Assert.Equal(PreferenceReadStatus.Unavailable, Read().Status);
            Assert.Equal(PreferenceWriteStatus.Unavailable, Set("a.ps1", enabled: false).Status);
            File.Delete(FilePath);
        }

        System.IO.Directory.CreateDirectory(FilePath);
        Assert.Equal(PreferenceReadStatus.Unavailable, Read().Status);
        Assert.Equal(PreferenceWriteStatus.Unavailable, Set("a.ps1", enabled: false).Status);
        Assert.Equal(Document(), File.ReadAllText(target));
    }

    [Fact]
    public void AHeldLockTimesOutAndCancellationEndsTheWait()
    {
        Set("a.ps1", enabled: false);
        using (var held = new FileStream(FilePath + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            PreferenceWriteResult write = Set("b.ps1", enabled: false, Store(TimeSpan.FromMilliseconds(50)));
            Assert.Equal(PreferenceWriteStatus.Unavailable, write.Status);
            Assert.Equal(StorageDiagnosticCode.PreferencesLockTimeout, Assert.Single(write.Diagnostics).Code);
            PreferenceReadResult read = Store(TimeSpan.FromMilliseconds(50)).Read(_env.Root, Token);
            Assert.Equal(PreferenceReadStatus.Unavailable, read.Status);
            Assert.False(read.Enablement.IsEnabled(Id("unrelated.ps1")));

            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            Assert.Throws<OperationCanceledException>(() => Store(TimeSpan.FromSeconds(60)).SetEnabled(_env.Root, Id("b.ps1"), enabled: false, cancellation.Token));
        }

        Assert.True(Read().Enablement.IsEnabled(Id("b.ps1")));
        Assert.False(Read().Enablement.IsEnabled(Id("a.ps1")));
    }

    [Fact]
    public async Task ConcurrentChangesAreNeverLost()
    {
        string[] ids = [.. Enumerable.Range(0, 24).Select(i => $"p{i}.ps1")];
        await Task.WhenAll(ids.Select(id => Task.Run(() => Assert.Equal(PreferenceWriteStatus.Saved, Set(id, enabled: false, Store(TimeSpan.FromSeconds(30))).Status), Token)));
        PluginEnablement enablement = Read().Enablement;
        Assert.All(ids, id => Assert.False(enablement.IsEnabled(Id(id))));
    }

    [Fact]
    public void AFailedPublicationLeavesThePreviousPreferencesAndNoTemporaryFile()
    {
        Set("a.ps1", enabled: false);
        byte[] before = File.ReadAllBytes(FilePath);
        using (var blocker = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            // Open for reading elsewhere without sharing deletion: it cannot be replaced now.
            PreferenceWriteResult write = Set("b.ps1", enabled: false);
            Assert.Equal(PreferenceWriteStatus.Unavailable, write.Status);
            Assert.Equal(StorageDiagnosticCode.PreferencesWriteFailed, Assert.Single(write.Diagnostics).Code);
        }

        Assert.Equal(before, File.ReadAllBytes(FilePath));
        Assert.Empty(System.IO.Directory.GetFiles(Directory, "*.tmp"));

        string? seen = null;
        PluginPreferenceStore failing = Store(hooks: new PreferenceTestHooks
        {
            BeforePublish = temporary =>
            {
                seen = temporary;
                throw new IOException("injected");
            },
        });
        Assert.Equal(PreferenceWriteStatus.Unavailable, Set("b.ps1", enabled: false, failing).Status);
        Assert.Equal(Directory, Path.GetDirectoryName(seen));
        Assert.False(File.Exists(seen));
        Assert.Equal(before, File.ReadAllBytes(FilePath));
    }

    [Fact]
    public void CancellationIsObservedBeforeTheWriteAndTheOutcomeIsReportedAfterIt()
    {
        using var early = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => Store(hooks: new PreferenceTestHooks { Locked = early.Cancel }).SetEnabled(_env.Root, Id("a.ps1"), enabled: false, early.Token));
        Assert.Equal(PreferenceReadStatus.Missing, Read().Status);

        // Once the new file is being published, cancelling changes nothing: it is saved, and reported as saved.
        using var late = new CancellationTokenSource();
        PreferenceWriteResult result = Store(hooks: new PreferenceTestHooks { BeforePublish = _ => late.Cancel() }).SetEnabled(_env.Root, Id("a.ps1"), enabled: false, late.Token);
        Assert.Equal(PreferenceWriteStatus.Saved, result.Status);
        Assert.False(Read().Enablement.IsEnabled(Id("a.ps1")));
        Assert.Throws<OperationCanceledException>(() => Store().Read(_env.Root, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void PreferencesNeitherReadNorChangeApprovals()
    {
        _env.Write("a.ps1", "x");
        TrayWisp.Runtime.Trust.PluginTrustService trust = _env.Service();
        _env.Approve(trust, "a.ps1");
        string approvals = _env.StoreText();
        Set("a.ps1", enabled: false);
        Assert.Equal(PluginTrustStatus.Approved, _env.Check(trust, "a.ps1").Status);
        Set("a.ps1", enabled: true);
        WriteFile("not json");
        Set("a.ps1", enabled: true);
        Assert.Equal(approvals, _env.StoreText());
    }
}
