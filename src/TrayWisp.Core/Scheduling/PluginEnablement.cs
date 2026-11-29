using System.Collections.Immutable;
using TrayWisp.Core.Plugins;

namespace TrayWisp.Core.Scheduling;

/// <summary>
/// An immutable, bounded statement of which plugins of one root are enabled: a default and the identities that differ from
/// it. It decides only whether a plugin takes part in scheduling. It never approves anything, and it can never make an
/// unapproved plugin run.
/// </summary>
public sealed class PluginEnablement
{
    /// <summary>Most identities that differ from the default: 4,096.</summary>
    public const int MaxExceptions = 4096;

    private readonly ImmutableHashSet<PluginId> _exceptions;

    private PluginEnablement(bool enabledByDefault, ImmutableHashSet<PluginId> exceptions)
    {
        EnabledByDefault = enabledByDefault;
        _exceptions = exceptions;
    }

    /// <summary>Every plugin is enabled.</summary>
    public static PluginEnablement AllEnabled { get; } = new(true, []);

    /// <summary>Every plugin is disabled: for a host that could not load its preferences and therefore starts nothing by itself.</summary>
    public static PluginEnablement AllDisabled { get; } = new(false, []);

    /// <summary>What applies to identities that are not exceptions.</summary>
    public bool EnabledByDefault { get; }

    /// <summary>How many identities differ from the default.</summary>
    public int ExceptionCount => _exceptions.Count;

    /// <summary>
    /// All plugins enabled except <paramref name="disabled"/>. The limit is enforced while the identities are read: nothing is
    /// read or kept beyond the first identity that exceeds it.
    /// </summary>
    /// <exception cref="ArgumentException">More than <see cref="MaxExceptions"/> distinct identities.</exception>
    public static PluginEnablement Except(IEnumerable<PluginId> disabled)
    {
        ArgumentNullException.ThrowIfNull(disabled);
        ImmutableHashSet<PluginId>.Builder exceptions = ImmutableHashSet.CreateBuilder<PluginId>();
        foreach (PluginId id in disabled)
        {
            if (exceptions.Add(id) && exceptions.Count > MaxExceptions)
            {
                throw new ArgumentException($"At most {MaxExceptions} plugins can differ from the default.", nameof(disabled));
            }
        }

        return new PluginEnablement(true, exceptions.ToImmutable());
    }

    /// <summary>Whether the plugin is enabled. Identities are compared as <see cref="PluginId"/> compares them.</summary>
    public bool IsEnabled(PluginId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return _exceptions.Contains(id) != EnabledByDefault;
    }

    /// <summary>
    /// The same statement with one plugin enabled or disabled. When no further exception can be kept, disabling fails
    /// closed (<see cref="AllDisabled"/>), and enabling changes nothing. So the result need not say what was requested for
    /// the plugin, and it can change every other plugin: whoever applies it applies the result, not the request.
    /// </summary>
    public PluginEnablement With(PluginId id, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (IsEnabled(id) == enabled)
        {
            return this;
        }

        if (enabled == EnabledByDefault)
        {
            return new PluginEnablement(EnabledByDefault, _exceptions.Remove(id));
        }

        if (_exceptions.Count >= MaxExceptions)
        {
            return enabled ? this : AllDisabled;
        }

        return new PluginEnablement(EnabledByDefault, _exceptions.Add(id));
    }
}
