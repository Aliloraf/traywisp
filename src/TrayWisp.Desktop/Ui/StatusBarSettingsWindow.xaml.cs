using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using TrayWisp.Desktop.Native;
using TrayWisp.Desktop.StatusBar;

namespace TrayWisp.Desktop.Ui;

// The status bar settings window: native chrome, fixed XAML, and plain-text bindings to the view model, in the management
// window's visual system. Its preview draws fictional text with the bar's own elements; it is not a bar window, takes no input,
// and starts nothing.
internal sealed partial class StatusBarSettingsWindow : Window, IStatusBarSettingsWindow
{
    // DWMWA_USE_IMMERSIVE_DARK_MODE.
    private const int ImmersiveDarkMode = 20;

    private readonly StatusBarSettingsViewModel _viewModel;
    private readonly BarContent _preview;
    private ThemeKind? _theme;
    private Action? _closed;
    private bool _ended;

    public StatusBarSettingsWindow(StatusBarSettingsViewModel viewModel, Func<string, FontFamily?> fonts)
    {
        // After the XAML, which sets the window's resource dictionary; every colour in it is looked up dynamically.
        InitializeComponent();
        ApplyTheme(ManagementTheme.Detect());
        _viewModel = viewModel;
        DataContext = viewModel;
        _preview = new BarContent(fonts) { IsHitTestVisible = false };
        System.Windows.Automation.AutomationProperties.SetName(_preview, "Preview with fictional text");
        PreviewHost.Child = _preview;
        viewModel.PropertyChanged += OnViewModelChanged;
        ShowPreview();
    }

    event Action? IStatusBarSettingsWindow.Closed
    {
        add => _closed += value;
        remove => _closed -= value;
    }

    internal BarContent Preview => _preview;

    void IStatusBarSettingsWindow.Present()
    {
        ApplyTheme(ManagementTheme.Detect());
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    void IStatusBarSettingsWindow.Close()
    {
        Close();
        if (!_ended)
        {
            throw new InvalidOperationException("The window did not close.");
        }
    }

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

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _ended = true;
        _viewModel.PropertyChanged -= OnViewModelChanged;
        DataContext = null;
        _closed?.Invoke();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(StatusBarSettingsViewModel.Preview) or nameof(StatusBarSettingsViewModel.PreviewStyle))
        {
            ShowPreview();
        }
    }

    private void ShowPreview()
    {
        if (_viewModel.PreviewStyle is { } style)
        {
            _preview.Height = style.Height;
            _preview.Apply(_viewModel.Preview, style);
        }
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
}
