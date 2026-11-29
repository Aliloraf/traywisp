using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Text;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.StatusBar;
using TrayWisp.Core.Trust;
using TrayWisp.Runtime.Diagnostics;
using TrayWisp.Runtime.Preferences;
using TrayWisp.Runtime.StatusBar;
using TrayWisp.Runtime.Tests.Plugins;
using TrayWisp.Runtime.Tests.Trust;
using Xunit;

namespace TrayWisp.Runtime.Tests.StatusBar;

// The persistent status bar settings: format, strictness, bounds, root scopes, concurrent edits, locking, atomic replacement, path safety.
[SupportedOSPlatform("windows")]
public sealed class StatusBarStoreTests : IDisposable
{
    private readonly TrustTestEnvironment _env = TrustTestEnvironment.Create();

    public StatusBarStoreTests()
    {
        Directory = Path.Combine(_env.Base, "settings");
    }

    private string Directory { get; }

    private string FilePath => Path.Combine(Directory, StatusBarStore.FileName);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _env.Dispose();

    private static PluginId Id(string value) => PluginId.Create(value);

    private static StatusBarConfiguration Sample { get; } = new()
    {
        IsEnabled = true,
        Edge = StatusBarEdge.Top,
        AlwaysOnTop = false,
        Monitors = StatusBarMonitorSelection.Selected(@"\\?\DISPLAY#DEL4123#5&2a&0&UID4353#{e6f07b5f}"),
        Appearance = new StatusBarAppearance
        {
            Theme = StatusBarTheme.Dark,
            Background = new OutputColor(0x20, 0x23, 0x29),
            Foreground = new OutputColor(0xE5, 0xE7, 0xEB),
            FontFamily = "Cascadia Mono",
            FontSize = 14,
            Height = 40,
            HorizontalPadding = 12,
            WidgetSpacing = 10,
            CornerRadius = 0,
            Margin = 0,
            BackgroundOpacityPercent = 80,
            ShowSeparators = false,
        },
        Layout = new StatusBarLayout([Id("system-info.5s.ps1")], [Id("work/date.1m.ps1")], [Id("clock.1s.ps1"), Id("b.py")]),
    };

    private StatusBarStore Store(TimeSpan? lockTimeout = null, StatusBarStoreTestHooks? hooks = null) =>
        new(Directory, new StatusBarStoreOptions { LockTimeout = lockTimeout ?? TimeSpan.FromSeconds(5) }, hooks);

    private StatusBarReadResult Read(string? root = null) => Store().Read(root ?? _env.Root, Token);

    private StatusBarWriteResult Save(StatusBarConfiguration configuration, StatusBarRevision? expected = null, StatusBarStore? store = null, string? root = null) =>
        (store ?? Store()).Save(root ?? _env.Root, configuration, expected ?? Read(root).Revision!, Token);

    private void WriteFile(string content) => WriteFile(Encoding.UTF8.GetBytes(content));

    private void WriteFile(byte[] content)
    {
        System.IO.Directory.CreateDirectory(Directory);
        File.WriteAllBytes(FilePath, content);
    }

    private string Valid()
    {
        Assert.Equal(StatusBarWriteStatus.Saved, Save(Sample, StatusBarRevision.None).Status);
        return File.ReadAllText(FilePath);
    }

    [Fact]
    public void MissingSettingsAreADisabledBarAndCreateNothing()
    {
        StatusBarReadResult read = Read();
        Assert.Equal(StatusBarReadStatus.Missing, read.Status);
        Assert.True(read.Succeeded);
        Assert.Equal(StatusBarConfiguration.Default, read.Configuration);
        Assert.False(read.Configuration!.IsEnabled);
        Assert.Equal(StatusBarRevision.None, read.Revision);
        Assert.Equal(StorageDiagnosticCode.StatusBarNotFound, Assert.Single(read.Diagnostics).Code);
        Assert.False(System.IO.Directory.Exists(Directory));

        System.IO.Directory.CreateDirectory(Directory);
        Assert.Equal(StatusBarReadStatus.Missing, Read().Status);
        Assert.Empty(System.IO.Directory.GetFileSystemEntries(Directory));
    }

    [Fact]
    public void SettingsAreSavedAndLoadedCompletely()
    {
        StatusBarWriteResult saved = Save(Sample);
        Assert.Equal(StatusBarWriteStatus.Saved, saved.Status);
        StatusBarReadResult read = Read();
        Assert.Equal(StatusBarReadStatus.Loaded, read.Status);
        Assert.Equal(Sample, read.Configuration);
        Assert.Equal(saved.Revision, read.Revision);
        Assert.Empty(read.Diagnostics);

        StatusBarConfiguration plain = new() { IsEnabled = true, Monitors = StatusBarMonitorSelection.All, Appearance = new StatusBarAppearance { Theme = StatusBarTheme.Light } };
        Assert.Equal(StatusBarWriteStatus.Saved, Save(plain).Status);
        Assert.Equal(plain, Read().Configuration);

        // No temporary file is left; the lock file is the only other file.
        Assert.Equal(["status-bar.json", "status-bar.json.lock"], System.IO.Directory.GetFiles(Directory).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void TheFileIsDeterministicAndHoldsOnlyTheDocumentedProperties()
    {
        string expected = "{\n  \"schemaVersion\": 1,\n  \"bars\": [\n    {\n"
            + $"      \"root\": \"{_env.Root.Replace("\\", "\\\\", StringComparison.Ordinal)}\",\n"
            + "      \"enabled\": true,\n      \"position\": \"top\",\n      \"mode\": \"floating\",\n      \"alwaysOnTop\": false,\n"
            + "      \"monitors\": {\n        \"mode\": \"selected\",\n        \"id\": \"\\\\\\\\?\\\\DISPLAY#DEL4123#5\\u00262a\\u00260\\u0026UID4353#{e6f07b5f}\"\n      },\n"
            + "      \"appearance\": {\n        \"theme\": \"dark\",\n        \"backgroundColor\": \"#202329\",\n        \"foregroundColor\": \"#E5E7EB\",\n        \"fontFamily\": \"Cascadia Mono\",\n"
            + "        \"fontSize\": 14,\n        \"height\": 40,\n        \"horizontalPadding\": 12,\n        \"widgetSpacing\": 10,\n        \"cornerRadius\": 0,\n        \"margin\": 0,\n        \"backgroundOpacityPercent\": 80,\n        \"separators\": false\n      },\n"
            + "      \"layout\": {\n        \"left\": [\n          \"system-info.5s.ps1\"\n        ],\n        \"center\": [\n          \"work/date.1m.ps1\"\n        ],\n        \"right\": [\n          \"clock.1s.ps1\",\n          \"b.py\"\n        ]\n      }\n    }\n  ]\n}\n";
        Assert.Equal(expected, Valid());
        Save(Sample with { IsEnabled = false });
        Save(Sample);
        Assert.Equal(expected, File.ReadAllText(FilePath));
        Assert.Equal(StatusBarWriteStatus.Unchanged, Save(Sample).Status);
    }

    [Fact]
    public void SettingsBelongToOneRootAndOthersAreKept()
    {
        string other = Path.Combine(_env.Base, "other");
        Save(Sample);
        Assert.Equal(StatusBarReadStatus.Missing, Read(other).Status);
        StatusBarConfiguration theirs = Sample with { Layout = new StatusBarLayout([Id("x.ps1")], [], []) };
        Assert.Equal(StatusBarWriteStatus.Saved, Save(theirs, root: other).Status);
        Assert.Equal(Sample, Read().Configuration);
        Assert.Equal(theirs, Read(other.ToUpperInvariant()).Configuration);

        // A change of one root is no conflict for another.
        StatusBarRevision mine = Read().Revision!;
        Save(theirs with { IsEnabled = false }, root: other);
        Assert.Equal(StatusBarWriteStatus.Saved, Save(Sample with { IsEnabled = false }, mine).Status);
        Assert.False(Read(other).Configuration!.IsEnabled);
    }

    [Fact]
    public void AnEditNeverOverwritesSettingsItDidNotStartFrom()
    {
        Save(Sample);
        StatusBarRevision read = Read().Revision!;
        StatusBarConfiguration external = Sample with { Edge = StatusBarEdge.Bottom };
        Assert.Equal(StatusBarWriteStatus.Saved, Save(external).Status);
        byte[] before = File.ReadAllBytes(FilePath);

        StatusBarWriteResult conflict = Save(Sample with { IsEnabled = false }, read);
        Assert.Equal(StatusBarWriteStatus.Conflict, conflict.Status);
        Assert.False(conflict.Succeeded);
        Assert.Null(conflict.Revision);
        Assert.Equal(StorageDiagnosticCode.StatusBarConflict, Assert.Single(conflict.Diagnostics).Code);
        Assert.Equal(before, File.ReadAllBytes(FilePath));

        // Created, or removed, elsewhere.
        Assert.Equal(StatusBarWriteStatus.Conflict, Save(Sample with { IsEnabled = false }, StatusBarRevision.None).Status);
        File.Delete(FilePath);
        Assert.Equal(StatusBarWriteStatus.Conflict, Save(Sample with { IsEnabled = false }, read).Status);

        // What is stored already is what was asked for: nothing is lost.
        Save(external, StatusBarRevision.None);
        Assert.Equal(StatusBarWriteStatus.Unchanged, Save(external, read).Status);
    }

    [Fact]
    public void ReformattingOrReorderingTheFileIsNoConflict()
    {
        string text = Valid();
        StatusBarRevision revision = Read().Revision!;
        WriteFile(text.Replace("\n", "\r\n", StringComparison.Ordinal).Replace("  ", "\t", StringComparison.Ordinal));
        Assert.Equal(revision, Read().Revision);
        Assert.Equal(StatusBarWriteStatus.Saved, Save(Sample with { IsEnabled = false }, revision).Status);
    }

    [Fact]
    public async Task OfConcurrentEditsFromOneRevisionExactlyOneIsSaved()
    {
        Save(Sample);
        StatusBarRevision revision = Read().Revision!;
        StatusBarConfiguration[] edits = [.. Enumerable.Range(0, 16).Select(i => Sample with { Appearance = Sample.Appearance with { Margin = i + 1 } })];
        StatusBarWriteStatus[] results = await Task.WhenAll(edits.Select(edit => Task.Run(() => Save(edit, revision, Store(TimeSpan.FromSeconds(30))).Status, Token)));
        Assert.Single(results, StatusBarWriteStatus.Saved);
        Assert.Equal(15, results.Count(status => status == StatusBarWriteStatus.Conflict));
        Assert.Equal(edits[Array.IndexOf(results, StatusBarWriteStatus.Saved)], Read().Configuration);
    }

    public static TheoryData<string, string> Edits { get; } = new()
    {
        { "\"schemaVersion\": 1", "\"schemaVersion\": 0" },
        { "\"schemaVersion\": 1", "\"schemaVersion\": 1.0" },
        { "\"schemaVersion\": 1", "\"schemaVersion\": \"1\"" },
        { "\"schemaVersion\": 1,", "\"schemaVersion\": 1, \"schemaVersion\": 1," },
        { "\"schemaVersion\": 1,", "\"schemaVersion\": 1, \"extra\": 1," },
        { "\"schemaVersion\": 1,", string.Empty },
        { "\"bars\": [", "\"Bars\": [" },
        { "\"enabled\": true", "\"enabled\": \"true\"" },
        { "\"enabled\": true", "\"enabled\": 1" },
        { "\"enabled\": true", "\"enabled\": null" },
        { "\"enabled\": true", "\"Enabled\": true" },
        { "\"margin\": 0", "\"margin\": -0" },
        { "\"margin\": 0", "\"margin\": 0.0" },
        { "\"enabled\": true,", string.Empty },
        { "\"enabled\": true,", "\"enabled\": true, \"enabled\": true," },
        { "\"enabled\": true,", "\"enabled\": true, \"note\": \"x\"," },
        { "\"position\": \"top\"", "\"position\": \"Top\"" },
        { "\"position\": \"top\"", "\"position\": \"left\"" },
        { "\"mode\": \"floating\"", "\"mode\": \"reserved\"" },
        { "\"mode\": \"selected\"", "\"mode\": \"primary\"" },
        { "\"mode\": \"selected\"", "\"mode\": \"other\"" },
        { "\"id\": ", "\"id\": \"\", \"x\": " },
        { "\"id\": \"", "\"id\": \"\\u0001" },
        { "\"id\": \"", "\"id\": \"a b" },
        { "\"theme\": \"dark\"", "\"theme\": \"neon\"" },
        { "\"#202329\"", "\"#20232\"" },
        { "\"#202329\"", "\"red\"" },
        { "\"#202329\"", "null" },
        { "\"#202329\"", "\"#E5E7EB\"" },
        { "\"#202329\"", "2105129" },
        { "\"Cascadia Mono\"", "\"file:///C:/f.ttf#F\"" },
        { "\"Cascadia Mono\"", "\"a\\ud800\"" },
        { "\"Cascadia Mono\"", "null" },
        { "\"fontSize\": 14", "\"fontSize\": 14.5" },
        { "\"fontSize\": 14", "\"fontSize\": 1e1" },
        { "\"fontSize\": 14", "\"fontSize\": -14" },
        { "\"fontSize\": 14", "\"fontSize\": NaN" },
        { "\"fontSize\": 14", "\"fontSize\": Infinity" },
        { "\"fontSize\": 14", "\"fontSize\": \"14\"" },
        { "\"fontSize\": 14", "\"fontSize\": 014" },
        { "\"fontSize\": 14", "\"fontSize\": 25" },
        { "\"fontSize\": 14", "\"fontSize\": 99999999999" },
        { "\"height\": 40", "\"height\": 81" },
        { "\"height\": 40", "\"height\": 23" },
        { "\"backgroundOpacityPercent\": 80", "\"backgroundOpacityPercent\": 49" },
        { "\"margin\": 0,", string.Empty },
        { "\"system-info.5s.ps1\"", "\"../a.ps1\"" },
        { "\"system-info.5s.ps1\"", "\"w\\\\a.ps1\"" },
        { "\"system-info.5s.ps1\"", "\"a.exe\"" },
        { "\"system-info.5s.ps1\"", "1" },
        { "\"system-info.5s.ps1\"", "\"a\\udc00.ps1\"" },
        { "\"system-info.5s.ps1\"", "\"CLOCK.1s.ps1\"" },
        { "\"b.py\"", "\"clock.1s.ps1\"" },
        { "\"layout\": {", "\"layout\": { \"top\": []," },
        { "\"cen", "\"c\\ud800en" },
        { "\"schemaVersion\": 1,", "\"schemaVersion\": 1, // comment\n" },
        { "  ]\n}\n", "  ],\n}\n" },
    };

    [Theory]
    [MemberData(nameof(Edits))]
    public void AnythingButExactlyTheSchemaIsCorruptAndNeverOverwritten(string replace, string with)
    {
        string valid = Valid();
        Assert.Contains(replace, valid, StringComparison.Ordinal);
        int at = valid.IndexOf(replace, StringComparison.Ordinal);
        WriteFile(string.Concat(valid.AsSpan(0, at), with, valid.AsSpan(at + replace.Length)));
        AssertCorrupt();
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("{} {}")]
    [InlineData("""{"schemaVersion":1}""")]
    [InlineData("""{"schemaVersion":1,"bars":{}}""")]
    [InlineData("""{"schemaVersion":1,"bars":[1]}""")]
    [InlineData("""{"schemaVersion":1,"bars":[{}]}""")]
    [InlineData("""{"schemaVersion":1,"bars":[[[[[[[[[[]]]]]]]]]]}""")]
    [InlineData("""{"schemaVersion":1,"b\ud800ars":[]}""")]
    public void InvalidDocumentsAreCorruptAndNeverOverwritten(string content)
    {
        WriteFile(content);
        AssertCorrupt();
    }

    private void AssertCorrupt()
    {
        byte[] before = File.ReadAllBytes(FilePath);
        StatusBarReadResult read = Read();
        Assert.Equal(StatusBarReadStatus.Corrupt, read.Status);
        Assert.False(read.Succeeded);
        Assert.Null(read.Configuration);
        Assert.Null(read.Revision);
        Assert.Equal(StorageDiagnosticCode.StatusBarCorrupt, Assert.Single(read.Diagnostics).Code);
        Assert.Equal(StatusBarWriteStatus.Unavailable, Save(Sample, StatusBarRevision.None).Status);
        Assert.Equal(before, File.ReadAllBytes(FilePath));
        Assert.Empty(System.IO.Directory.GetFiles(Directory, "*.tmp"));
    }

    [Fact]
    public void InvalidUtf8IsRejectedAnywhere()
    {
        byte[] valid = Encoding.UTF8.GetBytes(Valid());
        int index = Array.IndexOf(valid, (byte)'C', 300);
        valid[index] = 0xFF;
        WriteFile(valid);
        AssertCorrupt();
        WriteFile([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("""{"schemaVersion":1,"bars":[]}""")]);
        AssertCorrupt();
    }

    [Fact]
    public void ANewerVersionIsUnsupportedNotCorruptAndNeverOverwritten()
    {
        string newer = """{"schemaVersion":2,"whatever":{"x":[1,2]}}""";
        WriteFile(newer);
        Assert.Equal(StatusBarReadStatus.UnsupportedVersion, Read().Status);
        Assert.Null(Read().Configuration);
        Assert.Equal(StatusBarWriteStatus.Unavailable, Save(Sample, StatusBarRevision.None).Status);
        Assert.Equal(newer, File.ReadAllText(FilePath));
    }

    [Fact]
    public void RootsAreBoundedUniqueAndNotEvicted()
    {
        for (int i = 0; i < StatusBarStore.MaxRoots; i++)
        {
            Assert.Equal(StatusBarWriteStatus.Saved, Save(Sample, StatusBarRevision.None, root: Path.Combine(_env.Base, $"root{i}")).Status);
        }

        byte[] before = File.ReadAllBytes(FilePath);
        StatusBarWriteResult full = Save(Sample, StatusBarRevision.None);
        Assert.Equal(StatusBarWriteStatus.Rejected, full.Status);
        Assert.Equal(StorageDiagnosticCode.StatusBarTooManyRoots, Assert.Single(full.Diagnostics).Code);
        Assert.Equal(before, File.ReadAllBytes(FilePath));
        Assert.Equal(StatusBarWriteStatus.Saved, Save(Sample with { IsEnabled = false }, root: Path.Combine(_env.Base, "ROOT0")).Status);

        // One more, and one twice (ignoring case), in the file itself.
        string one = Encoding.UTF8.GetString(StatusBarSerializer.Serialize(PluginRoot.Create(@"C:\p"), Sample));
        string Document(IEnumerable<string> bars) => $$"""{"schemaVersion":1,"bars":[{{string.Join(',', bars)}}]}""";
        string At(int i) => one.Replace("C:\\\\p", $"C:\\\\p{i}", StringComparison.Ordinal);
        WriteFile(Document(Enumerable.Range(0, 16).Select(At)));
        Assert.Equal(StatusBarReadStatus.Loaded, Read(@"C:\p7").Status);
        WriteFile(Document(Enumerable.Range(0, 17).Select(At)));
        Assert.Equal(StatusBarReadStatus.Corrupt, Read(@"C:\p7").Status);
        Assert.Equal(StorageDiagnosticCode.StatusBarTooManyRoots, Assert.Single(Read(@"C:\p7").Diagnostics).Code);
        WriteFile(Document([one, one.Replace("C:\\\\p", "c:\\\\P", StringComparison.Ordinal)]));
        Assert.Equal(StatusBarReadStatus.Corrupt, Read(@"C:\p").Status);
    }

    [Fact]
    public void WidgetsAreBoundedInTheFileAndWhenSaving()
    {
        ImmutableArray<PluginId> ids = [.. Enumerable.Range(0, 65).Select(i => Id($"p{i}.ps1"))];
        StatusBarConfiguration full = Sample with { Layout = new StatusBarLayout(ids[..30], ids[30..60], ids[60..64]) };
        Assert.Equal(StatusBarWriteStatus.Saved, Save(full).Status);
        Assert.Equal(full, Read().Configuration);
        Assert.Equal(StatusBarWriteStatus.Rejected, Save(Sample with { Layout = new StatusBarLayout(ids, [], []) }).Status);
        string text = File.ReadAllText(FilePath);
        WriteFile(text.Replace("\"p63.ps1\"", "\"p63.ps1\", \"p64.ps1\"", StringComparison.Ordinal));
        AssertCorrupt();
    }

    [Fact]
    public void TheFileSizeIsBoundedOnReadingAndWriting()
    {
        string valid = Valid();
        WriteFile(valid + new string(' ', StatusBarStore.MaxBytes - valid.Length));
        Assert.Equal(StatusBarReadStatus.Loaded, Read().Status);
        WriteFile(valid + new string(' ', StatusBarStore.MaxBytes - valid.Length + 1));
        Assert.Equal(StatusBarReadStatus.Corrupt, Read().Status);
        Assert.Equal(StorageDiagnosticCode.StatusBarTooLarge, Assert.Single(Read().Diagnostics).Code);
        Assert.Equal(StatusBarWriteStatus.Unavailable, Save(Sample, StatusBarRevision.None).Status);

        // Identities that fit in number but not in bytes.
        File.Delete(FilePath);
        string deep = string.Join('/', Enumerable.Repeat(new string('d', 480), 8));
        ImmutableArray<PluginId> ids = [.. Enumerable.Range(0, 64).Select(i => Id($"{deep}/p{i}.ps1"))];
        StatusBarConfiguration large = Sample with { Layout = new StatusBarLayout(ids, [], []) };
        Assert.Equal(StatusBarWriteStatus.Saved, Save(large, root: Path.Combine(_env.Base, "one")).Status);
        StatusBarWriteResult result = Save(large, root: Path.Combine(_env.Base, "two"));
        Assert.Equal(StatusBarWriteStatus.Rejected, result.Status);
        Assert.Equal(StorageDiagnosticCode.StatusBarTooLarge, Assert.Single(result.Diagnostics).Code);
        Assert.Equal(StatusBarReadStatus.Missing, Read(Path.Combine(_env.Base, "two")).Status);
    }

    [Fact]
    public void UnacceptableSettingsAndOverlappingRootsAreRejected()
    {
        Assert.Equal(StatusBarWriteStatus.Rejected, Save(Sample with { Appearance = Sample.Appearance with { Height = 0 } }).Status);
        Assert.Equal(StatusBarWriteStatus.Rejected, Save(Sample, StatusBarRevision.None, root: "relative").Status);
        foreach (string root in new[] { Directory, _env.Base, Path.Combine(Directory, "plugins") })
        {
            Assert.Equal(StatusBarWriteStatus.Rejected, Save(Sample, StatusBarRevision.None, root: root).Status);
            Assert.Equal(StatusBarReadStatus.Unavailable, Read(root).Status);
            Assert.Null(Read(root).Configuration);
        }

        Assert.False(System.IO.Directory.Exists(Directory));
        Assert.Throws<ArgumentException>(() => new StatusBarStore("relative"));
        Assert.Throws<ArgumentException>(() => new StatusBarStore(@"\\server\share\settings"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StatusBarStore(Directory, new StatusBarStoreOptions { LockTimeout = TimeSpan.FromMinutes(2) }));
    }

    [Fact]
    public void LinksHardLinksAndDirectoriesAreNotFollowedOrReplaced()
    {
        const string Content = """{"schemaVersion":1,"bars":[]}""";
        string outside = System.IO.Directory.CreateDirectory(Path.Combine(_env.Base, "outside")).FullName;
        string target = Path.Combine(outside, "target.json");
        File.WriteAllText(target, Content);
        void AssertUnavailable()
        {
            Assert.Equal(StatusBarReadStatus.Unavailable, Read().Status);
            Assert.Equal(StatusBarWriteStatus.Unavailable, Save(Sample, StatusBarRevision.None).Status);
        }

        if (TemporaryDirectory.TryCreateJunction(Directory, outside))
        {
            AssertUnavailable();
            System.IO.Directory.Delete(Directory);
        }

        System.IO.Directory.CreateDirectory(Directory);
        if (TemporaryDirectory.TryCreateFileSymbolicLink(FilePath, target))
        {
            AssertUnavailable();
            File.Delete(FilePath);
        }

        if (TrustTestEnvironment.TryCreateHardLink(FilePath, target))
        {
            AssertUnavailable();
            File.Delete(FilePath);
        }

        System.IO.Directory.CreateDirectory(FilePath);
        AssertUnavailable();
        Assert.Equal(Content, File.ReadAllText(target));
    }

    [Fact]
    public void AHeldLockTimesOutAndCancellationEndsTheWait()
    {
        Save(Sample);
        StatusBarRevision revision = Read().Revision!;
        using (var held = new FileStream(FilePath + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            StatusBarWriteResult write = Save(Sample with { IsEnabled = false }, revision, Store(TimeSpan.FromMilliseconds(50)));
            Assert.Equal(StatusBarWriteStatus.Unavailable, write.Status);
            Assert.Equal(StorageDiagnosticCode.StatusBarLockFailed, Assert.Single(write.Diagnostics).Code);
            Assert.Equal(StatusBarReadStatus.Unavailable, Store(TimeSpan.FromMilliseconds(50)).Read(_env.Root, Token).Status);

            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            Assert.Throws<OperationCanceledException>(() => Store(TimeSpan.FromSeconds(60)).Save(_env.Root, Sample with { IsEnabled = false }, revision, cancellation.Token));
        }

        // The preferences have a lock of their own.
        using (var held = new FileStream(Path.Combine(Directory, "plugins.json.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(StatusBarWriteStatus.Saved, Save(Sample with { IsEnabled = false }, revision, Store(TimeSpan.FromMilliseconds(50))).Status);
        }
    }

    [Fact]
    public void AFailedPublicationLeavesThePreviousSettingsAndNoTemporaryFile()
    {
        Save(Sample);
        StatusBarConfiguration other = Sample with { IsEnabled = false };
        byte[] before = File.ReadAllBytes(FilePath);
        using (var blocker = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            // Open for reading elsewhere without sharing deletion: it cannot be replaced now.
            StatusBarWriteResult write = Save(other);
            Assert.Equal(StatusBarWriteStatus.Unavailable, write.Status);
            Assert.Equal(StorageDiagnosticCode.StatusBarWriteFailed, Assert.Single(write.Diagnostics).Code);
        }

        Assert.Equal(before, File.ReadAllBytes(FilePath));
        Assert.Empty(System.IO.Directory.GetFiles(Directory, "*.tmp"));

        string? seen = null;
        StatusBarStore failing = Store(hooks: new StatusBarStoreTestHooks
        {
            BeforePublish = temporary =>
            {
                seen = temporary;
                throw new IOException("injected");
            },
        });
        Assert.Equal(StatusBarWriteStatus.Unavailable, Save(other, store: failing).Status);
        Assert.Equal(Directory, Path.GetDirectoryName(seen));
        Assert.False(File.Exists(seen));
        Assert.Equal(before, File.ReadAllBytes(FilePath));
        Assert.Equal(Sample, Read().Configuration);
    }

    [Fact]
    public void CancellationIsObservedBeforeTheWriteAndTheOutcomeIsReportedAfterIt()
    {
        using var early = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => Store(hooks: new StatusBarStoreTestHooks { Locked = early.Cancel }).Save(_env.Root, Sample, StatusBarRevision.None, early.Token));
        Assert.Equal(StatusBarReadStatus.Missing, Read().Status);

        using var late = new CancellationTokenSource();
        StatusBarWriteResult result = Store(hooks: new StatusBarStoreTestHooks { BeforePublish = _ => late.Cancel() }).Save(_env.Root, Sample, StatusBarRevision.None, late.Token);
        Assert.Equal(StatusBarWriteStatus.Saved, result.Status);
        Assert.Equal(Sample, Read().Configuration);
        Assert.Throws<OperationCanceledException>(() => Store().Read(_env.Root, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void SavingTouchesNeitherApprovalsNorPreferences()
    {
        _env.Write("a.ps1", "x");
        TrayWisp.Runtime.Trust.PluginTrustService trust = _env.Service();
        _env.Approve(trust, "a.ps1");
        var preferences = new PluginPreferenceStore(Directory);
        preferences.SetEnabled(_env.Root, Id("b.ps1"), enabled: false, Token);
        string approvals = _env.StoreText();
        string disabled = File.ReadAllText(preferences.FilePath);

        StatusBarConfiguration layout = Sample with { Layout = new StatusBarLayout([Id("a.ps1"), Id("b.ps1"), Id("never-seen.ps1")], [], []) };
        Assert.Equal(StatusBarWriteStatus.Saved, Save(layout).Status);
        Assert.Equal(approvals, _env.StoreText());
        Assert.Equal(disabled, File.ReadAllText(preferences.FilePath));
        Assert.Equal(PluginTrustStatus.Approved, _env.Check(trust, "a.ps1").Status);
        Assert.NotEqual(PluginTrustStatus.Approved, _env.Check(trust, "never-seen.ps1").Status);
        Assert.False(preferences.Read(_env.Root, Token).Enablement.IsEnabled(Id("b.ps1")));
        Assert.Equal(StatusBarWriteStatus.Saved, Save(StatusBarConfiguration.Default).Status);
        Assert.Equal(PluginTrustStatus.Approved, _env.Check(trust, "a.ps1").Status);
    }
}
