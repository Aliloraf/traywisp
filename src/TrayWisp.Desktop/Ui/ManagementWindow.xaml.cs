using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TrayWisp.Desktop.Management;
using TrayWisp.Desktop.Native;
using TrayWisp.Desktop.Tray;

namespace TrayWisp.Desktop.Ui;

// The management window: native chrome, fixed XAML, and plain-text bindings to the view model. It holds no state of its own
// beyond its size and tab, and does nothing but present; every action is a command of the view model.
internal sealed partial class ManagementWindow : Window, IManagementWindow
{
    // DWMWA_USE_IMMERSIVE_DARK_MODE.
    private const int ImmersiveDarkMode = 20;

    private ThemeKind? _theme;
    private Action? _closed;
    private bool _ended;

    public ManagementWindow(ManagementViewModel viewModel)
    {
        // After the XAML, which sets the window's resource dictionary; every colour in it is looked up dynamically.
        InitializeComponent();
        ApplyTheme(ManagementTheme.Detect());
        Icon = CreateIcon();
        DataContext = viewModel;
        PluginList.SelectionChanged += (_, _) =>
        {
            if (PluginList.SelectedItem is { } item)
            {
                PluginList.ScrollIntoView(item);
            }
        };
    }

    event Action? IManagementWindow.Closed
    {
        add => _closed += value;
        remove => _closed -= value;
    }

    void IManagementWindow.Present()
    {
        ApplyTheme(ManagementTheme.Detect());
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    void IManagementWindow.Close()
    {
        Close();
        if (!_ended)
        {
            throw new InvalidOperationException("The window did not close.");
        }
    }

    // The palette is only a set of brushes; it is chosen again when the window is activated, so no system event is subscribed.
    internal void ApplyTheme(ThemeKind kind)
    {
        if (_theme == kind && kind != ThemeKind.HighContrast)
        {
            return;
        }

        _theme = kind;
        ManagementTheme.Apply(Resources, kind);
        ApplyTitleBar();
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        ApplyTheme(ManagementTheme.Detect());
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyTitleBar();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _ended = true;

        // Nothing of a closed window keeps the reviewed source or follows the view model.
        DataContext = null;
        _closed?.Invoke();
    }

    private void ApplyTitleBar()
    {
        nint handle = new WindowInteropHelper(this).Handle;
        if (handle != 0)
        {
            int dark = _theme == ThemeKind.Dark ? 1 : 0;
            _ = NativeMethods.DwmSetWindowAttribute(handle, ImmersiveDarkMode, in dark, sizeof(int));
        }
    }

    // The host's diamond, drawn in code.
    private static RenderTargetBitmap CreateIcon()
    {
        var visual = new DrawingVisual();
        using (DrawingContext context = visual.RenderOpen())
        {
            context.DrawGeometry(new SolidColorBrush(Color.FromRgb(106, 79, 200)), null, Geometry.Parse("M 16,1 L 31,16 L 16,31 L 1,16 Z"));
            context.DrawEllipse(Brushes.White, null, new Point(16, 16), 4.5, 4.5);
        }

        var bitmap = new RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }
}

// Collapsed when the bound value is true.
internal sealed class NotVisible : IValueConverter
{
    public static NotVisible Instance { get; } = new();

    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture) => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

// The production management windows: at most one management window (owned by the controller) and one confirmation, which is
// the tray's confirmation window with its own ownership, so a management confirmation and a plugin action's confirmation never
// replace each other.
internal sealed class WpfManagementUi : IManagementUi
{
    private readonly Confirmations _confirmations;

    public WpfManagementUi(IUiDispatcher dispatcher, HostDiagnostics diagnostics)
    {
        void CloseFailed(Exception exception) =>
            diagnostics.Add(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.WindowCloseFailed, $"A TrayWisp window could not be closed ({exception.GetType().Name}). Closing it is tried again later.");

        _confirmations = new Confirmations(static content => new ConfirmationWindow(content), dispatcher, CloseFailed);
    }

    public IManagementWindow CreateWindow(ManagementViewModel viewModel) => new ManagementWindow(viewModel);

    public Task<bool> ConfirmAsync(ConfirmationContent content, CancellationToken cancellationToken) => _confirmations.ConfirmAsync(content, cancellationToken);

    public void CloseConfirmation() => _confirmations.CloseAll();
}
