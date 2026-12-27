using System.Collections.Immutable;
using Xunit;

namespace HostAgent.AutomationCenter.Tests;

public sealed class RuleConfigurationTests
{
    [Fact]
    public void Defaults_AreDisabledValidAndSimulationOnly()
    {
        var defaults = RuleConfigurationSet.CreateDefault();

        Assert.True(defaults.IsValid(out _));
        Assert.Equal(RuleCatalog.RuleIds.Count, defaults.Configurations.Length);
        Assert.All(defaults.Configurations, configuration => Assert.False(configuration.Enabled));
        Assert.All(RuleCatalog.All, definition =>
        {
            var action = definition.ToActionDescriptor();
            Assert.True(action.IsSimulationOnly);
            Assert.False(action.FreesDiskSpace);
            Assert.Equal(definition.RuleId, action.RuleId);
            Assert.Equal(definition.ActionId, action.ActionId);
        });

        var executable = RuleCatalog.All.Where(definition => definition.ExecutableSimulation).Select(definition => definition.RuleId).ToArray();
        Assert.Equal(new[] { RuleId.LowFreeSpaceMaintenancePreview, RuleId.ReversibleSyntheticCacheReset }, executable);
        Assert.Equal(TargetKind.SyntheticWorkstation, RuleCatalog.Get(RuleId.SustainedCpuLoadGuidance).ExpectedTargetKind);
        Assert.False(RuleCatalog.Get(RuleId.SustainedCpuLoadGuidance).SupportsReversibleRecovery);
    }

    [Fact]
    public void ConfigurationSet_RejectsMissingDuplicateNullAndInvalidEntries()
    {
        var defaults = RuleConfigurationSet.CreateDefault();
        var duplicate = RuleConfigurationSet.Create(defaults.Configurations.SetItem(1, defaults.Configurations[0]));
        var missing = RuleConfigurationSet.Create(defaults.Configurations.RemoveAt(0));
        var withNull = RuleConfigurationSet.Create(defaults.Configurations.SetItem(0, null!));
        var empty = RuleConfigurationSet.Create(ImmutableArray<RuleConfiguration>.Empty);
        var invalidThreshold = defaults.With(defaults.Get(RuleId.LowFreeSpaceMaintenancePreview) with { PrimaryThreshold = 30 });
        var invalidLimit = defaults.With(defaults.Get(RuleId.LowFreeSpaceMaintenancePreview) with { MaxAttemptsPerWindow = 0 });

        Assert.False(empty.IsValid(out var emptyError));
        Assert.Equal(AutomationTextKeys.ValidationMissingRule, emptyError);
        Assert.False(duplicate.IsValid(out var duplicateError));
        Assert.Equal(AutomationTextKeys.ValidationDuplicateRule, duplicateError);
        Assert.False(missing.IsValid(out var missingError));
        Assert.Equal(AutomationTextKeys.ValidationMissingRule, missingError);
        Assert.False(withNull.IsValid(out var nullError));
        Assert.Equal(AutomationTextKeys.ValidationInvalidRuleConfig, nullError);
        Assert.False(invalidThreshold.IsValid(out var thresholdError));
        Assert.Equal(AutomationTextKeys.ValidationInvalidThreshold, thresholdError);
        Assert.False(invalidLimit.IsValid(out var limitError));
        Assert.Equal(AutomationTextKeys.ValidationInvalidLimit, limitError);
    }

    [Fact]
    public void ConfigurationSet_WithReplacesRuleAndPreservesOthers()
    {
        var defaults = RuleConfigurationSet.CreateDefault();
        var changed = defaults.Get(RuleId.LowFreeSpaceMaintenancePreview) with
        {
            Enabled = true,
            PrimaryThreshold = 9,
            MaxAttemptsPerWindow = 4,
            RateWindow = TimeSpan.FromMinutes(30)
        };

        var updated = defaults.With(changed);

        Assert.True(updated.IsValid(out _));
        Assert.Equal(changed, updated.Get(RuleId.LowFreeSpaceMaintenancePreview));
        Assert.Equal(defaults.Get(RuleId.SustainedCpuLoadGuidance), updated.Get(RuleId.SustainedCpuLoadGuidance));
        Assert.True(updated.WithEnabled(RuleId.SustainedCpuLoadGuidance, true).Get(RuleId.SustainedCpuLoadGuidance).Enabled);
    }

    [Fact]
    public void Configuration_ValidatesRuleSpecificThresholdRanges()
    {
        var defaults = RuleConfigurationSet.CreateDefault();
        var baseConfiguration = defaults.Get(RuleId.SustainedCpuLoadGuidance);

        Assert.False((baseConfiguration with { PrimaryThreshold = double.NaN }).IsValid(out _));
        Assert.False((baseConfiguration with { PrimaryThreshold = 49 }).IsValid(out _));
        Assert.False((baseConfiguration with { SecondaryThreshold = 14.9 }).IsValid(out _));
        Assert.False((baseConfiguration with { PreviewLifetime = TimeSpan.FromSeconds(30) }).IsValid(out _));
        Assert.False((baseConfiguration with { Cooldown = TimeSpan.FromMinutes(1441) }).IsValid(out _));
        Assert.True((baseConfiguration with { PrimaryThreshold = 100, SecondaryThreshold = 3600 }).IsValid(out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => RuleConfiguration.Default((RuleId)999));
        Assert.Throws<ArgumentOutOfRangeException>(() => defaults.Get((RuleId)999));
    }

    [Fact]
    public void InvalidRuleIdsAndMalformedTargets_AreRejected()
    {
        var invalidTarget = new TargetIdentity("real-device", TargetKind.SyntheticWorkstation, "real-device");
        var invalidKind = new TargetIdentity("synthetic://device", (TargetKind)999, "synthetic://device");
        var emptyId = new TargetIdentity(string.Empty, TargetKind.SyntheticWorkstation, string.Empty);
        var nonSyntheticSnapshot = TestData.LowSpaceSnapshot() with { IsSynthetic = false };

        Assert.False(invalidTarget.IsValid(out var nonSynthetic));
        Assert.Equal(AutomationTextKeys.ValidationInvalidTargetIdentity, nonSynthetic);
        Assert.False(invalidKind.IsValid(out _));
        Assert.False(emptyId.IsValid(out _));
        Assert.False(nonSyntheticSnapshot.IsValid(out _, out var nonSyntheticError));
        Assert.Equal(AutomationTextKeys.ValidationNonSyntheticTarget, nonSyntheticError);
        Assert.Throws<ArgumentOutOfRangeException>(() => RuleCatalog.Get((RuleId)999));
        Assert.False(RuleCatalog.TryGet((RuleId)999, out _));
    }
}
