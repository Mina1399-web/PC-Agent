using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Telemetry;
using System.Text.Json;
using Xunit;

namespace HostAgent.Core.Tests;

public sealed class DashboardRecommendationTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 12, 12, 0, 0, TimeSpan.Zero);
    private static DashboardSnapshot Empty => new(Now,"Shadow",true,false,null,null,null,[],[],[],null,[],[],[],[]);
    private static ViewMetric[] Sustained(double value) => Enumerable.Range(0,5).Select(i=>new ViewMetric(Now.AddMinutes(i-4),value)).ToArray();

    [Fact]
    public void Sustained_cpu_and_memory_have_separate_evidence_and_no_automatic_action()
    {
        var cards=new RecommendationEngine().Evaluate(Empty with{RecentCpu=Sustained(95),RecentMemory=Sustained(93)},Now);
        Assert.Equal(new[]{"sustained_cpu","sustained_memory"},cards.Select(x=>x.Code));
        Assert.Equal(GuidedAction.Startup,cards[0].Action);
        Assert.Equal(GuidedAction.Apps,cards[1].Action);
        Assert.All(cards,x=>{Assert.NotEmpty(x.Evidence);Assert.NotEmpty(x.Impact);Assert.NotEmpty(x.Rollback);});
    }

    [Fact]
    public void Full_disk_recommends_review_instead_of_claiming_files_are_safe_to_delete()
    {
        var cards=new RecommendationEngine().Evaluate(Empty with{Disks=[new("C:",5,100,Now)]},Now);
        var card=Assert.Single(cards);
        Assert.Equal("disk_space:C:",card.Code);
        Assert.Equal(GuidedAction.Storage,card.Action);
        Assert.Contains("5",card.Evidence);
        Assert.Contains("záloh",card.Rollback);
    }

    [Fact]
    public void Disk_recommendation_uses_the_same_low_space_boundaries_as_disk_triage()
    {
        ViewDisk Observe(double usedPercent, long freeBytes, long capacityBytes)
        {
            var volume = new DiskVolumeTelemetry("C:\\", "", "NTFS", capacityBytes,
                capacityBytes - freeBytes, freeBytes, usedPercent);
            return new("C:", freeBytes, capacityBytes, Now) { IsLowSpace = volume.IsLowSpace, UsedPercent = volume.UsedPercent };
        }

        var engine = new RecommendationEngine();
        Assert.Single(engine.Evaluate(Empty with { Disks = [Observe(95, 2_147_483_648, 42_949_672_960)] }, Now));
        Assert.Empty(engine.Evaluate(Empty with { Disks = [Observe(94.99, 2_147_483_648, 42_949_672_960)] }, Now));
        Assert.Single(engine.Evaluate(Empty with { Disks = [Observe(50, 1_073_741_823, 4_294_967_296)] }, Now));
        Assert.Empty(engine.Evaluate(Empty with { Disks = [Observe(50, 1_073_741_824, 4_294_967_296)] }, Now));
    }

    [Fact]
    public void Legacy_view_disk_payload_without_low_space_fields_recovers_warning_from_valid_capacity()
    {
        const string payload = """{"Drive":"C:","FreeBytes":4,"CapacityBytes":100,"AtUtc":"2026-10-12T12:00:00+00:00"}""";
        var disk = Assert.IsType<ViewDisk>(JsonSerializer.Deserialize<ViewDisk>(payload));

        Assert.Null(disk.IsLowSpace);
        Assert.Null(disk.UsedPercent);
        Assert.True(disk.LowSpaceStatus);
        Assert.Single(new RecommendationEngine().Evaluate(Empty with { Disks = [disk] }, Now));
        var invalid = disk with { CapacityBytes = 0 };
        Assert.Null(invalid.LowSpaceStatus);
        Assert.Empty(new RecommendationEngine().Evaluate(Empty with { Disks = [invalid] }, Now));
    }

    [Fact]
    public void Single_spike_missing_stale_future_duplicate_or_gapped_samples_do_not_recommend()
    {
        foreach(var samples in new IReadOnlyList<ViewMetric>[] {[],[new(Now,99)],Sustained(99).Select(x=>x with{AtUtc=x.AtUtc.AddHours(-1)}).ToArray(),
            Sustained(99).Select(x=>x with{AtUtc=x.AtUtc.AddHours(1)}).ToArray(),Enumerable.Repeat(new ViewMetric(Now,99),5).ToArray(),
            [new(Now.AddMinutes(-20),99),new(Now.AddMinutes(-10),99),new(Now,99)],Sustained(40),Sustained(double.NaN)})
            Assert.Empty(new RecommendationEngine().Evaluate(Empty with{RecentCpu=samples,RecentMemory=samples},Now));
        Assert.Empty(new RecommendationEngine().Evaluate(Empty with{Disks=[new("C:",1,100,Now.AddHours(-1)),new("D:",1,0,Now)]},Now));
    }

    [Fact]
    public void Crash_card_preserves_classification_only_confidence_and_does_not_offer_driver_repair()
    {
        var cards=new RecommendationEngine().Evaluate(Empty with{Incidents=[new(Guid.NewGuid().ToString("N"),"Active","bugcheck_irql_not_less_or_equal",88,"High",Now,2)]},Now);
        var card=Assert.Single(cards);
        Assert.Equal("analyze_crash",card.Code);
        Assert.Contains("klasifikace",card.Evidence);
        Assert.Contains("88",card.Evidence);
        Assert.Equal(GuidedAction.Investigate,card.Action);
        Assert.Contains("ovladač",card.Impact);
    }

    [Theory]
    [InlineData("service_stopped")]
    [InlineData("service_crash")]
    public void Service_incidents_receive_only_bound_read_only_investigation(string code)
    {
        const string id = "11111111111111111111111111111111";
        var incident = new ViewIncident(id, "Active", code, 78, "High", Now.AddMinutes(-8), 1)
            { AffectedService = "PRIVATE_SERVICE_SENTINEL" };
        var snapshot = Empty with { Incidents = [incident] };
        var engine = new RecommendationEngine();
        var card = Assert.Single(engine.Evaluate(snapshot, Now));
        Assert.Equal("inspect_service_failure", card.Code);
        Assert.Equal(GuidedAction.Investigate, card.Action);
        Assert.Equal(id, card.IncidentId);
        Assert.DoesNotContain("PRIVATE_SERVICE_SENTINEL", JsonSerializer.Serialize(card));

        foreach (var disallowed in new[] {
            incident with { State = "Resolved" }, incident with { State = "Failed" },
            incident with { State = "Invalid" }, incident with { ResolvedAtUtc = Now },
            incident with { Code = "other_diagnosis" }, incident with { Code = code + "_unknown" },
            incident with { AtUtc = Now.AddDays(-2) }, incident with { AtUtc = Now.AddSeconds(1) },
            incident with { Id = "not-an-id" } })
            Assert.Empty(engine.Evaluate(snapshot with { Incidents = [disallowed] }, Now));
        Assert.Empty(engine.Evaluate(snapshot with { Incidents = [incident, incident] }, Now));
        Assert.Empty(engine.Evaluate(snapshot with { GeneratedAtUtc = Now.AddMinutes(-4) }, Now));
        Assert.Empty(engine.Evaluate(snapshot with { Degraded = true }, Now));
    }

    [Fact]
    public void Service_inspection_cards_are_bounded_and_newest_first()
    {
        var incidents = Enumerable.Range(1, 10).Select(index =>
            new ViewIncident(index.ToString("x32"), "Active", "service_crash", 78, "High", Now.AddMinutes(-index), 1))
            .Reverse().ToArray();
        var cards = new RecommendationEngine().Evaluate(Empty with { Incidents = incidents }, Now);
        Assert.Equal(incidents.Reverse().Take(8).Select(incident => incident.Id), cards.Select(card => card.IncidentId));
    }

    [Fact]
    public void Resolved_old_or_unrelated_incidents_do_not_create_crash_card()
    {
        Assert.Empty(new RecommendationEngine().Evaluate(Empty with{Incidents=[new("a","Resolved","windows_bugcheck",80,"High",Now,1),
            new("b","Active","windows_bugcheck",80,"High",Now.AddDays(-2),1),new("c","Active","service_crash",90,"High",Now,1)]},Now));
    }
}
