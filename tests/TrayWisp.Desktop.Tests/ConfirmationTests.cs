using TrayWisp.Desktop.Tray;
using TrayWisp.Desktop.Ui;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// Ownership and authorization of the confirmation window, through the window seam: no real window is shown. The UI thread is
// the test's thread; queued work runs when the test pumps it.
public sealed class ConfirmationTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private sealed class FakeWindow : IConfirmationWindow
    {
        private Action? _closed;
        private Action<bool>? _answered;

        public event Action? Closed
        {
            add => _closed += value;
            remove => _closed -= value;
        }

        public event Action<bool>? Answered
        {
            add => _answered += value;
            remove => _answered -= value;
        }

        public int Handlers => (_closed?.GetInvocationList().Length ?? 0) + (_answered?.GetInvocationList().Length ?? 0);

        public bool Presented { get; private set; }

        public bool IsClosed { get; private set; }

        public int CloseAttempts { get; private set; }

        public bool FailPresent { get; set; }

        public bool FailClose { get; set; }

        public bool ThrowAfterClosed { get; set; }

        public Action? Closing { get; set; }

        public void Present()
        {
            if (FailPresent)
            {
                throw new InvalidOperationException("present");
            }

            Presented = true;
        }

        public void Close()
        {
            CloseAttempts++;
            Closing?.Invoke();
            if (FailClose)
            {
                throw new NotSupportedException("close");
            }

            CloseByUser();
            if (ThrowAfterClosed)
            {
                throw new NotSupportedException("after");
            }
        }

        // The user closes the window without a button.
        public void CloseByUser()
        {
            IsClosed = true;
            _closed?.Invoke();
        }

        // The user presses a button.
        public void Press(bool confirm) => _answered?.Invoke(confirm);
    }

    private readonly List<FakeWindow> _created = [];
    private readonly List<Exception> _closeFailures = [];
    private readonly ManualDispatcher _dispatcher = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ConfirmationContent Content { get; } = new("Title", "Heading", [("Plugin identity", "a.ps1")], true, ["x"], ["note"], "Run");

    private Confirmations Create(Action<FakeWindow>? prepare = null) => new(
        _ =>
        {
            var window = new FakeWindow();
            prepare?.Invoke(window);
            _created.Add(window);
            return window;
        },
        _dispatcher,
        _closeFailures.Add);

    private static Task<bool> Ask(Confirmations confirmations) => confirmations.ConfirmAsync(Content, Token);

    // A request that fails before it has a window to wait for: it throws to its caller, not through its task.
    private static string AskFails<T>(Confirmations confirmations)
        where T : Exception
    {
        Action request = () => _ = Ask(confirmations);
        return Assert.Throws<T>(request).Message;
    }

    private static async Task AssertAnswerAsync(bool expected, Task<bool> answer)
    {
        Assert.True(answer.IsCompleted);
        Assert.Equal(expected, await answer.WaitAsync(Guard, Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAnswerClosesTheWindowAndIsItsButton(bool confirm)
    {
        Confirmations confirmations = Create();
        Task<bool> answer = Ask(confirmations);
        FakeWindow window = Assert.Single(_created);
        Assert.True(window.Presented);
        Assert.False(answer.IsCompleted);
        window.Press(confirm);
        await AssertAnswerAsync(confirm, answer);
        Assert.Equal((0, 0, true), (confirmations.Count, window.Handlers, window.IsClosed));
    }

    [Fact]
    public async Task ClosingTheWindowIsANo()
    {
        Confirmations confirmations = Create();
        Task<bool> answer = Ask(confirmations);
        _created[0].CloseByUser();
        await AssertAnswerAsync(false, answer);
        Assert.Equal((0, 0), (confirmations.Count, _created[0].Handlers));

        answer = Ask(confirmations);
        confirmations.CloseAll();
        await AssertAnswerAsync(false, answer);
        Assert.Equal((0, 0), (confirmations.Count, _created[1].Handlers));
    }

    [Fact]
    public void AWindowThatCannotBeShownIsClosedAndForgotten()
    {
        Confirmations confirmations = Create(window => window.FailPresent = true);
        Assert.Equal("present", AskFails<InvalidOperationException>(confirmations));
        Assert.Equal((0, 0, true), (confirmations.Count, _created[0].Handlers, _created[0].IsClosed));
        Assert.Empty(_closeFailures);
        AskFails<InvalidOperationException>(confirmations);
        Assert.Equal((2, 0), (_created.Count, confirmations.Count));
    }

    [Fact]
    public async Task AWindowThatCanNeitherBeShownNorClosedStaysOwnedAndConfirmsNothing()
    {
        bool fail = true;
        Confirmations confirmations = Create(window => (window.FailPresent, window.FailClose) = (fail, fail));
        Assert.Equal("present", AskFails<InvalidOperationException>(confirmations));
        FakeWindow window = Assert.Single(_created);
        Assert.IsType<NotSupportedException>(Assert.Single(_closeFailures));

        // No other window is created while it exists, however often one is requested, and each request fails.
        for (int i = 0; i < 50; i++)
        {
            AskFails<NotSupportedException>(confirmations);
            Assert.Throws<NotSupportedException>(confirmations.CloseAll);
            Assert.Single(_created);
            Assert.Equal((1, 2, false), (confirmations.Count, window.Handlers, window.IsClosed));
        }

        // Pressing its buttons only tries to close it again.
        int attempts = window.CloseAttempts;
        window.Press(true);
        Assert.Equal((attempts + 1, 1), (window.CloseAttempts, confirmations.Count));
        window.FailClose = false;
        window.Press(true);
        Assert.Equal((0, 0, true), (confirmations.Count, window.Handlers, window.IsClosed));

        // The next request has its own window and its own answer.
        fail = false;
        Task<bool> answer = Ask(confirmations);
        Assert.Equal((2, 1), (_created.Count, confirmations.Count));
        Assert.False(answer.IsCompleted);
        _created[1].Press(true);
        await AssertAnswerAsync(true, answer);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAnswerWhoseWindowDoesNotCloseIsANoAndStaysOne(bool confirm)
    {
        Confirmations confirmations = Create(window => window.FailClose = true);
        Task<bool> answer = Ask(confirmations);
        FakeWindow window = Assert.Single(_created);
        window.Press(confirm);
        await AssertAnswerAsync(false, answer);
        Assert.IsType<NotSupportedException>(Assert.Single(_closeFailures));
        Assert.Equal((1, 2), (confirmations.Count, window.Handlers));

        // Not even when a later press closes it.
        window.FailClose = false;
        window.Press(true);
        await AssertAnswerAsync(false, answer);
        Assert.Equal((0, 0), (confirmations.Count, window.Handlers));
    }

    [Fact]
    public async Task AnAnswerWhoseClosureThrowsAfterClosedIsANoAndTheWindowIsReleased()
    {
        Confirmations confirmations = Create(window => window.ThrowAfterClosed = true);
        Task<bool> answer = Ask(confirmations);
        _created[0].Press(true);
        await AssertAnswerAsync(false, answer);
        Assert.Single(_closeFailures);
        Assert.Equal((0, 0), (confirmations.Count, _created[0].Handlers));
    }

    [Fact]
    public async Task ASecondPressWhileClosingCannotConfirm()
    {
        Confirmations confirmations = Create();
        Task<bool> answer = Ask(confirmations);
        FakeWindow window = _created[0];
        window.Closing = () =>
        {
            window.Closing = null;
            window.Press(true);
        };
        window.Press(false);
        Assert.Equal((0, 0, true), (confirmations.Count, window.Handlers, window.IsClosed));
        Assert.False(await answer.WaitAsync(Guard, Token));
    }

    [Fact]
    public async Task CloseAllAnswersNoEvenWhenTheWindowDoesNotClose()
    {
        Confirmations confirmations = Create(window => window.FailClose = true);
        Task<bool> answer = Ask(confirmations);
        FakeWindow window = Assert.Single(_created);
        Assert.Throws<NotSupportedException>(confirmations.CloseAll);
        await AssertAnswerAsync(false, answer);
        Assert.Equal((1, 2), (confirmations.Count, window.Handlers));
        window.FailClose = false;
        window.Press(true);
        await AssertAnswerAsync(false, answer);
        Assert.Equal((0, 0), (confirmations.Count, window.Handlers));
        confirmations.CloseAll();
    }

    [Fact]
    public async Task ANewRequestAnswersThePreviousOneAndNeverOpensASecondWindow()
    {
        Confirmations confirmations = Create(window => window.FailClose = true);
        Task<bool> first = Ask(confirmations);
        AskFails<NotSupportedException>(confirmations);
        await AssertAnswerAsync(false, first);
        Assert.Single(_created);

        _created[0].FailClose = false;
        Task<bool> second = Ask(confirmations);
        Assert.Equal((2, 1), (_created.Count, confirmations.Count));
        Assert.Equal((0, true), (_created[0].Handlers, _created[0].IsClosed));

        // Late events of the first window do not reach the second one's answer.
        _created[0].Press(true);
        _created[0].CloseByUser();
        Assert.False(second.IsCompleted);
        _created[1].FailClose = false;
        _created[1].Press(true);
        await AssertAnswerAsync(true, second);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancellationAnswersNoAndClosesOnTheUiThread(bool failClose)
    {
        Confirmations confirmations = Create(window => window.FailClose = failClose);
        using var cancellation = new CancellationTokenSource();
        Task<bool> answer = confirmations.ConfirmAsync(Content, cancellation.Token);
        FakeWindow window = Assert.Single(_created);
        await cancellation.CancelAsync();

        // Nothing touched the window on the cancelling thread.
        Assert.Equal((0, 1), (window.CloseAttempts, _dispatcher.Pending));
        Assert.Equal(1, _dispatcher.RunAll());
        await AssertAnswerAsync(false, answer);
        Assert.Equal((failClose ? 1 : 0, failClose ? 2 : 0, !failClose), (confirmations.Count, window.Handlers, window.IsClosed));
        Assert.Equal(failClose ? 1 : 0, _closeFailures.Count);

        window.FailClose = false;
        window.Press(true);
        await AssertAnswerAsync(false, answer);
        Assert.Equal((0, 0), (confirmations.Count, window.Handlers));
    }

    [Fact]
    public async Task APressAfterTheCancellationButBeforeItsDeliveryIsANo()
    {
        Confirmations confirmations = Create();
        using var cancellation = new CancellationTokenSource();
        Task<bool> answer = confirmations.ConfirmAsync(Content, cancellation.Token);
        await cancellation.CancelAsync();
        _created[0].Press(true);
        await AssertAnswerAsync(false, answer);

        // The queued delivery does not affect the next window, nor the closed one.
        Task<bool> next = Ask(confirmations);
        Assert.Equal(1, _dispatcher.RunAll());
        Assert.False(next.IsCompleted);
        Assert.False(_created[1].IsClosed);
        Assert.Equal(1, _created[0].CloseAttempts);
        _created[1].Press(true);
        await AssertAnswerAsync(true, next);
    }

    [Fact]
    public async Task ACancelledRequestCreatesNoWindowAndAnAnsweredOneLeavesNoRegistration()
    {
        Confirmations confirmations = Create();
        using var cancellation = new CancellationTokenSource();
        Task<bool> answer = confirmations.ConfirmAsync(Content, cancellation.Token);
        _created[0].Press(true);
        await AssertAnswerAsync(true, answer);
        await cancellation.CancelAsync();
        Assert.Equal(0, _dispatcher.Pending);
        await AssertAnswerAsync(false, confirmations.ConfirmAsync(Content, cancellation.Token));
        Assert.Single(_created);
    }

    // The real WPF windows, created but never shown: closing one that was never shown ends it and raises Closed, which is what
    // the release after a failed presentation relies on; closing it again does nothing.
    [Fact]
    public void ARealWindowThatWasNeverShownEndsWhenItIsClosed()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                int closed = 0;
                var information = new InformationWindow();
                information.Closed += () => closed++;
                information.Close();
                information.Close();
                Assert.Equal(1, closed);
                var confirmation = new ConfirmationWindow(Content);
                confirmation.Closed += () => closed++;
                confirmation.Answered += _ => closed += 100;
                confirmation.Close();
                confirmation.Close();
                Assert.Equal(2, closed);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(Guard), "The STA test thread did not finish.");
        Assert.Null(failure);
    }
}
