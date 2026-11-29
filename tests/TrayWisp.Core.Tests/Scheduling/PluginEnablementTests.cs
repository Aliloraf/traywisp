using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using Xunit;

namespace TrayWisp.Core.Tests.Scheduling;

public sealed class PluginEnablementTests
{
    private static PluginId Id(string value) => PluginId.Create(value);

    [Fact]
    public void TheDefaultAppliesToEverythingButTheExceptions()
    {
        Assert.True(PluginEnablement.AllEnabled.IsEnabled(Id("a.ps1")));
        Assert.False(PluginEnablement.AllDisabled.IsEnabled(Id("a.ps1")));
        PluginEnablement some = PluginEnablement.Except([Id("a.ps1"), Id("A.PS1")]);
        Assert.Equal(1, some.ExceptionCount);
        Assert.False(some.IsEnabled(Id("A.ps1")));
        Assert.True(some.IsEnabled(Id("b.ps1")));
    }

    [Fact]
    public void ChangesAreImmutableCaseInsensitiveAndReversible()
    {
        PluginEnablement changed = PluginEnablement.AllEnabled.With(Id("a.ps1"), enabled: false);
        Assert.True(PluginEnablement.AllEnabled.IsEnabled(Id("a.ps1")));
        Assert.False(changed.IsEnabled(Id("A.PS1")));
        Assert.Same(changed, changed.With(Id("A.ps1"), enabled: false));
        Assert.Equal(0, changed.With(Id("A.PS1"), enabled: true).ExceptionCount);
        Assert.True(PluginEnablement.AllDisabled.With(Id("a.ps1"), enabled: true).IsEnabled(Id("a.ps1")));
        Assert.False(PluginEnablement.AllDisabled.With(Id("a.ps1"), enabled: true).IsEnabled(Id("b.ps1")));
    }

    [Fact]
    public void TheExceptionsAreBoundedAndFailClosed()
    {
        PluginId[] many = [.. Enumerable.Range(0, PluginEnablement.MaxExceptions).Select(i => Id($"p{i}.ps1"))];
        PluginEnablement full = PluginEnablement.Except(many);
        Assert.Throws<ArgumentException>(() => PluginEnablement.Except([.. many, Id("more.ps1")]));

        // One more disabled plugin cannot be recorded: everything is disabled rather than that one forgotten.
        Assert.False(full.With(Id("more.ps1"), enabled: false).IsEnabled(Id("more.ps1")));

        PluginEnablement enabled = many.Aggregate(PluginEnablement.AllDisabled, (current, id) => current.With(id, enabled: true));
        Assert.Equal(PluginEnablement.MaxExceptions, enabled.ExceptionCount);
        Assert.False(enabled.With(Id("more.ps1"), enabled: true).IsEnabled(Id("more.ps1")));
    }

    // The limit is enforced while the identities are read, not after all of them have been kept.
    [Fact]
    public void ReadingTheExceptionsStopsAtTheFirstOneTooMany()
    {
        int read = 0;
        IEnumerable<PluginId> Endless()
        {
            while (true)
            {
                yield return Id($"p{read++}.ps1");
            }
        }

        Assert.Equal("disabled", Assert.Throws<ArgumentException>(() => PluginEnablement.Except(Endless())).ParamName);
        Assert.Equal(PluginEnablement.MaxExceptions + 1, read);
    }

    // Only distinct identities count, compared without case.
    [Fact]
    public void RepeatedIdentitiesDoNotCountAgainstTheLimit()
    {
        PluginId[] many = [.. Enumerable.Range(0, PluginEnablement.MaxExceptions).Select(i => Id($"p{i}.ps1"))];
        PluginEnablement full = PluginEnablement.Except([.. many, .. many, .. many.Select(id => Id(id.Value.ToUpperInvariant()))]);
        Assert.Equal(PluginEnablement.MaxExceptions, full.ExceptionCount);
        Assert.True(full.EnabledByDefault);
        Assert.Equal(0, PluginEnablement.Except([]).ExceptionCount);
        Assert.Throws<ArgumentNullException>(() => PluginEnablement.Except(null!));
    }

    [Fact]
    public void AFullStatementStillAcceptsWhatItAlreadySaysAndWhatTakesNoRoom()
    {
        PluginEnablement full = PluginEnablement.Except(Enumerable.Range(0, PluginEnablement.MaxExceptions).Select(i => Id($"p{i}.ps1")));
        Assert.Same(full, full.With(Id("P0.ps1"), enabled: false));
        Assert.Same(full, full.With(Id("other.ps1"), enabled: true));
        PluginEnablement roomy = full.With(Id("p0.ps1"), enabled: true);
        Assert.Equal(PluginEnablement.MaxExceptions - 1, roomy.ExceptionCount);
        PluginEnablement again = roomy.With(Id("other.ps1"), enabled: false);
        Assert.True(again.EnabledByDefault);
        Assert.False(again.IsEnabled(Id("other.ps1")));
        Assert.Same(PluginEnablement.AllDisabled, again.With(Id("p0.ps1"), enabled: false));
    }
}
