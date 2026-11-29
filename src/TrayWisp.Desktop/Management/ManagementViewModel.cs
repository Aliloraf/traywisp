using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Diagnostics;
using TrayWisp.Runtime.Scheduling;

namespace TrayWisp.Desktop.Management;

internal abstract class ObservableModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    // For tests: handlers must not accumulate.
    internal int Handlers => PropertyChanged?.GetInvocationList().Length ?? 0;

    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        Raise(name);
        return true;
    }

    // Immutable arrays are compared by their elements.
    protected bool SetItems<T>(ref ImmutableArray<T> field, ImmutableArray<T> value, [CallerMemberName] string? name = null)
    {
        if (!field.IsDefault && field.SequenceEqual(value))
        {
            return false;
        }

        field = value;
        Raise(name);
        return true;
    }
}

// A command of the management window. Its action runs only through an explicit Execute, and only while it is available.
internal sealed class ManagementCommand(Action execute, Func<bool> canExecute) : ICommand
{
    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => canExecute();

    public void Execute(object? parameter)
    {
        if (canExecute())
        {
            execute();
        }
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

// One plugin in the list, kept while its plugin stays in the list, so that updates change it in place.
internal sealed class PluginItem(PluginRow row) : ObservableModel
{
    private PluginRow _row = row;

    public PluginId Id => _row.Id;

    public PluginRow Row
    {
        get => _row;
        set
        {
            if (Set(ref _row, value))
            {
                Raise(nameof(AutomationName));
            }
        }
    }

    public string AutomationName => _row.AutomationName;

    public override string ToString() => _row.AutomationName;
}

internal sealed class FilterItem(ManagementFilter filter, Action<ManagementFilter> choose) : ObservableModel
{
    private int _count;
    private bool _isSelected;

    public ManagementFilter Filter { get; } = filter;

    public string Label { get; } = ManagementPresenter.FilterLabel(filter);

    public string Text => $"{Label} ({_count})";

    public int Count
    {
        get => _count;
        set
        {
            if (Set(ref _count, value))
            {
                Raise(nameof(Text));
            }
        }
    }

    // Set by the radio button; a radio button that is switched off changes nothing by itself.
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (value)
            {
                choose(Filter);
            }
        }
    }

    public void Show(bool selected) => Set(ref _isSelected, selected, nameof(IsSelected));
}

internal sealed class SortItem(ManagementSort sort, string label, Action<ManagementSort> choose) : ObservableModel
{
    private bool _isSelected;

    public ManagementSort Sort { get; } = sort;

    public string Label { get; } = label;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (value)
            {
                choose(Sort);
            }
        }
    }

    public void Show(bool selected) => Set(ref _isSelected, selected, nameof(IsSelected));
}

// The management window's state: pure presentation over the controller and the latest snapshot, without WPF controls. The
// selection is an identity: it survives updates, sorting and filtering, never moves to another plugin by itself, and is shown
// as "not tracked" when its plugin is gone. Nothing here does I/O or waits; changing the search, filter, sort or selection
// approves, runs and changes nothing.
internal sealed class ManagementViewModel : ObservableModel
{
    private readonly ManagementController _controller;
    private readonly ImmutableArray<ManagementCommand> _commands;
    private PluginSchedulerSnapshot _snapshot;
    private RunHistoryReadResult? _historyResult;
    private string _search = string.Empty;
    private ManagementFilter _filter;
    private ManagementSort _sort;
    private bool _syncing;
    private bool _historyForSelection;
    private bool _acknowledged;
    private bool _isStopping;
    private ScheduledPlugin? _selected;
    private PluginDetails? _details;
    private ReviewDisplay? _review;
    private string _emptyText = string.Empty;
    private string _selectionNote = string.Empty;
    private string _busyText = string.Empty;
    private string _historyStatus = "Not read yet. This is the traywisp command line's run history; the tray does not write it.";
    private string _hostStatus = string.Empty;
    private ImmutableArray<SummaryFigure> _summary = [];
    private ImmutableArray<string> _conditions = [];
    private ImmutableArray<DetailField> _fields = [];
    private ImmutableArray<DetailField> _lastRun = [];
    private ImmutableArray<DiagnosticLine> _pluginDiagnostics = [];
    private ImmutableArray<DiagnosticLine> _schedulerDiagnostics = [];
    private ImmutableArray<DiagnosticLine> _discoveryDiagnostics = [];
    private ImmutableArray<DiagnosticLine> _hostDiagnostics = [];
    private ImmutableArray<OperationReport> _reports = [];
    private ImmutableArray<HistoryLine> _history = [];
    private ImmutableArray<string> _fileHelp = [];

    public ManagementViewModel(ManagementController controller)
    {
        _controller = controller;
        _snapshot = controller.Snapshot;
        HostState host = controller.Host;
        RootText = DisplayText.Identity(host.Root);
        VersionText = "TrayWisp " + DisplayText.Text(host.Version);
        StoragePaths =
        [
            new DetailField("Plugin folder", DisplayText.Identity(host.Root)),
            new DetailField("Approval store", DisplayText.Identity(host.TrustStorePath)),
            new DetailField("Preferences", DisplayText.Identity(host.PreferencesPath)),
            new DetailField("Status bar settings", DisplayText.Identity(host.StatusBarPath)),
            new DetailField("CLI run history", DisplayText.Identity(host.DiagnosticsDirectory)),
        ];
        Filters = [.. Enum.GetValues<ManagementFilter>().Select(filter => new FilterItem(filter, value => Filter = value))];
        Sorts =
        [
            new SortItem(ManagementSort.Name, "Name", value => Sort = value),
            new SortItem(ManagementSort.Identity, "Identity", value => Sort = value),
            new SortItem(ManagementSort.Status, "Status", value => Sort = value),
        ];
        RescanCommand = new ManagementCommand(_controller.Rescan, () => !_isStopping);
        ReviewCommand = ForPlugin(_controller.ReviewSource, () => _selected is not null && _controller.Read is null);
        CloseReviewCommand = new ManagementCommand(_controller.DiscardReview, () => _review is not null);
        ApproveCommand = ForPlugin(_controller.Approve, () => _review is { CanApprove: true } review && review.Id == SelectedId && _acknowledged && _controller.Mutation is null);
        RevokeCommand = ForPlugin(_controller.Revoke, () => _controller.Mutation is null);
        CheckCommand = ForPlugin(_controller.CheckApproval, () => _selected is { } plugin && ManagementPresenter.IsRunnable(plugin) && _controller.Mutation is null);
        EnableCommand = ForPlugin(_controller.Enable, () => _selected is { IsEnabled: false } && !HasPreferencesProblem && _controller.Mutation is null);
        DisableCommand = ForPlugin(_controller.Disable, () => _selected is { IsEnabled: true });
        SavePreferenceCommand = ForPlugin(_controller.SaveDisable, () => IsPreferenceUnsaved && _controller.Mutation is null);
        RunCommand = ForPlugin(_controller.RunNow, () => _selected is { } plugin && PluginSchedulingPolicy.GetManualRefreshRejection(plugin.Eligibility) is null);
        ReloadPreferencesCommand = new ManagementCommand(_controller.ReloadPreferences, () => !_isStopping && HasPreferencesProblem && _controller.Mutation is null);
        ReadHistoryCommand = new ManagementCommand(_controller.ReadHistory, () => !_isStopping && _controller.Read is null);
        StatusBarCommand = new ManagementCommand(_controller.OpenStatusBar, () => !_isStopping && HasStatusBar);
        _commands = [StatusBarCommand, RescanCommand, ReviewCommand, CloseReviewCommand, ApproveCommand, RevokeCommand, CheckCommand, EnableCommand, DisableCommand, SavePreferenceCommand, RunCommand, ReloadPreferencesCommand, ReadHistoryCommand];
        ShowChoices();
    }

    public string VersionText { get; }

    public string RootText { get; }

    public ImmutableArray<DetailField> StoragePaths { get; }

    public ManagementCommand RescanCommand { get; }

    public ManagementCommand StatusBarCommand { get; }

    public bool HasStatusBar => _controller.StatusBar is not null;

    // What the status bar shows now.
    public string StatusBarText => _controller.StatusBar is { } bar ? "Status bar: " + bar.Status : string.Empty;

    public ManagementCommand ReviewCommand { get; }

    public ManagementCommand CloseReviewCommand { get; }

    public ManagementCommand ApproveCommand { get; }

    public ManagementCommand RevokeCommand { get; }

    public ManagementCommand CheckCommand { get; }

    public ManagementCommand EnableCommand { get; }

    public ManagementCommand DisableCommand { get; }

    public ManagementCommand SavePreferenceCommand { get; }

    public ManagementCommand RunCommand { get; }

    public ManagementCommand ReloadPreferencesCommand { get; }

    public ManagementCommand ReadHistoryCommand { get; }

    public ImmutableArray<FilterItem> Filters { get; }

    public ImmutableArray<SortItem> Sorts { get; }

    // At most the tracked plugins (500).
    public ObservableCollection<PluginItem> Items { get; } = [];

    public int MaxSearchLength { get; } = ManagementPresenter.MaxSearchLength;

    public string Search
    {
        get => _search;
        set
        {
            string text = value ?? string.Empty;
            if (Set(ref _search, text.Length > MaxSearchLength ? text[..MaxSearchLength] : text))
            {
                ShowList();
            }
        }
    }

    public ManagementFilter Filter
    {
        get => _filter;
        set
        {
            if (Set(ref _filter, value))
            {
                ShowChoices();
                ShowList();
            }
        }
    }

    public ManagementSort Sort
    {
        get => _sort;
        set
        {
            if (Set(ref _sort, value))
            {
                ShowChoices();
                ShowList();
            }
        }
    }

    // The selected identity, whether or not it is tracked or in the list now. Null until something is selected.
    public PluginId? SelectedId { get; private set; }

    // The list's selected row. The list clears it when the row leaves the list (filter, search, removal); that is not a
    // selection by the user and changes nothing. Only another row does.
    public PluginItem? SelectedItem
    {
        get => SelectedId is null ? null : Items.FirstOrDefault(item => item.Id == SelectedId);
        set
        {
            if (value is not null && !_syncing)
            {
                Select(value.Id);
            }
        }
    }

    public bool HasSelection => SelectedId is not null;

    public PluginDetails? Details
    {
        get => _details;
        private set => Set(ref _details, value);
    }

    public ImmutableArray<DetailField> Fields
    {
        get => _fields;
        private set => SetItems(ref _fields, value);
    }

    public ImmutableArray<DetailField> LastRun
    {
        get => _lastRun;
        private set => SetItems(ref _lastRun, value);
    }

    public ReviewDisplay? Review
    {
        get => _review;
        private set => Set(ref _review, value);
    }

    public bool HasReview => _review is not null;

    public bool HasSource => _review is { Source.Length: > 0 };

    // Never set by TrayWisp, and false again with every review.
    public bool ReviewAcknowledged
    {
        get => _acknowledged;
        set
        {
            if (Set(ref _acknowledged, value && _review is { CanApprove: true }))
            {
                RaiseCommands();
            }
        }
    }

    // Offered also when it is no longer known whether it is saved.
    public bool IsPreferenceUnsaved => _selected is { IsEnabled: false } && SelectedId is { } id && (_controller.IsUnsaved(id) || _controller.UnsavedOverflow);

    public bool HasPreferencesProblem => _controller.PreferencesProblem is not null;

    public ImmutableArray<SummaryFigure> Summary
    {
        get => _summary;
        private set => SetItems(ref _summary, value);
    }

    public ImmutableArray<string> Conditions
    {
        get => _conditions;
        private set
        {
            if (SetItems(ref _conditions, value))
            {
                Raise(nameof(HasConditions));
            }
        }
    }

    public bool HasConditions => !_conditions.IsEmpty;

    public string HostStatus
    {
        get => _hostStatus;
        private set => Set(ref _hostStatus, value);
    }

    public string EmptyText
    {
        get => _emptyText;
        private set
        {
            if (Set(ref _emptyText, value))
            {
                Raise(nameof(IsEmpty));
            }
        }
    }

    public bool IsEmpty => _emptyText.Length > 0;

    public string SelectionNote
    {
        get => _selectionNote;
        private set
        {
            if (Set(ref _selectionNote, value))
            {
                Raise(nameof(HasSelectionNote));
            }
        }
    }

    public bool HasSelectionNote => _selectionNote.Length > 0;

    // What is in progress; always names the plugin the operation was started for.
    public string BusyText
    {
        get => _busyText;
        private set => Set(ref _busyText, value);
    }

    public OperationReport? LatestReport => _reports.IsEmpty ? null : _reports[0];

    public ImmutableArray<OperationReport> Reports
    {
        get => _reports;
        private set
        {
            if (SetItems(ref _reports, value))
            {
                Raise(nameof(LatestReport));
            }
        }
    }

    public ImmutableArray<DiagnosticLine> PluginDiagnostics
    {
        get => _pluginDiagnostics;
        private set => SetItems(ref _pluginDiagnostics, value);
    }

    public ImmutableArray<DiagnosticLine> SchedulerDiagnostics
    {
        get => _schedulerDiagnostics;
        private set => SetItems(ref _schedulerDiagnostics, value);
    }

    public ImmutableArray<DiagnosticLine> DiscoveryDiagnostics
    {
        get => _discoveryDiagnostics;
        private set => SetItems(ref _discoveryDiagnostics, value);
    }

    public ImmutableArray<DiagnosticLine> HostDiagnostics
    {
        get => _hostDiagnostics;
        private set => SetItems(ref _hostDiagnostics, value);
    }

    public ImmutableArray<HistoryLine> History
    {
        get => _history;
        private set => SetItems(ref _history, value);
    }

    public string HistoryStatus
    {
        get => _historyStatus;
        private set => Set(ref _historyStatus, value);
    }

    // Shows only the selected plugin's records.
    public bool HistoryForSelection
    {
        get => _historyForSelection;
        set
        {
            if (Set(ref _historyForSelection, value))
            {
                ShowHistory();
            }
        }
    }

    public ImmutableArray<string> FileHelp
    {
        get => _fileHelp;
        private set => SetItems(ref _fileHelp, value);
    }

    public bool IsStopping
    {
        get => _isStopping;
        private set => Set(ref _isStopping, value);
    }

    // Updates -------------------------------------------------------------------------------------------------------------

    public void Apply(PluginSchedulerSnapshot snapshot)
    {
        if (_isStopping)
        {
            return;
        }

        _snapshot = snapshot;
        Summary = ManagementPresenter.Summary(snapshot);
        foreach (FilterFigure figure in ManagementPresenter.Filters(snapshot))
        {
            Filters.Single(item => item.Filter == figure.Filter).Count = figure.Count;
        }

        SchedulerDiagnostics = ManagementPresenter.SchedulerDiagnostics(snapshot);
        DiscoveryDiagnostics = ManagementPresenter.DiscoveryDiagnostics(snapshot);
        ShowList();
        Refresh();
    }

    // Selects an identity. Discards the previous selection's review; does nothing else.
    public void Select(PluginId id)
    {
        if (_isStopping || id == SelectedId)
        {
            return;
        }

        SelectedId = id;
        _controller.SelectionChanged();
        Raise(nameof(SelectedId));
        Raise(nameof(HasSelection));
        Raise(nameof(SelectedItem));
        Refresh();
        ShowHistory();
    }

    // Shows a review (or none). The acknowledgement always starts unset.
    public void ShowReview(ReviewDisplay? review)
    {
        _acknowledged = false;
        Raise(nameof(ReviewAcknowledged));
        Review = review;
        Raise(nameof(HasReview));
        Raise(nameof(HasSource));
        RaiseCommands();
    }

    public void ShowHistory(RunHistoryReadResult result)
    {
        _historyResult = result;
        ShowHistory();
    }

    public void OperationsChanged()
    {
        BusyText = (_controller.Mutation ?? _controller.Read) is { } operation
            ? ManagementController.KindText(operation.Kind)
                + (operation.Plugin is { } id ? " of " + DisplayText.TruncateMiddle(DisplayText.Identity(id.Value), TrayPresenter.MaxMenuIdentityLength) : string.Empty)
                + (operation.Phase == ManagementPhase.Confirming ? ": waiting for your confirmation" : " is in progress")
            : string.Empty;
        RaiseCommands();
    }

    // Everything that depends on the selection or on the controller's state.
    public void Refresh()
    {
        if (_isStopping)
        {
            return;
        }

        HostState host = _controller.Host;
        HostStatus = TrayPresenter.HostStatus(_snapshot, host).Status;
        Conditions = ManagementPresenter.Conditions(_snapshot, host, _controller.PreferencesProblem, _controller.SessionConditions);
        Raise(nameof(HasPreferencesProblem));
        Raise(nameof(StatusBarText));
        HostDiagnostics = ManagementPresenter.HostDiagnostics(_controller.HostDiagnostics);
        Reports = _controller.Reports;
        FileHelp = ManagementPresenter.FileHelp(SelectedId, host);
        if (SelectedId is { } id)
        {
            _selected = _snapshot.Find(id);
            PluginDetails details = ManagementPresenter.Details(id, _selected, host, _controller.IsUnsaved(id), _controller.UnsavedOverflow);
            Fields = details.Fields;
            LastRun = details.LastRunFields;

            // Compared without its arrays, which are compared by their elements above.
            Details = details with { Fields = [], LastRunFields = [] };
            PluginDiagnostics = ManagementPresenter.PluginDiagnostics(_selected);
            Raise(nameof(IsPreferenceUnsaved));
        }

        ShowSelectionNote();
        RaiseCommands();
    }

    // Shutdown: nothing is accepted or shown any more.
    public void Deactivate()
    {
        IsStopping = true;
        RaiseCommands();
    }

    private void ShowChoices()
    {
        foreach (FilterItem item in Filters)
        {
            item.Show(item.Filter == _filter);
        }

        foreach (SortItem item in Sorts)
        {
            item.Show(item.Sort == _sort);
        }
    }

    // Updates the rows in place: a row keeps its object while its plugin stays in the list, so unrelated updates neither reset
    // the selection nor the scroll position.
    private void ShowList()
    {
        ImmutableArray<PluginRow> rows = ManagementPresenter.Rows(_snapshot, _filter, _search, _sort);
        _syncing = true;
        try
        {
            var wanted = rows.Select(row => row.Id).ToHashSet();
            for (int i = Items.Count - 1; i >= 0; i--)
            {
                if (!wanted.Contains(Items[i].Id))
                {
                    Items.RemoveAt(i);
                }
            }

            for (int i = 0; i < rows.Length; i++)
            {
                int current = i;
                while (current < Items.Count && Items[current].Id != rows[i].Id)
                {
                    current++;
                }

                if (current == Items.Count)
                {
                    Items.Insert(i, new PluginItem(rows[i]));
                    continue;
                }

                if (current != i)
                {
                    Items.Move(current, i);
                }

                Items[i].Row = rows[i];
            }
        }
        finally
        {
            _syncing = false;
        }

        EmptyText = ManagementPresenter.EmptyText(_snapshot, _filter, _search, rows.Length);
        Raise(nameof(SelectedItem));
        ShowSelectionNote();
    }

    private void ShowSelectionNote() =>
        SelectionNote = SelectedId is { } id && _selected is not null && Items.All(item => item.Id != id)
            ? "The selected plugin is not shown in the list by the current search and filter."
            : string.Empty;

    private void ShowHistory()
    {
        if (_historyResult is not { } result || _isStopping)
        {
            return;
        }

        History = ManagementPresenter.History(result.Records, _controller.Host, _historyForSelection ? SelectedId : null);
        HistoryStatus = ManagementPresenter.HistoryStatus(result, History.Length);
    }

    private ManagementCommand ForPlugin(Action<PluginId> action, Func<bool> available) => new(
        () =>
        {
            // The identity at the moment of the request; whatever is selected later does not matter to the operation.
            if (SelectedId is { } id)
            {
                action(id);
            }
        },
        () => !_isStopping && SelectedId is not null && available());

    private void RaiseCommands()
    {
        foreach (ManagementCommand command in _commands)
        {
            command.RaiseCanExecuteChanged();
        }
    }
}
