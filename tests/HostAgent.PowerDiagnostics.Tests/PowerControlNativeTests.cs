using HostAgent.PowerDiagnostics.Models;
using HostAgent.PowerDiagnostics.Native;
using HostAgent.PowerDiagnostics.Providers;
using Xunit;

namespace HostAgent.PowerDiagnostics.Tests;

public sealed class PowerControlNativeTests
{
    private static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid HighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private static readonly Guid PowerSaver = new("a1841308-3541-4fab-bc81-f71556f20b4a");

    [Fact]
    public void Plan_catalog_enumerates_schemes_and_marks_active_plan()
    {
        var native = new FakePowerControlNativeApi
        {
            Active = Balanced,
            Schemes = [Balanced, HighPerformance, PowerSaver]
        };

        var catalog = WindowsPowerControl.ReadPlanCatalog(native, CancellationToken.None);

        Assert.Equal(DataAvailability.Available, catalog.Availability);
        Assert.Equal(Balanced, catalog.ActiveSchemeGuid);
        Assert.Equal(3, catalog.Plans.Count);
        Assert.Single(catalog.Plans, plan => plan.IsActive && plan.Guid == Balanced);
    }

    [Fact]
    public void Plan_catalog_is_partial_when_friendly_name_fails()
    {
        var native = new FakePowerControlNativeApi
        {
            Active = Balanced,
            Schemes = [Balanced, HighPerformance],
            FailFriendlyName = true
        };

        var catalog = WindowsPowerControl.ReadPlanCatalog(native, CancellationToken.None);

        Assert.Equal(DataAvailability.Partial, catalog.Availability);
        Assert.StartsWith("PowerReadFriendlyName_failed_", catalog.FailureCode);
    }

    [Fact]
    public async Task Active_plan_switch_activates_and_reads_back()
    {
        var native = new FakePowerControlNativeApi { Active = Balanced, Schemes = [Balanced, HighPerformance] };

        var result = await WindowsPowerControl.SetActivePlanAsync(native, HighPerformance, CancellationToken.None);

        Assert.True(result.Result.Succeeded);
        Assert.Equal(Balanced, result.PreviousSchemeGuid);
        Assert.Equal(HighPerformance, result.ActiveSchemeGuid);
        Assert.Equal(1, native.SetActiveCalls);
    }

    [Fact]
    public void Timeout_write_rejects_uint_max_sentinel()
    {
        var native = new FakePowerControlNativeApi { Active = Balanced, Schemes = [Balanced] };

        var result = WindowsPowerControl.SetTimeout(
            native, Balanced, PowerSettingTarget.AcSleep, PowerTimeout.Timed(TimeSpan.FromSeconds(uint.MaxValue)), CancellationToken.None);

        Assert.Equal("control_invalid_timeout", result.Result.ErrorCode);
        Assert.Equal(0, native.WriteCalls);
    }

    [Fact]
    public void Timeout_write_rejects_empty_expected_plan_without_write()
    {
        var native = new FakePowerControlNativeApi { Active = Balanced, Schemes = [Balanced] };

        var result = WindowsPowerControl.SetTimeout(
            native, Guid.Empty, PowerSettingTarget.AcSleep, PowerTimeout.Never, CancellationToken.None);

        Assert.Equal("control_plan_changed", result.Result.ErrorCode);
        Assert.Equal(0, native.WriteCalls);
    }


    [Fact]
    public void Plan_change_during_write_is_detected_and_not_reported_as_success()
    {
        var native = new FakePowerControlNativeApi
        {
            Active = Balanced,
            Schemes = [Balanced],
            ChangeActiveAfterWrite = true
        };

        var result = WindowsPowerControl.SetTimeout(
            native, Balanced, PowerSettingTarget.AcSleep, PowerTimeout.Never, CancellationToken.None);

        Assert.False(result.Result.Succeeded);
        Assert.Equal("control_plan_changed", result.Result.ErrorCode);
        Assert.True(result.ConfigurationSaved);
        Assert.False(result.SchemeActivated);
        Assert.Equal(Balanced, result.SchemeGuid);
        Assert.Equal(HighPerformance, result.ActualActiveSchemeGuid);
        Assert.Equal(PowerTimeout.Never, result.ReadBackTimeout);
        Assert.Equal(0, native.SetActiveCalls);
    }

    [Fact]
    public void Timeout_write_requires_expected_active_plan()
    {
        var native = new FakePowerControlNativeApi { Active = HighPerformance, Schemes = [Balanced, HighPerformance] };

        var result = WindowsPowerControl.SetTimeout(
            native, Balanced, PowerSettingTarget.AcSleep, PowerTimeout.Never, CancellationToken.None);

        Assert.False(result.Result.Succeeded);
        Assert.Equal(PowerControlOutcome.InvalidRequest, result.Result.Outcome);
        Assert.Equal("control_plan_changed", result.Result.ErrorCode);
        Assert.Equal(0, native.WriteCalls);
        Assert.Equal(0, native.SetActiveCalls);
        Assert.False(result.ConfigurationSaved);
        Assert.False(result.SchemeActivated);
    }

    [Fact]
    public void Timeout_write_rejects_invalid_enum_before_native_call()
    {
        var native = new FakePowerControlNativeApi { Active = Balanced, Schemes = [Balanced] };

        var result = WindowsPowerControl.SetTimeout(
            native, Balanced, (PowerSettingTarget)123, PowerTimeout.Never, CancellationToken.None);

        Assert.Equal(PowerControlOutcome.InvalidRequest, result.Result.Outcome);
        Assert.Equal("control_invalid_target", result.Result.ErrorCode);
        Assert.Equal(0, native.WriteCalls);
        Assert.Equal(0, native.SetActiveCalls);
    }

    [Fact]
    public void Timeout_write_saves_activates_and_verifies_readback()
    {
        var native = new FakePowerControlNativeApi { Active = Balanced, Schemes = [Balanced] };
        var timeout = PowerTimeout.Timed(TimeSpan.FromMinutes(30));

        var result = WindowsPowerControl.SetTimeout(
            native, Balanced, PowerSettingTarget.DcSleep, timeout, CancellationToken.None);

        Assert.True(result.Result.Succeeded);
        Assert.Equal(Balanced, result.SchemeGuid);
        Assert.True(result.ConfigurationSaved);
        Assert.True(result.SchemeActivated);
        Assert.True(result.ReadBackVerified);
        Assert.Equal(Balanced, result.ActualActiveSchemeGuid);
        Assert.Equal(timeout, result.ReadBackTimeout);
        Assert.Equal(1800u, native.LastWrittenValue);
        Assert.Equal(Balanced, native.LastWrittenScheme);
        Assert.Equal(1, native.SetActiveCalls);
    }

    [Fact]
    public void Timeout_never_writes_zero_and_never_reads_back_as_zero()
    {
        var native = new FakePowerControlNativeApi { Active = Balanced, Schemes = [Balanced] };

        var result = WindowsPowerControl.SetTimeout(
            native, Balanced, PowerSettingTarget.AcDisplay, PowerTimeout.Never, CancellationToken.None);

        Assert.True(result.Result.Succeeded);
        Assert.Equal(0u, native.LastWrittenValue);
        Assert.Equal(PowerTimeoutKind.Never, result.ReadBackTimeout?.Kind);
    }

    [Fact]
    public void Write_failure_does_not_activate_or_claim_saved_configuration()
    {
        var native = new FakePowerControlNativeApi
        {
            Active = Balanced,
            Schemes = [Balanced],
            WriteResult = 5
        };

        var result = WindowsPowerControl.SetTimeout(
            native, Balanced, PowerSettingTarget.AcSleep, PowerTimeout.Never, CancellationToken.None);

        Assert.False(result.Result.Succeeded);
        Assert.Equal(PowerControlOutcome.Unauthorized, result.Result.Outcome);
        Assert.Equal("control_win32_5", result.Result.ErrorCode);
        Assert.False(result.ConfigurationSaved);
        Assert.False(result.SchemeActivated);
        Assert.Equal(Balanced, result.ActualActiveSchemeGuid);
        Assert.Null(result.ReadBackTimeout);
        Assert.Equal(0, native.SetActiveCalls);
    }

    [Fact]
    public void Activation_failure_reports_partial_saved_state()
    {
        var native = new FakePowerControlNativeApi
        {
            Active = Balanced,
            Schemes = [Balanced],
            SetActiveResult = 87
        };

        var result = WindowsPowerControl.SetTimeout(
            native, Balanced, PowerSettingTarget.AcSleep, PowerTimeout.Never, CancellationToken.None);

        Assert.False(result.Result.Succeeded);
        Assert.Equal("control_activation_failed", result.Result.ErrorCode);
        Assert.True(result.ConfigurationSaved);
        Assert.False(result.SchemeActivated);
        Assert.False(result.ReadBackVerified);
        Assert.Equal(Balanced, result.ActualActiveSchemeGuid);
        Assert.Equal(PowerTimeout.Never, result.ReadBackTimeout);
    }

    [Fact]
    public void Active_plan_changed_during_activation_reports_partial_failure()
    {
        var native = new FakePowerControlNativeApi
        {
            Active = Balanced,
            Schemes = [Balanced],
            ActiveAfterSet = HighPerformance
        };

        var result = WindowsPowerControl.SetTimeout(
            native, Balanced, PowerSettingTarget.AcSleep, PowerTimeout.Never, CancellationToken.None);

        Assert.Equal("control_activation_failed", result.Result.ErrorCode);
        Assert.True(result.ConfigurationSaved);
        Assert.False(result.SchemeActivated);
        Assert.Equal(Balanced, result.SchemeGuid);
        Assert.Equal(HighPerformance, result.ActualActiveSchemeGuid);
        Assert.Equal(PowerTimeout.Never, result.ReadBackTimeout);
    }

    [Fact]
    public void Readback_failure_after_activation_is_distinguished()
    {
        var native = new FakePowerControlNativeApi
        {
            Active = Balanced,
            Schemes = [Balanced],
            ReadResult = 87
        };

        var result = WindowsPowerControl.SetTimeout(
            native, Balanced, PowerSettingTarget.AcSleep, PowerTimeout.Never, CancellationToken.None);

        Assert.Equal("control_readback_failed", result.Result.ErrorCode);
        Assert.True(result.ConfigurationSaved);
        Assert.True(result.SchemeActivated);
        Assert.False(result.ReadBackVerified);
        Assert.Equal(Balanced, result.ActualActiveSchemeGuid);
        Assert.Null(result.ReadBackTimeout);
    }

    [Fact]
    public void Readback_mismatch_is_not_reported_as_success()
    {
        var native = new FakePowerControlNativeApi
        {
            Active = Balanced,
            Schemes = [Balanced],
            OverrideReadBack = 900
        };

        var result = WindowsPowerControl.SetTimeout(
            native, Balanced, PowerSettingTarget.AcSleep, PowerTimeout.Timed(TimeSpan.FromMinutes(5)), CancellationToken.None);

        Assert.Equal("control_readback_mismatch", result.Result.ErrorCode);
        Assert.True(result.ConfigurationSaved);
        Assert.True(result.SchemeActivated);
        Assert.False(result.ReadBackVerified);
        Assert.Equal(Balanced, result.ActualActiveSchemeGuid);
        Assert.Equal(PowerTimeout.Timed(TimeSpan.FromSeconds(900)), result.ReadBackTimeout);
    }

    [Fact]
    public void Missing_active_plan_is_rejected_without_write()
    {
        var native = new FakePowerControlNativeApi { Active = null, Schemes = [Balanced] };

        var result = WindowsPowerControl.SetTimeout(
            native, Balanced, PowerSettingTarget.AcSleep, PowerTimeout.Never, CancellationToken.None);

        Assert.Equal("control_no_active_plan", result.Result.ErrorCode);
        Assert.Equal(0, native.WriteCalls);
    }
}

internal sealed class FakePowerControlNativeApi : IPowerControlNativeApi
{
    public Guid? Active { get; set; } = new("381b4222-f694-41f0-9685-ff5bb260df2e");

    public IReadOnlyList<Guid> Schemes { get; set; } = [];

    public bool FailFriendlyName { get; set; }

    public bool ChangeActiveAfterWrite { get; set; }

    public uint WriteResult { get; set; }

    public uint SetActiveResult { get; set; }

    public uint ReadResult { get; set; }

    public Guid? ActiveAfterSet { get; set; }

    public uint? OverrideReadBack { get; set; }

    public int WriteCalls { get; private set; }

    public int SetActiveCalls { get; private set; }

    public Guid LastWrittenScheme { get; private set; }

    public uint LastWrittenValue { get; private set; }

    private readonly Dictionary<(Guid Scheme, Guid Group, Guid Setting, bool IsAc), uint> _values = [];

    public uint GetActiveScheme(out Guid? schemeGuid)
    {
        schemeGuid = Active;
        return Active is null ? 2u : 0u;
    }

    public uint EnumerateSchemes(uint index, out Guid schemeGuid)
    {
        if (index >= Schemes.Count)
        {
            schemeGuid = Guid.Empty;
            return PowerControlNativeAdapter.ErrorNoMoreItems;
        }

        schemeGuid = Schemes[(int)index];
        return 0;
    }

    public uint ReadFriendlyName(Guid schemeGuid, out string? friendlyName)
    {
        if (FailFriendlyName)
        {
            friendlyName = null;
            return 87;
        }

        friendlyName = schemeGuid == new Guid("381b4222-f694-41f0-9685-ff5bb260df2e") ? "Balanced"
            : schemeGuid == new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c") ? "High performance"
            : "Power saver";
        return 0;
    }

    public uint ReadValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, bool isAc, out uint value)
    {
        if (ReadResult != 0)
        {
            value = 0;
            return ReadResult;
        }

        value = OverrideReadBack ?? (_values.TryGetValue((schemeGuid, subGroupGuid, settingGuid, isAc), out var stored) ? stored : 0u);
        return 0;
    }

    public uint WriteValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid settingGuid, bool isAc, uint value)
    {
        WriteCalls++;
        if (ChangeActiveAfterWrite)
            Active = new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
        if (WriteResult != 0)
            return WriteResult;
        LastWrittenScheme = schemeGuid;
        LastWrittenValue = value;
        _values[(schemeGuid, subGroupGuid, settingGuid, isAc)] = value;
        return 0;
    }

    public uint SetActiveScheme(Guid schemeGuid)
    {
        SetActiveCalls++;
        if (SetActiveResult != 0)
            return SetActiveResult;
        Active = ActiveAfterSet ?? schemeGuid;
        return 0;
    }
}
