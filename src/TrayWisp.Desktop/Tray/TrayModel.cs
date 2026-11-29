using System.Collections.Immutable;
using TrayWisp.Core.Plugins;
using TrayWisp.Runtime.Scheduling;

namespace TrayWisp.Desktop.Tray;

// The visual state of a notification-area icon. Each state has its own shape, not only its own colour (docs/desktop-tray.md).
internal enum IconVisual
{
    Host,
    HostWarning,
    Normal,
    Pending,
    Active,
    Failed,
    Unavailable,
}

// Who produced a menu entry. Host entries are TrayWisp's own controls and are drawn so that plugin output cannot imitate
// them (bold, with TrayWisp's glyph); plugin entries never get either.
internal enum MenuOrigin
{
    Plugin,
    Host,
}

// What a menu entry does when the user clicks it.
internal abstract class MenuCommand
{
}

internal enum HostCommandKind
{
    Exit,
    Reconcile,
    ShowStatus,
    ShowApprovalHelp,
    RefreshPlugin,
    ShowPluginInfo,

    // The management window, with the plugin selected if one is given.
    ShowManagement,

    // The status bar's settings window, and showing or hiding the bar (both are saved settings).
    ShowStatusBarSettings,
    ToggleStatusBar,
}

// A TrayWisp control. Never produced from plugin output.
internal sealed class HostMenuCommand(HostCommandKind kind, PluginId? plugin = null) : MenuCommand
{
    public HostCommandKind Kind { get; } = kind;

    public PluginId? Plugin { get; } = plugin;
}

// An output action, bound to the exact published output and menu item it was created from. Not a permission: activation
// checks the binding against the scheduler's current state and makes a fresh trust check.
internal sealed class OutputActionCommand(OutputActionBinding binding) : MenuCommand
{
    public OutputActionBinding Binding { get; } = binding;
}

// One menu entry, immutable. Text is display text (DisplayText applied); the native adapter only escapes mnemonics.
internal sealed class MenuEntry
{
    private MenuEntry(bool separator, string text, MenuOrigin origin, MenuCommand? command, bool enabled, bool isChecked, string? toolTip, ImmutableArray<MenuEntry> children, bool emphasized)
    {
        IsSeparator = separator;
        Text = text;
        Origin = origin;
        Command = command;
        IsEnabled = enabled;
        IsChecked = isChecked;
        ToolTip = toolTip;
        Children = children.IsDefault ? [] : children;
        IsEmphasized = emphasized;
    }

    public bool IsSeparator { get; }

    public string Text { get; }

    public MenuOrigin Origin { get; }

    public MenuCommand? Command { get; }

    public bool IsEnabled { get; }

    public bool IsChecked { get; }

    public string? ToolTip { get; }

    public ImmutableArray<MenuEntry> Children { get; }

    public bool IsEmphasized { get; }

    public static MenuEntry Separator(MenuOrigin origin) => new(true, string.Empty, origin, null, false, false, null, [], false);

    public static MenuEntry Item(string text, MenuOrigin origin, MenuCommand? command = null, bool enabled = true, bool isChecked = false, string? toolTip = null, ImmutableArray<MenuEntry> children = default, bool emphasized = false) =>
        new(false, text, origin, command, enabled, isChecked, toolTip, children, emphasized);

    public static MenuEntry Host(string text, MenuCommand? command = null, bool enabled = true, ImmutableArray<MenuEntry> children = default, bool emphasized = false, string? toolTip = null) =>
        new(false, text, MenuOrigin.Host, command, enabled, false, toolTip, children, emphasized);

    // Total entries in this subtree (this entry included).
    public int Count() => 1 + Children.Sum(child => child.Count());
}

internal sealed class MenuModel(ImmutableArray<MenuEntry> entries)
{
    public ImmutableArray<MenuEntry> Entries { get; } = entries;

    public int Count() => Entries.Sum(entry => entry.Count());
}

// One represented plugin icon.
internal sealed record PluginIconView(PluginId Id, IconVisual Visual, string ToolTip);

// What the notification area shows for one snapshot.
internal sealed class TrayView(IconVisual hostVisual, string hostToolTip, ImmutableArray<PluginIconView> plugins, ImmutableArray<PluginId> overflow)
{
    public IconVisual HostVisual { get; } = hostVisual;

    public string HostToolTip { get; } = hostToolTip;

    // At most TrayPresenter.MaxPluginIcons, in identity order.
    public ImmutableArray<PluginIconView> Plugins { get; } = plugins;

    // Tracked plugins without an icon, in identity order. Reachable through the host menu.
    public ImmutableArray<PluginId> Overflow { get; } = overflow;
}

// A text window: fixed labels with values, then paragraphs. Values are display text.
internal sealed class InfoContent(string title, ImmutableArray<(string Label, string Value)> fields, ImmutableArray<string> paragraphs)
{
    public string Title { get; } = title;

    public ImmutableArray<(string Label, string Value)> Fields { get; } = fields;

    public ImmutableArray<string> Paragraphs { get; } = paragraphs;
}

// The confirmation of an external action. Every value is display text; arguments are listed one by one.
internal sealed class ConfirmationContent(string title, string heading, ImmutableArray<(string Label, string Value)> fields, bool listsArguments, ImmutableArray<string> arguments, ImmutableArray<string> notes, string confirmText)
{
    public string Title { get; } = title;

    public string Heading { get; } = heading;

    public ImmutableArray<(string Label, string Value)> Fields { get; } = fields;

    // True for a program: Arguments then lists every argument in order (possibly none).
    public bool ListsArguments { get; } = listsArguments;

    public ImmutableArray<string> Arguments { get; } = arguments;

    public ImmutableArray<string> Notes { get; } = notes;

    public string ConfirmText { get; } = confirmText;
}

internal enum NotificationKind
{
    Information,
    Warning,
    Error,
}

// The UI thread. Post queues work there and never runs it inline.
internal interface IUiDispatcher
{
    void Post(Action action);
}

// The notification area. Implemented by WinFormsTrayShell; tests use a fake. Every member is called on the UI thread.
internal interface ITrayShell : IDisposable
{
    // Raised when Explorer recreated the notification area (TaskbarCreated). The framework restores live icons itself.
    event Action? NotificationAreaRestarted;

    // Creates an icon (shown at its first Update). menu is called when the user opens the icon's menu; command is called,
    // on the UI thread after the menu has closed, when the user clicks an entry with a command.
    ITrayIcon CreateIcon(string key, Func<MenuModel> menu, Action<MenuCommand> command);

    void ShowNotification(string title, string text, NotificationKind kind);
}

// Dispose makes the icon inert at once; it attempts every native step, and throws after all were attempted if one failed, in
// which case it may be called again to retry what failed.
internal interface ITrayIcon : IDisposable
{
    void Update(IconVisual visual, string toolTip);

    // Closes an open menu and ignores further menu requests and clicks (shutdown), also when closing the menu fails.
    void Deactivate();
}

// The kinds of information window. One window per kind exists at most.
internal enum InformationKind
{
    Plugin,
    Status,
    ApprovalHelp,
}

// Windows the host shows: at most one per InformationKind and one confirmation. Every member is called on the UI thread.
internal interface IHostUi
{
    // Completes with true only when the user explicitly confirmed; closing, cancelling or the token give false.
    Task<bool> ConfirmAsync(ConfirmationContent content, CancellationToken cancellationToken);

    // Shows the content in the kind's window, replacing what it showed before.
    void ShowInformation(InformationKind kind, InfoContent content);

    // Closes every window, each independently of the others; a failure is thrown after all were attempted.
    void CloseAll();
}

// Hands a validated http/https URL to the operating system's registered handler. Called on a thread-pool thread. It may block
// for as long as the operating system does.
internal interface IUrlLauncher
{
    bool TryOpen(ValidatedUrl url, out string? problem);
}
