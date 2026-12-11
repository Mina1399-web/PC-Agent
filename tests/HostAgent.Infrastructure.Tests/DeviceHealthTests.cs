using System.Text.Json;
using HostAgent.Core.Models.Inventory;
using HostAgent.Infrastructure.Collectors;
using HostAgent.Infrastructure.Dashboard;
using HostAgent.Infrastructure.Pipes;
using HostAgent.Service;
using Xunit;
using Status = HostAgent.Infrastructure.Collectors.WindowsDeviceHealthReader.Status;

namespace HostAgent.Infrastructure.Tests;

public sealed class DeviceHealthTests
{
    [Theory]
    [InlineData(0,0,22,"healthy",null)]
    [InlineData(0,1024,22,"unknown","disabled")]
    [InlineData(0,1024,10,"unhealthy","unhealthy")]
    [InlineData(0,1024,0,"unknown","unknown")]
    [InlineData(13,1024,10,"unavailable","unavailable")]
    [InlineData(51,1024,10,"access_denied","access_denied")]
    public void Windows_return_and_problem_bit_govern_classification(int result,int flags,int problem,
        string outcome,string? finding)
    {
        var report=Project(new Status(Guid.Empty,(uint)result,(uint)flags,(uint)problem));
        Assert.Equal(outcome,report.Outcome);
        if(finding is null) Assert.Empty(report.Findings);
        else
        {
            var row=Assert.Single(report.Findings);
            Assert.Equal(finding,row.State);
            Assert.Equal(finding is "disabled" or "unhealthy" ? (uint?)problem : null,row.ProblemCode);
        }
    }

    [Fact]
    public void Bounded_and_missing_samples_do_not_assert_health()
    {
        Assert.Equal("unknown",Project().Outcome);
        var limit=WindowsDeviceHealthReader.Project(Enumerable.Repeat(new Status(Guid.Empty,0,1024,22),1100),
            TimeProvider.System,default);
        Assert.Equal("partial",limit.Coverage.Status);
        Assert.Equal(1024,limit.Enumerated);
        Assert.Equal(32,limit.Findings.Count);
        Assert.Equal("unknown",limit.Outcome);
        var partial=Project(new(Guid.Empty,0,0,0),new(Guid.Empty,13,1024,10));
        Assert.Equal("partial",partial.Coverage.Status);
        Assert.Equal("unknown",partial.Outcome);
    }

    [Fact]
    public async Task Report_is_fixed_read_only_bounded_and_expired_findings_are_historical()
    {
        await using var fixture=await OperatingModeTests.Fixture.Create();
        var cache=new DeviceHealthCache();
        var report=Project(new Status(Guid.NewGuid(),0,1024,10));
        Assert.Equal("unhealthy", report.Outcome);
        var at=report.Coverage.AtUtc!.Value;
        var stale=report.At(at.AddMinutes(16));
        Assert.Equal("unknown",stale.Outcome);
        Assert.Equal("stale",stale.Coverage.Status);
        Assert.Single(stale.Findings);
        Assert.Equal(at,stale.Coverage.AtUtc);
        var dispatcher=new DashboardDispatcher(fixture.Store,new(),new(),TimeProvider.System,deviceHealth:cache);
        var bytes=await dispatcher.DispatchAsync(ViewProtocol.Request("device-health",new{}),default);
        Assert.InRange(bytes.Length,1,HelperProtocol.MaximumFrameBytes);
        using var reply=JsonDocument.Parse(bytes);
        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        var read=reply.RootElement.GetProperty("data").Deserialize<DeviceHealthReport>()!;
        Assert.Equal("unknown",read.Outcome);
        Assert.Equal("waiting_for_sample",read.Coverage.Reason);
        Assert.Equal(0,fixture.Helper.Calls);
        Assert.Throws<InvalidDataException>(()=>ViewProtocol.Request("device-health",new{target="another"}));
    }

    [Fact]
    public void Native_read_returns_only_bounded_local_device_evidence()
    {
        var report=new WindowsDeviceHealthReader(TimeProvider.System).Read(default);
        Assert.InRange(report.Enumerated,0,1024);
        Assert.InRange(report.Checked,0,report.Enumerated);
        Assert.InRange(report.Findings.Count,0,32);
        Assert.Equal(DeviceHealthReport.Source,report.Coverage.Source);
        Assert.NotNull(report.Coverage.AtUtc);
    }

    [Fact]
    public void Device_health_wire_finding_exposes_only_the_pseudonymous_identity_contract()
    {
        const string rawId = "USB\\VID_1234&PID_5678\\RAW-INSTANCE-SENTINEL";
        const string keySentinel = "secret-key-sentinel-not-a-wire-field";
        var finding = JsonSerializer.Deserialize<DeviceHealthFinding>(
            """{"DeviceClass":null,"ProblemCode":10,"State":"unhealthy","Description":"unhealthy","DeviceName":"USB keyboard","DeviceReference":"pnp-00112233445566778899aabbccddeeff","IdentityStatus":"identified","InstanceId":"USB\\\\VID_1234&PID_5678\\\\RAW-INSTANCE-SENTINEL","IdentityKey":"secret-key-sentinel-not-a-wire-field"}""")!;

        using var encoded = JsonDocument.Parse(JsonSerializer.Serialize(finding));
        var json = encoded.RootElement.GetRawText();
        Assert.Equal("USB keyboard", encoded.RootElement.GetProperty("DeviceName").GetString());
        Assert.Equal("pnp-00112233445566778899aabbccddeeff", encoded.RootElement.GetProperty("DeviceReference").GetString());
        Assert.Equal("identified", encoded.RootElement.GetProperty("IdentityStatus").GetString());
        Assert.DoesNotContain(rawId, json, StringComparison.Ordinal);
        Assert.DoesNotContain(keySentinel, json, StringComparison.Ordinal);
    }

    [Fact]
    public void Same_named_devices_receive_distinct_refresh_stable_pseudonymous_references()
    {
        DeviceHealthReport ProjectOne(string instanceId, byte[] key) => WindowsDeviceHealthReader.Project(
            [new Status(Guid.Parse("11111111-2222-3333-4444-555555555555"), 0, 1024, 10,
                "USB keyboard", "USB input device", instanceId)], TimeProvider.System, CancellationToken.None, key);
        var key = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();

        var first = Assert.Single(ProjectOne("USB\\VID_1234&PID_5678\\PORT-A", key).Findings);
        var sameRefresh = Assert.Single(ProjectOne("USB\\VID_1234&PID_5678\\PORT-A", key).Findings);
        var otherDevice = Assert.Single(ProjectOne("USB\\VID_1234&PID_5678\\PORT-B", key).Findings);
        var afterRestart = Assert.Single(ProjectOne("USB\\VID_1234&PID_5678\\PORT-A",
            Enumerable.Repeat((byte)0xA5, 32).ToArray()).Findings);

        Assert.Equal("USB keyboard", first.DeviceName);
        Assert.StartsWith("pnp-", first.DeviceReference, StringComparison.Ordinal);
        Assert.Equal(36, first.DeviceReference!.Length);
        Assert.Equal("pnp-64e7cebcb5992920d50582cebb61bee4", first.DeviceReference);
        Assert.Equal("identified", first.IdentityStatus);
        Assert.Equal(first.DeviceReference, sameRefresh.DeviceReference);
        Assert.NotEqual(first.DeviceReference, otherDevice.DeviceReference);
        Assert.NotEqual(first.DeviceReference, afterRestart.DeviceReference);

        var wire = JsonSerializer.Serialize(ProjectOne("USB\\VID_1234&PID_5678\\RAW-INSTANCE-SENTINEL", key));
        Assert.DoesNotContain("USB\\VID_1234&PID_5678\\RAW-INSTANCE-SENTINEL", wire, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(key), wire, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Missing_device_identity_keeps_the_problem_and_does_not_invent_a_reference()
    {
        var report = WindowsDeviceHealthReader.Project(
            [new Status(Guid.Parse("11111111-2222-3333-4444-555555555555"), 0, 1024, 10,
                "USB keyboard", "USB input device", null)], TimeProvider.System, CancellationToken.None,
            Enumerable.Repeat((byte)0x42, 32).ToArray());

        var finding = Assert.Single(report.Findings);
        Assert.Equal("unhealthy", report.Outcome);
        Assert.Equal("unhealthy", finding.State);
        Assert.Equal("USB keyboard", finding.DeviceName);
        Assert.Null(finding.DeviceReference);
        Assert.Equal("unknown", finding.IdentityStatus);
    }

    [Fact]
    public void Older_device_findings_without_identity_fields_remain_unknown()
    {
        var finding = JsonSerializer.Deserialize<DeviceHealthFinding>(
            """{"DeviceClass":null,"ProblemCode":10,"State":"unhealthy","Description":"unhealthy"}""")!;

        Assert.Null(finding.DeviceName);
        Assert.Null(finding.DeviceReference);
        Assert.Equal("unknown", finding.IdentityStatus);
    }

    [Fact]
    public void Device_names_strip_unicode_controls_collapse_space_and_stop_at_128_scalars()
    {
        Assert.Equal("USB Keyboard", WindowsPnpIdentity.SelectName("\u202E USB\0  Keyboard \u2066", "Fallback"));
        Assert.Equal("Device Description", WindowsPnpIdentity.SelectName(" \u202E ", "  Device\nDescription  "));

        var longName = WindowsPnpIdentity.SanitizeName(string.Concat(Enumerable.Repeat("😀", 140)));
        Assert.Equal(128, longName!.EnumerateRunes().Count());
    }

    private static DeviceHealthReport Project(params Status[] statuses) =>
        WindowsDeviceHealthReader.Project(statuses,TimeProvider.System,default);
}
