using System.Collections.Immutable;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Trust;

namespace TrayWisp.Desktop.Management;

// Which plugins the list shows. Approved and NotApproved divide the plugins; the others overlap with them and each other.
internal enum ManagementFilter
{
    All,

    // The latest applied check found the plugin approved, and no newer check is pending.
    Approved,

    // Everything else: pending, changed, being checked, unverifiable or not runnable.
    NotApproved,

    Disabled,

    // Running, stopping, queued, or with a refresh requested.
    Active,

    // Last run failed, cleanup unconfirmed, not confirmed by the latest scan, unverifiable, or not runnable.
    Problems,
}

internal enum ManagementSort
{
    Name,
    Identity,
    Status,
}

// How a status is emphasized. Always shown together with its text, never by colour alone.
internal enum StatusTone
{
    Neutral,
    Good,
    Active,
    Attention,
    Bad,
}

// One status as shown: fixed host text, never plugin-controlled.
internal sealed record StatusLabel(string Text, StatusTone Tone);

// One plugin in the list. Immutable display data; Id binds the row to its plugin, everything else is display text.
internal sealed record PluginRow(
    PluginId Id,
    string Title,
    string Identity,
    string FullIdentity,
    string Language,
    string Refresh,
    StatusLabel Enabled,
    StatusLabel Approval,
    StatusLabel Activity,
    StatusLabel LastRun)
{
    // What a screen reader says for the row.
    public string AutomationName => $"{Title}. {FullIdentity}. {Language}, {Refresh}. {Enabled.Text}. {Approval.Text}. {Activity.Text}. {LastRun.Text}.";
}

internal sealed record SummaryFigure(string Label, string Value, string Note, StatusTone Tone);

internal sealed record FilterFigure(ManagementFilter Filter, string Label, int Count);

internal sealed record DetailField(string Label, string Value);

// The text parts of the details of the selected identity.
internal sealed record PluginDetails(
    string Title,
    string Identity,
    bool IsTracked,
    StatusLabel Enabled,
    StatusLabel Approval,
    StatusLabel Activity,
    StatusLabel LastRun,
    ImmutableArray<DetailField> Fields,
    ImmutableArray<DetailField> LastRunFields);

// One diagnostic as shown.
internal sealed record DiagnosticLine(string Code, string Severity, string When, string Message)
{
    public string AutomationName => $"{Code} {Severity} {When}: {Message}";
}

// One record of the CLI's run history as shown.
internal sealed record HistoryLine(string When, string Plugin, string Outcome, string Detail)
{
    public string AutomationName => $"{When}, {Plugin}, {Outcome}, {Detail}";
}

// One recent management operation: always names the plugin it was about.
internal sealed record OperationReport(string When, StatusTone Tone, string Plugin, string Message)
{
    public string AutomationName => Plugin.Length == 0 ? $"{When}: {Message}" : $"{When}, {Plugin}: {Message}";
}

// A source review as shown: the exact reviewed snapshot (identity and fingerprint) and its display text.
internal sealed class ReviewDisplay(PluginId id, ContentFingerprint? fingerprint, bool canApprove, string heading, string source, ImmutableArray<DetailField> fields, ImmutableArray<string> notes)
{
    public PluginId Id { get; } = id;

    public ContentFingerprint? Fingerprint { get; } = fingerprint;

    // The complete source is shown and the plugin can be approved here (after an explicit acknowledgement and confirmation).
    public bool CanApprove { get; } = canApprove;

    public string Heading { get; } = heading;

    // The complete displayed source; empty when it cannot be shown.
    public string Source { get; } = source;

    public ImmutableArray<DetailField> Fields { get; } = fields;

    public ImmutableArray<string> Notes { get; } = notes;
}
