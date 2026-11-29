using TrayWisp.Core.Plugins;
using TrayWisp.Desktop.Tray;
using TrayWisp.Desktop.Ui;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// The bound on information windows, through the window seam: no real window is created.
public sealed class InformationWindowTests
{
    private sealed class FakeWindow : IInformationWindow
    {
        private Action? _closed;

        public event Action? Closed
        {
            add => _closed += value;
            remove => _closed -= value;
        }

        public int Handlers => _closed?.GetInvocationList().Length ?? 0;

        public InfoContent? Content { get; private set; }

        public int Presented { get; private set; }

        public bool IsClosed { get; private set; }

        public int CloseAttempts { get; private set; }

        // Closing does not raise Closed: the manager only has Close's return.
        public bool Silent { get; set; }

        // Closing succeeds (Closed is raised) and then throws.
        public bool ThrowAfterClosed { get; set; }

        public Action? Presenting { get; set; }

        public bool FailPresent { get; set; }

        public bool FailClose { get; set; }

        public void SetContent(InfoContent content)
        {
            Assert.False(IsClosed);
            Content = content;
        }

        public void Present()
        {
            Presenting?.Invoke();
            if (FailPresent)
            {
                throw new InvalidOperationException("present");
            }

            Presented++;
        }

        // As a native window: closing raises Closed.
        public void Close()
        {
            CloseAttempts++;
            if (FailClose)
            {
                throw new NotSupportedException("close");
            }

            IsClosed = true;
            if (!Silent)
            {
                _closed?.Invoke();
            }

            if (ThrowAfterClosed)
            {
                throw new NotSupportedException("after");
            }
        }

        // The user closes the window.
        public void CloseByUser()
        {
            IsClosed = true;
            _closed?.Invoke();
        }
    }

    private readonly List<FakeWindow> _created = [];
    private readonly List<Exception> _closeFailures = [];

    private InformationWindows Windows(Action<FakeWindow>? prepare = null) => new(
        () =>
        {
            var window = new FakeWindow();
            prepare?.Invoke(window);
            _created.Add(window);
            return window;
        },
        _closeFailures.Add);

    private static InfoContent Content(string text) => new("Title", [("Plugin identity", text)], []);

    [Fact]
    public void HundredsOfIdentitiesShareOneWindowWithOneHandler()
    {
        InformationWindows windows = Windows();
        for (int i = 0; i < 1000; i++)
        {
            windows.Show(InformationKind.Plugin, Content($"plugin{i}.ps1"));
            Assert.Equal(1, windows.Count);
        }

        FakeWindow window = Assert.Single(_created);
        Assert.Equal(1, window.Handlers);
        Assert.Equal(1000, window.Presented);
        Assert.Equal(("Plugin identity", "plugin999.ps1"), Assert.Single(window.Content!.Fields));

        // One per kind.
        windows.Show(InformationKind.Status, Content("s"));
        windows.Show(InformationKind.ApprovalHelp, Content("h"));
        windows.Show(InformationKind.Status, Content("s2"));
        Assert.Equal(Enum.GetValues<InformationKind>().Length, windows.Count);
        Assert.Equal(3, _created.Count);
    }

    [Fact]
    public void AClosedWindowIsForgottenAndReplacedByOneNewWindow()
    {
        InformationWindows windows = Windows();
        for (int i = 0; i < 200; i++)
        {
            windows.Show(InformationKind.Plugin, Content($"plugin{i}.ps1"));
            _created[^1].Close();
            Assert.Equal(0, windows.Count);
        }

        Assert.Equal(200, _created.Count);
        Assert.All(_created, window => Assert.Equal((0, true), (window.Handlers, window.IsClosed)));
    }

    [Fact]
    public void AWindowThatCannotBeShownIsNotKept()
    {
        bool fail = true;
        InformationWindows windows = Windows(window => window.FailPresent = fail);
        Assert.Throws<InvalidOperationException>(() => windows.Show(InformationKind.Plugin, Content("a")));
        Assert.Equal(0, windows.Count);
        Assert.Equal((0, true), (_created[0].Handlers, _created[0].IsClosed));
        Assert.Empty(_closeFailures);
        fail = false;
        windows.Show(InformationKind.Plugin, Content("b"));
        Assert.Equal(1, windows.Count);
    }

    [Fact]
    public void AWindowThatCanNeitherBeShownNorClosedStaysOwned()
    {
        InformationWindows windows = Windows(window => (window.FailPresent, window.FailClose) = (true, true));

        // However often it is asked for: one window, one handler, the presentation's failure, and the cleanup's reported.
        for (int i = 1; i <= 50; i++)
        {
            Assert.Equal("present", Assert.Throws<InvalidOperationException>(() => windows.Show(InformationKind.Plugin, Content("a"))).Message);
            FakeWindow only = Assert.Single(_created);
            Assert.Equal((1, 1, i, false), (windows.Count, only.Handlers, only.CloseAttempts, only.IsClosed));
            Assert.Equal(i, _closeFailures.Count);
            Assert.All(_closeFailures, failure => Assert.IsType<NotSupportedException>(failure));
        }

        // The other kinds are not affected.
        Assert.Throws<InvalidOperationException>(() => windows.Show(InformationKind.Status, Content("s")));
        Assert.Equal((2, 2), (windows.Count, _created.Count));

        // Once it can be closed, the failing presentation releases it, and only then is another one created.
        FakeWindow window = _created[0];
        window.FailClose = false;
        Assert.Throws<InvalidOperationException>(() => windows.Show(InformationKind.Plugin, Content("b")));
        Assert.Equal((1, 0, true), (windows.Count, window.Handlers, window.IsClosed));
        Assert.Throws<InvalidOperationException>(() => windows.Show(InformationKind.Plugin, Content("c")));
        Assert.Equal(3, _created.Count);
    }

    [Fact]
    public void AnOwnedWindowThatCanBeShownAgainIsReused()
    {
        InformationWindows windows = Windows(window => (window.FailPresent, window.FailClose) = (true, true));
        Assert.Throws<InvalidOperationException>(() => windows.Show(InformationKind.Plugin, Content("a")));
        FakeWindow window = Assert.Single(_created);
        window.FailPresent = false;
        windows.Show(InformationKind.Plugin, Content("b"));
        Assert.Single(_created);
        Assert.Equal((1, 1, 1), (windows.Count, window.Handlers, window.Presented));
        Assert.Equal(("Plugin identity", "b"), Assert.Single(window.Content!.Fields));

        // Its end, by whatever means, releases it.
        window.CloseByUser();
        Assert.Equal((0, 0), (windows.Count, window.Handlers));
    }

    [Fact]
    public void ClosingAllAttemptsEveryWindowAndReportsAFailureAfterwards()
    {
        InformationWindows windows = Windows();
        foreach (InformationKind kind in Enum.GetValues<InformationKind>())
        {
            windows.Show(kind, Content("x"));
        }

        FakeWindow failing = _created[0];
        failing.FailClose = true;
        for (int i = 1; i <= 10; i++)
        {
            Assert.Throws<NotSupportedException>(windows.CloseAll);
            Assert.Equal((1, 1, i, false), (windows.Count, failing.Handlers, failing.CloseAttempts, failing.IsClosed));
            Assert.All(_created.Skip(1), window => Assert.Equal((0, 1, true), (window.Handlers, window.CloseAttempts, window.IsClosed)));
        }

        // Not replaced by a second one while it exists.
        windows.Show(InformationKind.Plugin, Content("y"));
        Assert.Equal(3, _created.Count);
        failing.FailClose = false;
        windows.CloseAll();
        Assert.Equal((0, 0, true), (windows.Count, failing.Handlers, failing.IsClosed));
        windows.CloseAll();
        Assert.Equal(11, failing.CloseAttempts);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AClosureIsConfirmedByItsReturnOrByTheClosedEvent(bool silent, bool throwAfterClosed)
    {
        InformationWindows windows = Windows();
        windows.Show(InformationKind.Plugin, Content("x"));
        FakeWindow window = Assert.Single(_created);
        (window.Silent, window.ThrowAfterClosed) = (silent, throwAfterClosed);
        Exception? failure = Record.Exception(windows.CloseAll);
        Assert.Equal(throwAfterClosed, failure is NotSupportedException);
        Assert.Equal((0, 0, true), (windows.Count, window.Handlers, window.IsClosed));
        windows.CloseAll();
        Assert.Equal(1, window.CloseAttempts);
    }

    [Fact]
    public void AWindowClosedDuringItsFailingPresentationIsNotClosedAgain()
    {
        InformationWindows windows = Windows();
        windows.Show(InformationKind.Plugin, Content("x"));
        FakeWindow window = Assert.Single(_created);
        window.Presenting = () =>
        {
            window.CloseByUser();
            throw new InvalidOperationException("present");
        };
        Assert.Throws<InvalidOperationException>(() => windows.Show(InformationKind.Plugin, Content("y")));
        Assert.Equal((0, 0, 0), (windows.Count, window.Handlers, window.CloseAttempts));
        windows.Show(InformationKind.Plugin, Content("z"));
        Assert.Equal((1, 2), (windows.Count, _created.Count));
    }

    [Fact]
    public async Task RequestsForHundredsOfComingAndGoingPluginsStayBoundedAndKeepFullIdentities()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync();
        InformationWindows windows = Windows();
        string previous = string.Empty;
        for (int i = 0; i < 300; i++)
        {
            string id = $"folder{i}/{new string('n', 120)}-{i}.ps1";
            if (previous.Length > 0)
            {
                harness.Ops.Delete(previous);
            }

            harness.Ops.Add(id);
            await harness.Scheduling.RescanAsync();
            await harness.SettleAsync();
            harness.Shell.Plugin(id).Click(new HostMenuCommand(HostCommandKind.ShowPluginInfo, PluginId.Create(id)));
            windows.Show(harness.Ui.Information[^1].Kind, harness.Ui.Information[^1].Content);
            Assert.Contains(("Plugin identity", id), _created[^1].Content!.Fields);
            Assert.Contains(("Plugin folder", HostHarness.State.Root), _created[^1].Content!.Fields);
            previous = id;
        }

        Assert.Single(_created);
        Assert.Equal(1, windows.Count);
        Assert.Equal(1, _created[0].Handlers);
    }

    [Fact]
    public async Task InformationIsMarkedAsASnapshotAlsoAfterRemovalAndReappearance()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        PluginId id = PluginId.Create("a.ps1");
        static void AssertSnapshot(HostHarness harness, InfoContent content)
        {
            (string Label, string Value) field = Assert.Single(content.Fields, field => field.Label == "Snapshot (does not update)");
            Assert.Contains($"revision {harness.Host.Snapshot.Revision};", field.Value, StringComparison.Ordinal);
        }

        AssertSnapshot(harness, TrayPresenter.PluginInformation(id, harness.Host.Snapshot, HostHarness.State));
        AssertSnapshot(harness, TrayPresenter.HostStatusInformation(harness.Host.Snapshot, HostHarness.State, []));

        harness.Ops.Delete("a.ps1");
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        InfoContent removed = TrayPresenter.PluginInformation(id, harness.Host.Snapshot, HostHarness.State);
        AssertSnapshot(harness, removed);
        Assert.Contains(("Plugin identity", "a.ps1"), removed.Fields);
        Assert.Contains(removed.Paragraphs, paragraph => paragraph.Contains("no longer tracked", StringComparison.Ordinal));

        harness.Ops.Add("a.ps1");
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        InfoContent again = TrayPresenter.PluginInformation(id, harness.Host.Snapshot, HostHarness.State);
        AssertSnapshot(harness, again);
        Assert.Contains(again.Fields, field => field.Label == "Status");
    }
}
