using System.Collections.Immutable;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Scheduling;

namespace TrayWisp.Desktop.Ui;

// The WPF UI thread.
internal sealed class WpfDispatcher(Dispatcher dispatcher) : IUiDispatcher
{
    public void Post(Action action) => dispatcher.BeginInvoke(DispatcherPriority.Normal, action);
}

// The host's windows. Every text is assigned to plain-text properties (TextBlock.Text, TextBox.Text, Window.Title): nothing
// is parsed as XAML, and no plugin text is used where WPF would interpret an access key ('_').
internal sealed class WpfHostUi : IHostUi
{
    private readonly InformationWindows _information;
    private readonly Confirmations _confirmations;

    public WpfHostUi(IUiDispatcher dispatcher, HostDiagnostics diagnostics)
    {
        // Type only, as every host diagnostic. The window stays owned and can no longer confirm anything.
        void CloseFailed(Exception exception) =>
            diagnostics.Add(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.WindowCloseFailed, $"A TrayWisp window could not be closed ({exception.GetType().Name}). Closing it is tried again later.");

        _information = new InformationWindows(static () => new InformationWindow(), CloseFailed);
        _confirmations = new Confirmations(static content => new ConfirmationWindow(content), dispatcher, CloseFailed);
    }

    public Task<bool> ConfirmAsync(ConfirmationContent content, CancellationToken cancellationToken) => _confirmations.ConfirmAsync(content, cancellationToken);

    public void ShowInformation(InformationKind kind, InfoContent content) => _information.Show(kind, content);

    public void CloseAll()
    {
        Exception? failure = null;
        try
        {
            _confirmations.CloseAll();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            failure = exception;
        }

        _information.CloseAll();
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }
    }

    // Startup and exit messages, before or after the tray exists. Plain text only.
    public static void ShowMessage(string text, bool error) =>
        MessageBox.Show(text, "TrayWisp", MessageBoxButton.OK, error ? MessageBoxImage.Error : MessageBoxImage.Information);
}

// A window with the action's details and two buttons.
internal sealed class ConfirmationWindow : IConfirmationWindow
{
    private readonly Window _window;
    private readonly Button _cancel;
    private bool _ended;

    public ConfirmationWindow(ConfirmationContent content)
    {
        _window = new Window
        {
            Title = content.Title,
            SizeToContent = SizeToContent.WidthAndHeight,
            MaxWidth = 900,
            MaxHeight = 760,
            ResizeMode = ResizeMode.CanResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Topmost = true,
            ShowInTaskbar = true,
        };

        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = content.Heading, FontWeight = FontWeights.SemiBold, FontSize = 14, Margin = new Thickness(0, 0, 0, 12), TextWrapping = TextWrapping.Wrap });
        foreach ((string label, string value) in content.Fields)
        {
            AddField(panel, label, value);
        }

        if (content.ListsArguments)
        {
            if (content.Arguments.IsEmpty)
            {
                AddField(panel, "Arguments", "(none)");
            }

            for (int i = 0; i < content.Arguments.Length; i++)
            {
                AddField(panel, $"Argument {i + 1}{(content.Arguments[i].Length == 0 ? " (empty)" : string.Empty)}", content.Arguments[i]);
            }
        }

        foreach (string note in content.Notes)
        {
            panel.Children.Add(new TextBlock { Text = note, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), MaxWidth = 820 });
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };

        // Cancel is the default and the Escape button; confirming needs a deliberate click (or Tab and Space).
        _cancel = new Button { Content = new TextBlock { Text = "Cancel" }, IsCancel = true, IsDefault = true, MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
        var confirm = new Button { Content = new TextBlock { Text = content.ConfirmText }, MinWidth = 110, Margin = new Thickness(8, 0, 0, 0) };
        confirm.Click += (_, _) => Answered?.Invoke(true);
        _cancel.Click += (_, _) => Answered?.Invoke(false);
        buttons.Children.Add(confirm);
        buttons.Children.Add(_cancel);
        panel.Children.Add(buttons);
        _window.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        _window.Closed += (_, _) =>
        {
            _ended = true;
            Closed?.Invoke();
        };
    }

    public event Action? Closed;

    public event Action<bool>? Answered;

    public void Present()
    {
        _window.Show();
        _window.Activate();
        _cancel.Focus();
    }

    public void Close()
    {
        _window.Close();
        if (!_ended)
        {
            throw new InvalidOperationException("The window did not close.");
        }
    }

    private static void AddField(Panel panel, string label, string value)
    {
        panel.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 2) });
        panel.Children.Add(new TextBox
        {
            Text = value,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 820,
            FontFamily = new System.Windows.Media.FontFamily("Consolas, Courier New"),
            BorderThickness = new Thickness(1),
        });
    }
}

// A window with read-only text.
internal sealed class InformationWindow : IInformationWindow
{
    private readonly Window _window;
    private readonly TextBox _text;
    private bool _ended;

    public InformationWindow()
    {
        _text = new TextBox
        {
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new System.Windows.Media.FontFamily("Consolas, Courier New"),
            Padding = new Thickness(8),
        };
        _window = new Window
        {
            Width = 760,
            Height = 520,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = _text,
        };
        _window.Closed += (_, _) =>
        {
            _ended = true;
            Closed?.Invoke();
        };
    }

    public event Action? Closed;

    public void SetContent(InfoContent content)
    {
        var text = new System.Text.StringBuilder();
        foreach ((string label, string value) in content.Fields)
        {
            text.Append(label).Append(": ").AppendLine(value);
        }

        text.AppendLine();
        foreach (string paragraph in content.Paragraphs)
        {
            text.AppendLine(paragraph);
        }

        _window.Title = content.Title;
        _text.Text = text.ToString();
        _text.ScrollToHome();
    }

    public void Present()
    {
        _window.Show();
        if (_window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
        }

        _window.Activate();
    }

    public void Close()
    {
        _window.Close();
        if (!_ended)
        {
            throw new InvalidOperationException("The window did not close.");
        }
    }
}

// Opens a validated http/https URL with the operating system's registered handler (ShellExecute). This is the only use of
// ShellExecute in TrayWisp, and it accepts only a ValidatedUrl, which only PluginScheduler.HandOffUrlActionAsync creates,
// for one call. The call can block for as long as the shell does, and it cannot be cancelled.
internal sealed class ShellUrlLauncher : IUrlLauncher
{
    public bool TryOpen(ValidatedUrl url, out string? problem)
    {
        problem = null;
        try
        {
            var startInfo = new ProcessStartInfo(url.Value) { UseShellExecute = true, Verb = "open", ErrorDialog = false };
            using Process? process = Process.Start(startInfo);
            return true;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            problem = exception is System.ComponentModel.Win32Exception win32 ? $"Windows error {win32.NativeErrorCode}" : exception.GetType().Name;
            return false;
        }
    }
}
