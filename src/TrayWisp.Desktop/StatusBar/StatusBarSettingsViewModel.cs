using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.StatusBar;
using TrayWisp.Desktop.Management;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.StatusBar;

namespace TrayWisp.Desktop.StatusBar;

// One of several exclusive choices, as a radio button.
internal sealed class BarChoice<T>(T value, string label, Action<T> choose) : ObservableModel
{
    private bool _isSelected;

    public T Value { get; } = value;

    public string Label { get; } = label;

    // Set by the radio button; one that is switched off changes nothing by itself.
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (value)
            {
                choose(Value);
            }
        }
    }

    public void Show(bool selected) => Set(ref _isSelected, selected, nameof(IsSelected));
}

// A plugin in one of the lists. Text is display text.
internal sealed record BarWidgetItem(PluginId Id, string Title, string Identity, string Status)
{
    public string AutomationName => $"{Title}, {Identity}, {Status}";

    public override string ToString() => AutomationName;
}

internal sealed record BarReport(StatusTone Tone, string Message);

// The settings window's state: a draft of the bar's settings, edited in memory and applied only by Save, once it has been stored.
// Pure presentation over the controller, without WPF controls. Nothing here executes, approves or enables a plugin: adding a
// widget adds an identity to the draft, and removing it removes that identity.
internal sealed class StatusBarSettingsViewModel : ObservableModel
{
    // Characters accepted in a number or colour field.
    public const int MaxFieldLength = 16;

    private readonly StatusBarController _controller;
    private readonly ImmutableArray<ManagementCommand> _commands;
    private StatusBarConfiguration _draft = StatusBarConfiguration.Default;
    private StatusBarConfiguration? _baseline;
    private StatusBarRevision? _revision;
    private PluginSchedulerSnapshot _snapshot;
    private bool _useColors;
    private string _background = string.Empty;
    private string _foreground = string.Empty;
    private string _fontSize = string.Empty;
    private string _height = string.Empty;
    private string _padding = string.Empty;
    private string _spacing = string.Empty;
    private string _radius = string.Empty;
    private string _margin = string.Empty;
    private string _opacity = string.Empty;
    private ImmutableArray<string> _problems = [];
    private ImmutableArray<BarChoice<StatusBarMonitorSelection>> _monitors = [];
    private ImmutableArray<string> _fonts = [];
    private BarReport? _report;
    private string _problem = string.Empty;
    private BarView _preview = BarView.Empty;
    private BarStyle? _previewStyle;
    private PluginId? _selectedAvailable;
    private PluginId? _selectedWidget;
    private bool _syncing;
    private bool _isStopping;

    public StatusBarSettingsViewModel(StatusBarController controller)
    {
        _controller = controller;
        _snapshot = controller.Snapshot;
        Edges =
        [
            new BarChoice<StatusBarEdge>(StatusBarEdge.Top, "Top", value => Edit(_draft with { Edge = value })),
            new BarChoice<StatusBarEdge>(StatusBarEdge.Bottom, "Bottom", value => Edit(_draft with { Edge = value })),
        ];
        Themes =
        [
            new BarChoice<StatusBarTheme>(StatusBarTheme.System, "System", value => EditLook(_draft.Appearance with { Theme = value })),
            new BarChoice<StatusBarTheme>(StatusBarTheme.Light, "Light", value => EditLook(_draft.Appearance with { Theme = value })),
            new BarChoice<StatusBarTheme>(StatusBarTheme.Dark, "Dark", value => EditLook(_draft.Appearance with { Theme = value })),
        ];
        AddLeftCommand = Add(StatusBarGroup.Left);
        AddCenterCommand = Add(StatusBarGroup.Center);
        AddRightCommand = Add(StatusBarGroup.Right);
        RemoveCommand = ForWidget(id => _draft.Layout.Remove(id), _ => true);
        MoveUpCommand = ForWidget(id => _draft.Layout.MoveBy(id, -1), id => _draft.Layout.Find(id) is { Index: > 0 });
        MoveDownCommand = ForWidget(id => _draft.Layout.MoveBy(id, 1), id => _draft.Layout.Find(id) is { } position && position.Index < _draft.Layout[position.Group].Length - 1);
        ToLeftCommand = ForWidget(id => _draft.Layout.MoveTo(id, StatusBarGroup.Left), id => _draft.Layout.Find(id) is { Group: not StatusBarGroup.Left });
        ToCenterCommand = ForWidget(id => _draft.Layout.MoveTo(id, StatusBarGroup.Center), id => _draft.Layout.Find(id) is { Group: not StatusBarGroup.Center });
        ToRightCommand = ForWidget(id => _draft.Layout.MoveTo(id, StatusBarGroup.Right), id => _draft.Layout.Find(id) is { Group: not StatusBarGroup.Right });
        SaveCommand = new ManagementCommand(Save, () => CanEdit && IsDirty && _problems.IsEmpty);
        CancelCommand = new ManagementCommand(Cancel, () => CanEdit && (IsDirty || !_problems.IsEmpty));
        ResetCommand = new ManagementCommand(Reset, () => CanEdit);
        ReloadCommand = new ManagementCommand(_controller.Reload, () => !_isStopping && !_controller.IsBusy);
        _commands = [AddLeftCommand, AddCenterCommand, AddRightCommand, RemoveCommand, MoveUpCommand, MoveDownCommand, ToLeftCommand, ToCenterCommand, ToRightCommand, SaveCommand, CancelCommand, ResetCommand, ReloadCommand];
        Reloaded();
    }

    public string RootText => DisplayText.Identity(_controller.Host.Root);

    public string PathText => DisplayText.Identity(_controller.Host.StatusBarPath);

    public ManagementCommand AddLeftCommand { get; }

    public ManagementCommand AddCenterCommand { get; }

    public ManagementCommand AddRightCommand { get; }

    public ManagementCommand RemoveCommand { get; }

    public ManagementCommand MoveUpCommand { get; }

    public ManagementCommand MoveDownCommand { get; }

    public ManagementCommand ToLeftCommand { get; }

    public ManagementCommand ToCenterCommand { get; }

    public ManagementCommand ToRightCommand { get; }

    public ManagementCommand SaveCommand { get; }

    // Discards the draft's edits.
    public ManagementCommand CancelCommand { get; }

    // Position, monitors and appearance of the draft back to their defaults; the widgets and whether the bar is on are kept.
    public ManagementCommand ResetCommand { get; }

    public ManagementCommand ReloadCommand { get; }

    public ImmutableArray<BarChoice<StatusBarEdge>> Edges { get; }

    public ImmutableArray<BarChoice<StatusBarTheme>> Themes { get; }

    public ImmutableArray<BarChoice<StatusBarMonitorSelection>> Monitors
    {
        get => _monitors;
        private set => Set(ref _monitors, value);
    }

    public ImmutableArray<string> Fonts
    {
        get => _fonts;
        private set => SetItems(ref _fonts, value);
    }

    // Tracked plugins that are not in the draft's layout (at most the tracked ones), and the three groups.
    public ObservableCollection<BarWidgetItem> Available { get; } = [];

    public ObservableCollection<BarWidgetItem> Left { get; } = [];

    public ObservableCollection<BarWidgetItem> Center { get; } = [];

    public ObservableCollection<BarWidgetItem> Right { get; } = [];

    // Whether the settings are known and nothing is in progress.
    public bool CanEdit => !_isStopping && _baseline is not null && !_controller.IsBusy;

    public bool IsKnown => _baseline is not null;

    public bool IsDirty => _baseline is not null && _draft != _baseline;

    public StatusBarConfiguration Draft => _draft;

    public bool IsEnabled
    {
        get => _draft.IsEnabled;
        set => Edit(_draft with { IsEnabled = value });
    }

    public bool AlwaysOnTop
    {
        get => _draft.AlwaysOnTop;
        set => Edit(_draft with { AlwaysOnTop = value });
    }

    public bool ShowSeparators
    {
        get => _draft.Appearance.ShowSeparators;
        set => EditLook(_draft.Appearance with { ShowSeparators = value });
    }

    // Custom colours, or the theme's.
    public bool UseColors
    {
        get => _useColors;
        set
        {
            if (CanEdit && Set(ref _useColors, value))
            {
                if (value && _background.Length == 0 && _foreground.Length == 0)
                {
                    BarStyle style = _controller.StyleOf(_draft with { Appearance = _draft.Appearance with { Background = null, Foreground = null } });
                    _background = style.Background.ToString();
                    _foreground = style.Foreground.ToString();
                    Raise(nameof(BackgroundColor));
                    Raise(nameof(ForegroundColor));
                }

                FieldsChanged();
            }
        }
    }

    public string BackgroundColor
    {
        get => _background;
        set => SetField(ref _background, value, nameof(BackgroundColor));
    }

    public string ForegroundColor
    {
        get => _foreground;
        set => SetField(ref _foreground, value, nameof(ForegroundColor));
    }

    public string FontSize
    {
        get => _fontSize;
        set => SetField(ref _fontSize, value, nameof(FontSize));
    }

    public string Height
    {
        get => _height;
        set => SetField(ref _height, value, nameof(Height));
    }

    public string Padding
    {
        get => _padding;
        set => SetField(ref _padding, value, nameof(Padding));
    }

    public string Spacing
    {
        get => _spacing;
        set => SetField(ref _spacing, value, nameof(Spacing));
    }

    public string CornerRadius
    {
        get => _radius;
        set => SetField(ref _radius, value, nameof(CornerRadius));
    }

    public string Margin
    {
        get => _margin;
        set => SetField(ref _margin, value, nameof(Margin));
    }

    public string Opacity
    {
        get => _opacity;
        set => SetField(ref _opacity, value, nameof(Opacity));
    }

    // A family from the list; null (the list clearing its selection) changes nothing.
    public string? FontFamily
    {
        get => _draft.Appearance.FontFamily;
        set
        {
            if (value is not null && !_syncing)
            {
                EditLook(_draft.Appearance with { FontFamily = value });
            }
        }
    }

    public BarWidgetItem? SelectedAvailable
    {
        get => Available.FirstOrDefault(item => item.Id == _selectedAvailable);
        set
        {
            if (value is not null && !_syncing)
            {
                _selectedAvailable = value.Id;
                Raise();
                RaiseCommands();
            }
        }
    }

    // At most one widget is selected, in whichever group.
    public BarWidgetItem? SelectedLeft
    {
        get => Selected(Left);
        set => SelectWidget(value);
    }

    public BarWidgetItem? SelectedCenter
    {
        get => Selected(Center);
        set => SelectWidget(value);
    }

    public BarWidgetItem? SelectedRight
    {
        get => Selected(Right);
        set => SelectWidget(value);
    }

    public ImmutableArray<string> Problems
    {
        get => _problems;
        private set
        {
            if (SetItems(ref _problems, value))
            {
                Raise(nameof(HasProblems));
            }
        }
    }

    public bool HasProblems => !_problems.IsEmpty;

    // Why the stored settings are unknown.
    public string Problem
    {
        get => _problem;
        private set
        {
            if (Set(ref _problem, value))
            {
                Raise(nameof(HasProblem));
            }
        }
    }

    public bool HasProblem => _problem.Length > 0;

    public string StatusText => "Status bar: " + _controller.Status + (IsDirty ? " · unsaved changes" : string.Empty);

    public string CountText => string.Create(CultureInfo.InvariantCulture, $"{_draft.Layout.Count} of at most {StatusBarLayout.MaxWidgets} widgets");

    public BarReport? Report
    {
        get => _report;
        private set => Set(ref _report, value);
    }

    // Fictional content in the draft's layout and look. Executes nothing.
    public BarView Preview
    {
        get => _preview;
        private set => Set(ref _preview, value);
    }

    public BarStyle? PreviewStyle
    {
        get => _previewStyle;
        private set => Set(ref _previewStyle, value);
    }

    // Updates -------------------------------------------------------------------------------------------------------------

    public void Apply(PluginSchedulerSnapshot snapshot)
    {
        if (!_isStopping)
        {
            _snapshot = snapshot;
            ShowLists();
            RaiseCommands();
        }
    }

    // The stored settings were read: the draft starts anew from them.
    public void Reloaded()
    {
        Problem = _controller.Problem ?? string.Empty;
        _baseline = _controller.Configuration;
        _revision = _controller.Revision;
        Start(_baseline ?? StatusBarConfiguration.Default);
    }

    // The settings were saved, by this window or (shown or hidden) by the tray menu: edits that are not part of them stay.
    public void Saved()
    {
        bool dirty = IsDirty || HasProblems;
        StatusBarConfiguration? draft = _draft;
        _baseline = _controller.Configuration;
        _revision = _controller.Revision;
        Problem = string.Empty;
        if (!dirty || draft == _baseline)
        {
            Start(_baseline ?? StatusBarConfiguration.Default);
            return;
        }

        _draft = _draft with { IsEnabled = _baseline!.IsEnabled };
        Refresh();
    }

    public void ShowReport(StatusTone tone, string message) => Report = new BarReport(tone, message);

    public void OperationsChanged()
    {
        Raise(nameof(CanEdit));
        Raise(nameof(StatusText));
        RaiseCommands();
    }

    public void MonitorsChanged()
    {
        if (!_isStopping)
        {
            ShowMonitors();
            Raise(nameof(StatusText));
        }
    }

    public void AppearanceChanged()
    {
        if (!_isStopping)
        {
            Refresh();
        }
    }

    // Shutdown: nothing is accepted or shown any more.
    public void Deactivate()
    {
        _isStopping = true;
        Raise(nameof(CanEdit));
        RaiseCommands();
    }

    // Editing -------------------------------------------------------------------------------------------------------------

    private void Start(StatusBarConfiguration configuration)
    {
        _draft = configuration;
        StatusBarAppearance look = configuration.Appearance;
        _useColors = look.Background is not null;
        _background = look.Background?.ToString() ?? string.Empty;
        _foreground = look.Foreground?.ToString() ?? string.Empty;
        _fontSize = Text(look.FontSize);
        _height = Text(look.Height);
        _padding = Text(look.HorizontalPadding);
        _spacing = Text(look.WidgetSpacing);
        _radius = Text(look.CornerRadius);
        _margin = Text(look.Margin);
        _opacity = Text(look.BackgroundOpacityPercent);
        foreach (string name in new[] { nameof(UseColors), nameof(BackgroundColor), nameof(ForegroundColor), nameof(FontSize), nameof(Height), nameof(Padding), nameof(Spacing), nameof(CornerRadius), nameof(Margin), nameof(Opacity) })
        {
            Raise(name);
        }

        Refresh();
    }

    private void Edit(StatusBarConfiguration draft)
    {
        if (CanEdit)
        {
            _draft = draft;
        }

        // Also after a refused edit: the controls show the draft.
        Refresh();
    }

    private void EditLook(StatusBarAppearance look) => Edit(_draft with { Appearance = look });

    private void SetField(ref string field, string? value, string name)
    {
        string text = value ?? string.Empty;
        if (CanEdit && Set(ref field, text.Length > MaxFieldLength ? text[..MaxFieldLength] : text, name))
        {
            FieldsChanged();
        }
    }

    private void FieldsChanged() => Refresh();

    // The text fields into the draft, as far as they can be read; what cannot is a problem and leaves the draft's value.
    private ImmutableArray<string> ReadFields()
    {
        var problems = ImmutableArray.CreateBuilder<string>();
        StatusBarAppearance look = _draft.Appearance;
        int Number(string text, string name, int current)
        {
            string trimmed = text.Trim();
            if (trimmed.Length is > 0 and <= 4 && trimmed.All(char.IsAsciiDigit))
            {
                return int.Parse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture);
            }

            problems.Add($"The {name} must be a whole number.");
            return current;
        }

        OutputColor? background = null;
        OutputColor? foreground = null;
        if (_useColors)
        {
            if (StatusBarContrast.TryParse(_background.Trim(), out OutputColor first) && StatusBarContrast.TryParse(_foreground.Trim(), out OutputColor second))
            {
                background = first;
                foreground = second;
            }
            else
            {
                problems.Add("The colours must be written as #RRGGBB.");
            }
        }

        look = look with
        {
            Background = background,
            Foreground = foreground,
            FontSize = Number(_fontSize, "font size", look.FontSize),
            Height = Number(_height, "height", look.Height),
            HorizontalPadding = Number(_padding, "horizontal padding", look.HorizontalPadding),
            WidgetSpacing = Number(_spacing, "widget spacing", look.WidgetSpacing),
            CornerRadius = Number(_radius, "corner radius", look.CornerRadius),
            Margin = Number(_margin, "distance from the edge", look.Margin),
            BackgroundOpacityPercent = Number(_opacity, "background opacity", look.BackgroundOpacityPercent),
        };
        _draft = _draft with { Appearance = look };
        problems.AddRange(_draft.Validate().Select(problem => problem.Message));
        return problems.ToImmutable();
    }

    private void Save()
    {
        if (_revision is { } revision && _problems.IsEmpty)
        {
            _controller.Save(_draft, revision);
        }
    }

    private void Cancel()
    {
        Start(_baseline ?? StatusBarConfiguration.Default);
        Report = new BarReport(StatusTone.Neutral, "Your changes were discarded; nothing was saved.");
    }

    private void Reset()
    {
        Start(new StatusBarConfiguration { IsEnabled = _draft.IsEnabled, Layout = _draft.Layout });
        Report = new BarReport(StatusTone.Neutral, "The position, the monitors and the appearance are set to their defaults here. Nothing is saved until you choose Save.");
    }

    private ManagementCommand Add(StatusBarGroup group) => new(
        () =>
        {
            if (SelectedAvailable is { } item)
            {
                Edit(_draft with { Layout = _draft.Layout.Add(item.Id, group) });
                _selectedWidget = item.Id;
                ShowLists();
                RaiseCommands();
            }
        },
        () => CanEdit && SelectedAvailable is not null && _draft.Layout.Count < StatusBarLayout.MaxWidgets);

    private ManagementCommand ForWidget(Func<PluginId, StatusBarLayout> change, Func<PluginId, bool> available) => new(
        () =>
        {
            if (_selectedWidget is { } id)
            {
                Edit(_draft with { Layout = change(id) });
            }
        },
        () => CanEdit && _selectedWidget is { } id && _draft.Layout.Find(id) is not null && available(id));

    private void SelectWidget(BarWidgetItem? item)
    {
        // A list that loses its selection (because another group took it) changes nothing.
        if (item is null || _syncing)
        {
            return;
        }

        _selectedWidget = item.Id;
        RaiseSelection();
        RaiseCommands();
    }

    private BarWidgetItem? Selected(IEnumerable<BarWidgetItem> items) => items.FirstOrDefault(item => item.Id == _selectedWidget);

    private void RaiseSelection()
    {
        Raise(nameof(SelectedLeft));
        Raise(nameof(SelectedCenter));
        Raise(nameof(SelectedRight));
    }

    // Presentation --------------------------------------------------------------------------------------------------------

    private void Refresh()
    {
        Problems = _baseline is null ? [] : ReadFields();
        foreach (BarChoice<StatusBarEdge> edge in Edges)
        {
            edge.Show(edge.Value == _draft.Edge);
        }

        foreach (BarChoice<StatusBarTheme> theme in Themes)
        {
            theme.Show(theme.Value == _draft.Appearance.Theme);
        }

        ShowMonitors();
        ShowFonts();
        ShowLists();

        // The last readable and acceptable look is previewed.
        if (_problems.IsEmpty)
        {
            PreviewStyle = _controller.StyleOf(_draft);
            Preview = BarPresenter.Preview(_draft);
        }

        foreach (string name in new[] { nameof(IsEnabled), nameof(AlwaysOnTop), nameof(ShowSeparators), nameof(FontFamily), nameof(CanEdit), nameof(IsKnown), nameof(IsDirty), nameof(StatusText), nameof(CountText) })
        {
            Raise(name);
        }

        RaiseCommands();
    }

    private void ShowMonitors()
    {
        StatusBarMonitorInventory inventory = _controller.Monitors;
        var choices = ImmutableArray.CreateBuilder<BarChoice<StatusBarMonitorSelection>>();
        void Offer(StatusBarMonitorSelection selection, string label) =>
            choices.Add(new BarChoice<StatusBarMonitorSelection>(selection, label, value => Edit(_draft with { Monitors = value })));

        Offer(StatusBarMonitorSelection.Primary, "Primary monitor (follows changes)");
        Offer(StatusBarMonitorSelection.All, string.Create(CultureInfo.InvariantCulture, $"All monitors (at most {StatusBarMonitorPolicy.MaxBars})"));
        int number = 0;
        foreach (StatusBarMonitor monitor in inventory.Monitors)
        {
            number++;
            string ambiguous = inventory.CountOf(monitor.Id) > 1 ? ", not selectable: several monitors report this identity" : string.Empty;
            string name = DisplayText.Truncate(DisplayText.Text(monitor.Name), 64);
            string label = string.Create(CultureInfo.InvariantCulture, $"Monitor {number}: {name}, {monitor.Bounds.Width}×{monitor.Bounds.Height} at {monitor.Bounds.Left},{monitor.Bounds.Top}, {monitor.Dpi * 100 / StatusBarGeometry.BaseDpi}%{(monitor.IsPrimary ? ", primary" : string.Empty)}{ambiguous}");
            Offer(StatusBarMonitorSelection.Selected(monitor.Id), label);
        }

        if (_draft.Monitors is { Mode: StatusBarMonitorMode.Selected, MonitorId: { } id } && inventory.CountOf(id) == 0)
        {
            Offer(_draft.Monitors, "Saved monitor (not connected): " + DisplayText.TruncateMiddle(DisplayText.Identity(id), 64));
        }

        // The same choices keep their objects, and with them the keyboard focus.
        if (!_monitors.Select(choice => (choice.Value, choice.Label)).SequenceEqual(choices.Select(choice => (choice.Value, choice.Label))))
        {
            Monitors = choices.ToImmutable();
        }

        foreach (BarChoice<StatusBarMonitorSelection> choice in _monitors)
        {
            choice.Show(choice.Value.Mode == _draft.Monitors.Mode && string.Equals(choice.Value.MonitorId, _draft.Monitors.MonitorId, StringComparison.OrdinalIgnoreCase));
        }
    }

    private void ShowFonts()
    {
        _syncing = true;
        try
        {
            ImmutableArray<string> installed = _controller.Fonts;
            Fonts = installed.Contains(_draft.Appearance.FontFamily, StringComparer.Ordinal) ? installed : [_draft.Appearance.FontFamily, .. installed.Where(name => !string.Equals(name, _draft.Appearance.FontFamily, StringComparison.OrdinalIgnoreCase))];
        }
        finally
        {
            _syncing = false;
        }
    }

    private void ShowLists()
    {
        _syncing = true;
        try
        {
            Show(Available, _snapshot.Plugins.Where(plugin => _draft.Layout.Find(plugin.Id) is null).Select(plugin => plugin.Id));
            Show(Left, _draft.Layout.Left);
            Show(Center, _draft.Layout.Center);
            Show(Right, _draft.Layout.Right);
        }
        finally
        {
            _syncing = false;
        }

        Raise(nameof(SelectedAvailable));
        RaiseSelection();
    }

    // In place: an item that did not change keeps its row.
    private void Show(ObservableCollection<BarWidgetItem> list, IEnumerable<PluginId> wanted)
    {
        ImmutableArray<PluginId> ids = [.. wanted];
        HashSet<PluginId> kept = [.. ids];
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (!kept.Contains(list[i].Id))
            {
                list.RemoveAt(i);
            }
        }

        int index = 0;
        foreach (PluginId id in ids)
        {
            BarWidgetItem item = Item(id);
            if (index < list.Count && list[index] == item)
            {
                index++;
                continue;
            }

            if (index < list.Count && list[index].Id == id)
            {
                list[index] = item;
            }
            else
            {
                list.Insert(index, item);
            }

            index++;
        }

        while (list.Count > index)
        {
            list.RemoveAt(list.Count - 1);
        }
    }

    private BarWidgetItem Item(PluginId id)
    {
        ScheduledPlugin? plugin = _snapshot.Find(id);
        string identity = DisplayText.Identity(id.Value);
        string title = plugin?.Descriptor.Metadata.Title is { } value ? DisplayText.Truncate(DisplayText.Label(value), 80).Trim() : string.Empty;
        return new BarWidgetItem(id, title.Length > 0 ? title : identity, identity, plugin is null ? "Not found in the plugin folder now" : TrayPresenter.StatusText(plugin));
    }

    private void RaiseCommands()
    {
        foreach (ManagementCommand command in _commands)
        {
            command.RaiseCanExecuteChanged();
        }
    }

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
}
