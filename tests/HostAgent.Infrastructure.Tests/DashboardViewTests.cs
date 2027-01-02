using System.Reflection;
using System.Security.Principal;
using Microsoft.Extensions.DependencyInjection;
using System.Text;
using System.Text.Json;
using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Diagnosis;
using HostAgent.Core.Models.Incidents;
using HostAgent.Core.Models.Telemetry;
using HostAgent.Core.Models.Security;
using HostAgent.Infrastructure.Dashboard;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Security;
using HostAgent.Infrastructure.Collectors;
using HostAgent.Infrastructure.Pipes;
using HostAgent.Service;
using HostAgent.Core.Orchestration;
using HostAgent.Core.Contracts;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class DashboardViewTests
{
    [Fact]
    public async Task Gpu_engine_status_command_returns_only_bounded_cached_per_instance_values()
    {
        var now = DateTimeOffset.Parse("2026-12-21T12:00:00Z");
        await using var fixture = await OperatingModeTests.Fixture.Create();
        var cache = new GpuEngineStatusCache();
        cache.Publish(new(WindowsGpuEngineCounterReader.Source, "available", now, null,
        [
            new(@"\GPU Engine(pid_1_luid_0xA_eng_1)\Utilization Percentage", "available", null, 25.5),
            new(@"\GPU Engine(pid_2_luid_0xB_eng_2)\Utilization Percentage", "available", null, 74.25)
        ]), CancellationToken.None);
        var dispatcher = new DashboardDispatcher(fixture.Store, new(), new(), new FixedNow(now), gpuEngineStatus: cache);

        using var reply = JsonDocument.Parse(await dispatcher.DispatchAsync(ViewProtocol.Request("gpu-engine-status", new { }), default));
        var data = reply.RootElement.GetProperty("data");

        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("available", data.GetProperty("State").GetString());
        Assert.Equal(now, data.GetProperty("ObservedAtUtc").GetDateTimeOffset());
        Assert.Equal(2, data.GetProperty("Engines").GetArrayLength());
        Assert.Equal(25.5, data.GetProperty("Engines")[0].GetProperty("UtilizationPercent").GetDouble());
        Assert.Equal(74.25, data.GetProperty("Engines")[1].GetProperty("UtilizationPercent").GetDouble());
        Assert.False(data.TryGetProperty("TotalPercent", out _));
        Assert.False(data.TryGetProperty("AdapterPercent", out _));
        Assert.StartsWith(@"\GPU Engine(", data.GetProperty("Engines")[0].GetProperty("ProviderKey").GetString());
    }

    [Fact]
    public async Task Production_registration_dispatches_samples_from_registered_gpu_and_tpm_bitlocker_caches()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostAgentStore>(fixture.Store);
        services.AddSingleton(new ServiceConfiguration());
        services.AddSingleton<AgentRuntimeHealth>();
        services.AddSingleton<GpuEngineStatusCache>();
        services.AddSingleton<TpmBitLockerStatusCache>();
        ServiceAdministration.Add(services, WindowsIdentity.GetCurrent().User!);
        // Resolve the production registration without starting either hosted pipe worker.
        using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<DashboardDispatcher>();
        var gpu = provider.GetRequiredService<GpuEngineStatusCache>();
        var security = provider.GetRequiredService<TpmBitLockerStatusCache>();
        var now = DateTimeOffset.UtcNow.AddSeconds(-1);
        gpu.Publish(new(WindowsGpuEngineCounterReader.Source, "available", now, null,
            [new(@"\GPU Engine(pid_1_luid_0xA_eng_1)\Utilization Percentage", "available", null, 25.5)]), default);
        security.Publish((new(TpmStatusEvidence.WmiSource, "available", now, null, true, true, false, "2.0"),
            new(BitLockerStatusEvidence.WmiSource, "available", now, null,
                [new("C:", "available", null, 1, 1, 100)])), default);

        using var gpuReply = JsonDocument.Parse(await dispatcher.DispatchAsync(ViewProtocol.Request("gpu-engine-status", new { }), default));
        Assert.True(gpuReply.RootElement.GetProperty("ok").GetBoolean());
        var gpuData = gpuReply.RootElement.GetProperty("data");
        Assert.Equal("available", gpuData.GetProperty("State").GetString());
        Assert.Equal(25.5, gpuData.GetProperty("Engines")[0].GetProperty("UtilizationPercent").GetDouble());
        using var securityReply = JsonDocument.Parse(await dispatcher.DispatchAsync(ViewProtocol.Request("tpm-bitlocker-status", new { }), default));
        Assert.True(securityReply.RootElement.GetProperty("ok").GetBoolean());
        var securityData = securityReply.RootElement.GetProperty("data");
        Assert.Equal("available", securityData.GetProperty("Tpm").GetProperty("State").GetString());
        Assert.Equal("available", securityData.GetProperty("BitLocker").GetProperty("State").GetString());
        Assert.Single(securityData.GetProperty("BitLocker").GetProperty("Volumes").EnumerateArray());

        // A later limited sample from the same registered singleton remains honest.
        security.Publish((new(TpmStatusEvidence.WmiSource, "access_denied", now, "access_denied", null, null, null, null),
            new(BitLockerStatusEvidence.WmiSource, "unavailable", now, "status_source_missing", [])), default);
        using var limitedReply = JsonDocument.Parse(await dispatcher.DispatchAsync(ViewProtocol.Request("tpm-bitlocker-status", new { }), default));
        var limited = limitedReply.RootElement.GetProperty("data");
        Assert.Equal("access_denied", limited.GetProperty("Tpm").GetProperty("State").GetString());
        Assert.Equal("unavailable", limited.GetProperty("BitLocker").GetProperty("State").GetString());
        Assert.Empty(limited.GetProperty("BitLocker").GetProperty("Volumes").EnumerateArray());
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    public async Task Overview_exposes_only_loaded_outbound_flags_and_time(bool available, bool push, bool heartbeat)
    {
        var now = DateTimeOffset.Parse("2026-12-21T12:00:00Z");
        await using var fixture = await OperatingModeTests.Fixture.Create();
        var config = new ServiceConfiguration { ConfigurationAvailable=available, EnablePushover=push, EnableHeartbeat=heartbeat };
        var dispatcher = new DashboardDispatcher(fixture.Store, config, new(), new FixedNow(now));
        using var reply = JsonDocument.Parse(await dispatcher.DispatchAsync(ViewProtocol.Request("overview", new { }), default));
        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        var data = reply.RootElement.GetProperty("data");
        Assert.Equal(available, data.TryGetProperty("OutboundLoadedConfiguration", out var status));
        if (!available) return;
        Assert.Equal(3, status.EnumerateObject().Count());
        Assert.Equal(push, status.GetProperty("EnablePushover").GetBoolean());
        Assert.Equal(heartbeat, status.GetProperty("EnableHeartbeat").GetBoolean());
        Assert.Equal(now, status.GetProperty("SampledAtUtc").GetDateTimeOffset());
    }
    private sealed class FixedNow(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FixedNotificationHistoryReader(NotificationDeliveryHistory history) : INotificationHistoryReader
    {
        public int? RequestedLimit { get; private set; }
        public ValueTask<NotificationDeliveryHistory> ReadRecentAsync(int limit, DateTimeOffset sampledAtUtc,
            CancellationToken cancellationToken)
        {
            RequestedLimit = limit;
            return ValueTask.FromResult(history);
        }
    }

    [Fact]
    public async Task Overview_exposes_only_bounded_notification_delivery_state_and_time()
    {
        var now = DateTimeOffset.Parse("2026-12-21T12:00:00Z");
        await using var fixture = await OperatingModeTests.Fixture.Create();
        var reader = new FixedNotificationHistoryReader(new("available", null, now,
            [new(DeliveryState.Queued, now.AddMinutes(-1)) { CurrentRecordedState = DeliveryState.Failed }]));
        var dispatcher = new DashboardDispatcher(fixture.Store, new(), new(), new FixedNow(now),
            notificationHistory: reader);

        using var reply = JsonDocument.Parse(await dispatcher.DispatchAsync(ViewProtocol.Request("overview", new { }), default));
        var history = reply.RootElement.GetProperty("data").GetProperty("NotificationDeliveryHistory");

        Assert.Equal(8, reader.RequestedLimit);
        Assert.Equal("available", history.GetProperty("Status").GetString());
        Assert.Single(history.GetProperty("Events").EnumerateArray());
        Assert.Equal("Queued", history.GetProperty("Events")[0].GetProperty("State").GetString());
        Assert.Equal("Failed", history.GetProperty("Events")[0].GetProperty("CurrentRecordedState").GetString());
        Assert.False(history.GetProperty("Events")[0].TryGetProperty("IncidentId", out _));
        Assert.False(history.GetProperty("Events")[0].TryGetProperty("Message", out _));
        Assert.False(history.GetProperty("Events")[0].TryGetProperty("Receipt", out _));
    }

    [Fact]
    public async Task Overview_marks_future_notification_sample_partial_and_drops_future_events()
    {
        var now = DateTimeOffset.Parse("2026-12-21T12:00:00Z");
        await using var fixture = await OperatingModeTests.Fixture.Create();
        var reader = new FixedNotificationHistoryReader(new("available", null, now.AddMinutes(1),
            [new(DeliveryState.Sent, now.AddMinutes(2))]));
        var dispatcher = new DashboardDispatcher(fixture.Store, new(), new(), new FixedNow(now),
            notificationHistory: reader);

        using var reply = JsonDocument.Parse(await dispatcher.DispatchAsync(ViewProtocol.Request("overview", new { }), default));
        var history = reply.RootElement.GetProperty("data").GetProperty("NotificationDeliveryHistory");

        Assert.Equal("partial", history.GetProperty("Status").GetString());
        Assert.Equal("invalid_sample_time", history.GetProperty("Reason").GetString());
        Assert.Empty(history.GetProperty("Events").EnumerateArray());
        Assert.True(history.GetProperty("SampledAtUtc").GetDateTimeOffset() > now);
    }

    [Fact]
    public void Overview_payload_preserves_provenance_in_process_and_serializes_exact_data_state_keys()
    {
        var observedAtUtc = DateTimeOffset.Parse("2026-12-02T10:00:00Z");
        var state = new ViewDataState("cpu", observedAtUtc, "available", null);
        var snapshot = new DashboardSnapshot(
            state.AtUtc!.Value,
            "Shadow",
            true,
            false,
            null,
            null,
            null,
            [],
            [],
            [],
            null,
            [],
            [],
            [],
            [])
        {
            DataState = new ViewOverviewData(state, state, state, state, state, state, state)
        };

        Assert.Equal(new EvidenceProvenance("cpu", observedAtUtc, "available", null), state.Provenance);
        using var payload = JsonDocument.Parse(AdminProtocol.Reply(true, "overview", snapshot));
        var data = payload.RootElement.GetProperty("data");
        Assert.True(data.TryGetProperty("DataState", out var dataState));
        var cpuState = dataState.GetProperty("Cpu");
        Assert.Equal(new[] { "Source", "AtUtc", "Status", "Reason" },
            cpuState.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal("cpu", cpuState.GetProperty("Source").GetString());
        Assert.Equal(observedAtUtc, cpuState.GetProperty("AtUtc").GetDateTimeOffset());
        Assert.Equal("available", cpuState.GetProperty("Status").GetString());
        Assert.True(cpuState.GetProperty("Reason").ValueKind is JsonValueKind.Null);
        Assert.False(cpuState.TryGetProperty("Provenance", out _));
        Assert.False(data.TryGetProperty("PhysicalMemory", out _));
        Assert.Null(data.Deserialize<DashboardSnapshot>()!.PhysicalMemory);
    }

    [Theory]
    [InlineData("overview")]
    [InlineData("incident")]
    [InlineData("investigate")]
    public async Task View_incident_projection_does_not_load_unused_archived_snapshots(string command)
    {
        await using var f = await OperatingModeTests.Fixture.Create();
        var expected = Assert.Single(await f.Store.ReadIncidentHeadsAsync(default));
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={f.Path};Pooling=False");
        await connection.OpenAsync();
        await using var update = connection.CreateCommand();
        // A canary: valid SQLite JSON but deliberately not an IncidentSnapshot.
        // View only needs the valid committed head, never this archive payload.
        update.CommandText = "UPDATE incident_snapshots SET payload_json='[]';";
        Assert.Equal(1, await update.ExecuteNonQueryAsync());
        var dispatcher = new DashboardDispatcher(f.Store, new(), new(), TimeProvider.System);
        var request = command == "incident" ? ViewProtocol.Request(command, new { incidentId = expected.IncidentId })
            : ViewProtocol.Request(command, new { });
        using var reply = JsonDocument.Parse(await dispatcher.DispatchAsync(request, default));
        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean(), "View unnecessarily read an archive snapshot.");
        var data = reply.RootElement.GetProperty("data");
        var incident = command == "incident" ? data.GetProperty("Incident")
            : Assert.Single(data.GetProperty("Incidents").EnumerateArray());
        Assert.Equal(expected.IncidentId, incident.GetProperty("Id").GetString());
        Assert.Equal(expected.LatestDiagnosis.Confidence, incident.GetProperty("Confidence").GetInt32());
        // Archive validation must still surface corruption, not hide or repair it.
        await Assert.ThrowsAsync<JsonException>(() => f.Store.ReadIncidentsAsync(default).AsTask());
    }

    [Fact]
    public async Task Overview_pipe_returns_committed_incident_while_WAL_writer_is_open()
    {
        await using var f = await OperatingModeTests.Fixture.Create();
        var expected = Assert.Single(await f.Store.ReadIncidentHeadsAsync(default));
        await using var writer = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={f.Path};Pooling=False;Cache=Shared");
        await writer.OpenAsync();
        await using var transaction = writer.BeginTransaction();
        await using var update = writer.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE incidents SET payload_json='{}';";
        await update.ExecuteNonQueryAsync();
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var sid = identity.User!;
        var name = "HostAgent-view-wal-" + Guid.NewGuid().ToString("N");
        var dispatcher = new DashboardDispatcher(f.Store, new(), new(), TimeProvider.System);
        var server = new AdminPipeServer(name, sid, sid, dispatcher.DispatchAsync, TimeSpan.FromSeconds(3));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var serving = Task.Run(() => server.ServeOnceAsync(stop.Token));
        try
        {
            var client = new ViewPipeClient(name, sid, TimeSpan.FromSeconds(3));
            using var reply = JsonDocument.Parse(await client.SendAsync(ViewProtocol.Request("overview", new { }), stop.Token));
            Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
            var data = reply.RootElement.GetProperty("data");
            Assert.Equal("Shadow", data.GetProperty("Mode").GetString());
            Assert.True(data.GetProperty("ReadOnly").GetBoolean());
            var incident = Assert.Single(data.GetProperty("Incidents").EnumerateArray());
            Assert.Equal(expected.IncidentId, incident.GetProperty("Id").GetString());
            Assert.Equal(expected.LatestDiagnosis.Confidence, incident.GetProperty("Confidence").GetInt32());
        }
        finally
        {
            stop.Cancel();
            await transaction.RollbackAsync();
            await serving.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Idle_view_listener_does_not_retire_at_a_request_deadline_boundary()
    {
        using var identity=System.Security.Principal.WindowsIdentity.GetCurrent();var sid=identity.User!;
        var name="HostAgent-view-idle-stable-"+Guid.NewGuid().ToString("N");
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var server=new AdminPipeServer(name,sid,sid,(_,_)=>ValueTask.FromResult(AdminProtocol.Reply(true,"overview")),
            TimeSpan.FromMilliseconds(500));
        var serving=server.ServeOnceAsync(stop.Token);
        try
        {
            await Task.Delay(750);
            Assert.False(serving.IsCompleted,"An idle listener retired before a client connected; a concurrent connect can get a closing pipe.");
            using var response=JsonDocument.Parse(await new ViewPipeClient(name,sid,TimeSpan.FromSeconds(2))
                .SendAsync(ViewProtocol.Request("overview",new{}),stop.Token));
            Assert.True(response.RootElement.GetProperty("ok").GetBoolean());
            await serving;
        }
        finally{stop.Cancel();await serving;}
    }

    [Theory]
    [InlineData("gateway_failure", 90)]
    [InlineData("dns_failure", 90)]
    [InlineData("internet_connectivity_failure", 80)]
    public async Task Overview_preserves_network_diagnosis_code_and_confidence(string rootCauseCode, int confidence)
    {
        await using var f = await OperatingModeTests.Fixture.Create();
        var now = DateTimeOffset.UtcNow;
        var diagnosis = new Diagnosis(
            Guid.NewGuid().ToString("N"),
            "network:" + rootCauseCode,
            now,
            DiagnosisSeverity.High,
            confidence,
            [],
            new ProbableRootCause(rootCauseCode, "Synthetic network diagnosis", null),
            [],
            new RemediationRecommendation("inspect_network", "Review network connectivity."),
            IncidentLifecycleState.Detected);
        var incident = new Incident(diagnosis.DiagnosisId, diagnosis.CorrelationKey, IncidentLifecycleState.Detected,
            now, now, 1, diagnosis, []);
        await f.Store.SaveIncidentBundleAsync(incident, default);

        var bytes = await new DashboardDispatcher(f.Store, new(), new(), TimeProvider.System)
            .DispatchAsync(ViewProtocol.Request("overview", new { }), default);

        using var reply = JsonDocument.Parse(bytes);
        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        var projected = Assert.Single(reply.RootElement.GetProperty("data").GetProperty("Incidents").EnumerateArray(),
            item => item.GetProperty("Id").GetString() == incident.IncidentId);
        Assert.Equal(rootCauseCode, projected.GetProperty("Code").GetString());
        Assert.Equal(confidence, projected.GetProperty("Confidence").GetInt32());
    }

    [Theory]
    [InlineData("P")]
    [InlineData("InvalidPrefix0")]
    public async Task Overview_omits_noncanonical_affected_disk_subject_without_failing_projection(string subject)
    {
        await using var f = await OperatingModeTests.Fixture.Create();
        var now = DateTimeOffset.UtcNow;
        var diagnosis = new Diagnosis(
            Guid.NewGuid().ToString("N"),
            "disk_failure_predicted:" + subject,
            now,
            DiagnosisSeverity.High,
            90,
            [],
            new ProbableRootCause("disk_failure_predicted", "Synthetic disk diagnosis", subject),
            [],
            new RemediationRecommendation("inspect_disk", "Review the reported disk."),
            IncidentLifecycleState.Detected);
        var incident = new Incident(diagnosis.DiagnosisId, diagnosis.CorrelationKey, IncidentLifecycleState.Detected,
            now, now, 1, diagnosis, []);
        await f.Store.SaveIncidentBundleAsync(incident, default);

        var bytes = await new DashboardDispatcher(f.Store, new(), new(), TimeProvider.System)
            .DispatchAsync(ViewProtocol.Request("overview", new { }), default);

        using var reply = JsonDocument.Parse(bytes);
        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        var projected = Assert.Single(reply.RootElement.GetProperty("data").GetProperty("Incidents").EnumerateArray(),
            item => item.GetProperty("Id").GetString() == incident.IncidentId);
        Assert.Equal("disk_failure_predicted", projected.GetProperty("Code").GetString());
        Assert.True(!projected.TryGetProperty("AffectedDisk", out var affectedDisk)
            || affectedDisk.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task Overview_reports_stage_timings_without_payload_or_exception_text()
    {
        await using var f=await OperatingModeTests.Fixture.Create();var diagnostics=new List<DashboardDispatchDiagnostic>();
        var dispatcher=new DashboardDispatcher(f.Store,new(),new(),TimeProvider.System,diagnostics.Add);
        using var response=JsonDocument.Parse(await dispatcher.DispatchAsync(ViewProtocol.Request("overview",new{}),default));
        Assert.True(response.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains(diagnostics,x=>x.Stage=="metric_cpu");
        Assert.Contains(diagnostics,x=>x.Stage=="telemetry_disk");
        Assert.Contains(diagnostics,x=>x.Stage=="incident_heads");
        Assert.Contains(diagnostics,x=>x.Stage=="serialize_overview");
        Assert.All(diagnostics,x=>Assert.InRange(x.ElapsedMilliseconds,0,30_000));
        var safe=JsonSerializer.Serialize(diagnostics);
        Assert.DoesNotContain(f.Path,safe,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("payload",safe,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("exception",safe,StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Five_second_collection_preserves_sustained_recommendations_and_complete_24hour_history_with_bounded_frames()
    {
        await using var f=await OperatingModeTests.Fixture.Create();var now=DateTimeOffset.UtcNow;
        await using(var connection=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={f.Path};Pooling=False"))
        {
            await connection.OpenAsync();await using var transaction=connection.BeginTransaction();
            await using var command=connection.CreateCommand();command.Transaction=transaction;
            command.CommandText="INSERT INTO baseline_samples(sample_id,metric_name,scope,sampled_at_utc,value) VALUES($id,'cpu.usage.percent','host',$at,95)";
            var id=command.Parameters.Add("$id",Microsoft.Data.Sqlite.SqliteType.Text);var at=command.Parameters.Add("$at",Microsoft.Data.Sqlite.SqliteType.Text);
            for(var i=0;i<=17280;i++){id.Value=Guid.NewGuid().ToString("D");at.Value=now.AddSeconds(-i*5).ToString("O",System.Globalization.CultureInfo.InvariantCulture);await command.ExecuteNonQueryAsync();}
            await transaction.CommitAsync();
        }
        var dispatcher=new DashboardDispatcher(f.Store,new(){CollectionIntervalSeconds=5},new(),TimeProvider.System);
        var bytes=await dispatcher.DispatchAsync(ViewProtocol.Request("overview",new{}),default);
        using(var reply=JsonDocument.Parse(bytes))
        {
            Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
            var snapshot=reply.RootElement.GetProperty("data").Deserialize<DashboardSnapshot>()!;
            Assert.Contains(new RecommendationEngine().Evaluate(snapshot,DateTimeOffset.UtcNow),x=>x.Code=="sustained_cpu");
            Assert.True(bytes.Length<=16384);
        }
        using var history=JsonDocument.Parse(await dispatcher.DispatchAsync(ViewProtocol.Request("history",new{metric="cpu"}),default));
        var points=history.RootElement.GetProperty("data").Deserialize<ViewMetric[]>()!;
        Assert.True(points.Min(x=>x.AtUtc)<now.AddHours(-23));Assert.InRange(points.Length,96,97);
    }
    [Fact]
    public async Task Actual_interactive_pipe_authenticates_read_access_and_rejects_wrong_owner()
    {
        using var identity=System.Security.Principal.WindowsIdentity.GetCurrent();var sid=identity.User!;
        var interactive=new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.InteractiveSid,null);
        Assert.True(new System.Security.Principal.WindowsPrincipal(identity).IsInRole(interactive));
        var name="HostAgent-view-test-"+Guid.NewGuid().ToString("N");var calls=0;
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var serving=new HostAgent.Infrastructure.Administration.AdminPipeServer(name,sid,interactive,(payload,token)=>
        { Assert.Equal("overview",ViewProtocol.Parse(payload).Command);calls++;return ValueTask.FromResult(HostAgent.Infrastructure.Administration.AdminProtocol.Reply(true,"overview")); },TimeSpan.FromSeconds(2)).ServeOnceAsync(timeout.Token);
        var bytes=await new ViewPipeClient(name,sid,TimeSpan.FromSeconds(2)).SendAsync(ViewProtocol.Request("overview",new{}),timeout.Token);
        await serving;using var reply=JsonDocument.Parse(bytes);Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());Assert.Equal(1,calls);
        serving=new HostAgent.Infrastructure.Administration.AdminPipeServer(name,sid,interactive,(_,_)=>{calls++;return ValueTask.FromResult(Array.Empty<byte>());},TimeSpan.FromSeconds(2)).ServeOnceAsync(timeout.Token);
        using var mismatch=JsonDocument.Parse(await new ViewPipeClient(name,new("S-1-5-21-1-2-3-9999"),TimeSpan.FromSeconds(2)).SendAsync(ViewProtocol.Request("overview",new{}),timeout.Token));
        await serving;Assert.False(mismatch.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("view_identity_mismatch",mismatch.RootElement.GetProperty("code").GetString());Assert.Equal(1,calls);
    }

    [Fact]
    public async Task View_worker_accepts_a_fresh_connection_after_a_timed_out_dispatch()
    {
        using var identity=System.Security.Principal.WindowsIdentity.GetCurrent();var sid=identity.User!;
        var name="HostAgent-view-reconnect-"+Guid.NewGuid().ToString("N");var calls=0;
        var failures=new List<PipeServerDiagnostic>();
        var server=new AdminPipeServer(name,sid,sid,async(_,token)=>
        {
            if(Interlocked.Increment(ref calls)==1)await Task.Delay(Timeout.InfiniteTimeSpan,token);
            return AdminProtocol.Reply(true,"overview");
        },TimeSpan.FromMilliseconds(300),reportDiagnostic:failures.Add);
        using var worker=new DashboardWorker(server.ServeOnceAsync);
        await worker.StartAsync(default);
        try
        {
            var client=new ViewPipeClient(name,sid,TimeSpan.FromSeconds(2));
            using var first=JsonDocument.Parse(await client.SendAsync(ViewProtocol.Request("overview",new{}),default));
            Assert.False(first.RootElement.GetProperty("ok").GetBoolean());
            using var recovered=JsonDocument.Parse(await client.SendAsync(ViewProtocol.Request("overview",new{}),default));
            Assert.True(recovered.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(2,calls);
            var failure=Assert.Single(failures);Assert.Equal("dispatch",failure.Stage);Assert.Equal("server_deadline",failure.Kind);
        }
        finally{await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(3));}
    }

    [Fact]
    public async Task Idle_listener_time_does_not_consume_an_authenticated_views_request_deadline()
    {
        using var identity=System.Security.Principal.WindowsIdentity.GetCurrent();var sid=identity.User!;
        var name="HostAgent-view-late-"+Guid.NewGuid().ToString("N");
        PipeServerDiagnostic? diagnostic=null;
        PipeClientDiagnostic? clientDiagnostic=null;
        var observed=System.Diagnostics.Stopwatch.StartNew();
        long dispatchStarted=-1,dispatchCompleted=-1;
        using var lifetime=new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var serving=new AdminPipeServer(name,sid,sid,async(_,token)=>
        {
            Interlocked.Exchange(ref dispatchStarted,observed.ElapsedMilliseconds);
            await Task.Delay(1200,token);
            Interlocked.Exchange(ref dispatchCompleted,observed.ElapsedMilliseconds);
            return AdminProtocol.Reply(true,"overview");
        },TimeSpan.FromSeconds(2),reportDiagnostic:value=>diagnostic=value).ServeOnceAsync(lifetime.Token);
        await Task.Delay(1200,lifetime.Token);
        var clientStarted=observed.ElapsedMilliseconds;
        using var reply=JsonDocument.Parse(await new ViewPipeClient(name,sid,TimeSpan.FromSeconds(3),
            reportDiagnostic:value=>clientDiagnostic=value)
            .SendAsync(ViewProtocol.Request("overview",new{}),lifetime.Token));
        await serving;
        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean(),
            $"client={reply.RootElement.GetProperty("code").GetString()}; server={diagnostic?.Stage}/{diagnostic?.Kind}; " +
            $"clientStage={clientDiagnostic?.Stage}/{clientDiagnostic?.Kind}/{clientDiagnostic?.ElapsedMilliseconds}; " +
            $"elapsedMs={observed.ElapsedMilliseconds}; clientStartedMs={clientStarted}; " +
            $"dispatchStartedMs={Interlocked.Read(ref dispatchStarted)}; dispatchCompletedMs={Interlocked.Read(ref dispatchCompleted)}");
        Assert.Null(diagnostic);
    }

    [Fact]
    public async Task Client_timeout_and_server_dispatch_deadline_are_reported_as_separate_safe_stages()
    {
        var sid=System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var interactive=new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.InteractiveSid,null);
        var name="HostAgent-view-timeout-"+Guid.NewGuid().ToString("N");
        PipeServerDiagnostic? serverDiagnostic=null;PipeClientDiagnostic? clientDiagnostic=null;
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var serving=new HostAgent.Infrastructure.Administration.AdminPipeServer(name,sid,interactive,
            async(_,token)=>{await Task.Delay(Timeout.InfiniteTimeSpan,token);return Array.Empty<byte>();},
            TimeSpan.FromMilliseconds(800),reportDiagnostic:value=>serverDiagnostic=value).ServeOnceAsync(deadline.Token);
        var bytes=await new ViewPipeClient(name,sid,TimeSpan.FromMilliseconds(250),
            reportDiagnostic:value=>clientDiagnostic=value).SendAsync(ViewProtocol.Request("overview",new{}),deadline.Token);
        await serving;using var reply=JsonDocument.Parse(bytes);
        Assert.False(reply.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("view_unavailable",reply.RootElement.GetProperty("code").GetString());
        Assert.Equal("response_frame",clientDiagnostic?.Stage);Assert.Equal("client_deadline",clientDiagnostic?.Kind);
        Assert.Equal("dispatch",serverDiagnostic?.Stage);Assert.Equal("server_deadline",serverDiagnostic?.Kind);
        Assert.InRange(clientDiagnostic!.ElapsedMilliseconds,150,1500);
        Assert.InRange(serverDiagnostic!.ElapsedMilliseconds,600,2000);
        Assert.DoesNotContain("payload",JsonSerializer.Serialize(clientDiagnostic),StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Caller_cancelled_view_reports_failure_stage_without_losing_diagnostics()
    {
        using var identity=System.Security.Principal.WindowsIdentity.GetCurrent();var sid=identity.User!;
        var name="HostAgent-view-caller-cancel-"+Guid.NewGuid().ToString("N");
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PipeClientDiagnostic? diagnostic=null;
        using var serverLifetime=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var caller=new CancellationTokenSource();
        var serving=new HostAgent.Infrastructure.Administration.AdminPipeServer(name,sid,sid,
            async(_,token)=>{entered.TrySetResult();await Task.Delay(Timeout.InfiniteTimeSpan,token);return Array.Empty<byte>();},
            TimeSpan.FromSeconds(4)).ServeOnceAsync(serverLifetime.Token);
        try
        {
            var pending=new ViewPipeClient(name,sid,TimeSpan.FromSeconds(5),value=>diagnostic=value)
                .SendAsync(ViewProtocol.Request("overview",new{}),caller.Token).AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            caller.Cancel();
            using var reply=JsonDocument.Parse(await pending.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal("view_unavailable",reply.RootElement.GetProperty("code").GetString());
            Assert.NotNull(diagnostic);
            Assert.Equal("response_frame",diagnostic.Stage);
            Assert.Equal("caller_cancelled",diagnostic.Kind);
            Assert.DoesNotContain(name,JsonSerializer.Serialize(diagnostic));
        }
        finally{serverLifetime.Cancel();await serving.WaitAsync(TimeSpan.FromSeconds(2));}
    }

    [Fact]
    public async Task Investigation_returns_wer_identity_without_raw_xml_and_never_moves_checkpoint()
    {
        await using var f=await OperatingModeTests.Fixture.Create();var now=DateTimeOffset.UtcNow;
        await f.Store.SaveCollectorCheckpointAsync("event-log","System","synthetic-checkpoint",now,default);
        var evt=new EventLogEntryMetadata("System","Microsoft-Windows-WER-SystemErrorReporting",123,1001,"Error",now.AddMinutes(-11),"private-machine")
            {BugCheckCode=10,CrashDumpFileName="101226-1234-01.dmp"};
        await Seed(f.Store,"event-log",new EventLogTelemetry(now,[evt],[]),now);
        using var reply=JsonDocument.Parse(await new DashboardDispatcher(f.Store,new(),new(),TimeProvider.System).DispatchAsync(ViewProtocol.Request("investigate",new{}),default));
        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(123,reply.RootElement.GetProperty("data").GetProperty("Events")[0].GetProperty("RecordId").GetInt32());
        Assert.DoesNotContain("private-machine",reply.RootElement.GetRawText());
        Assert.Equal("synthetic-checkpoint",await f.Store.ReadCollectorCheckpointAsync("event-log","System",default));
    }

    [Fact]
    public async Task Investigation_exposes_bounded_system_lifecycle_evidence_without_private_payload()
    {
        await using var f=await OperatingModeTests.Fixture.Create();
        var now=DateTimeOffset.UtcNow;
        await Seed(f.Store,"system",new SystemTelemetry(
            "Windows","10.0","test",now.AddHours(-1),TimeSpan.FromHours(1),
            new SystemLifecycleEvent(6008,"Microsoft/Private Provider",now.AddMinutes(-5))),now);
        using var reply=JsonDocument.Parse(await new DashboardDispatcher(f.Store,new(),new(),TimeProvider.System)
            .DispatchAsync(ViewProtocol.Request("investigate",new{}),default));
        var data=reply.RootElement.GetProperty("data");
        Assert.Equal("system",data.GetProperty("SystemData").GetProperty("Source").GetString());
        Assert.Equal("available",data.GetProperty("SystemData").GetProperty("Status").GetString());
        Assert.Equal(6008,data.GetProperty("LastSystemLifecycleEvent").GetProperty("EventId").GetInt32());
        Assert.Equal("Microsoft_Private_Provider",data.GetProperty("LastSystemLifecycleEvent").GetProperty("Provider").GetString());
        Assert.DoesNotContain("Microsoft/Private Provider",reply.RootElement.GetRawText());
    }

    [Theory]
    [InlineData("overview")]
    [InlineData("investigate")]
    public void Accepts_only_bounded_read_only_commands(string command)
        => Assert.Equal(command,ViewProtocol.Parse(ViewProtocol.Request(command,new{})).Command);

    [Theory]
    [InlineData("{\"version\":1,\"command\":\"execute\",\"body\":{}}")]
    [InlineData("{\"version\":1,\"command\":\"secret-set\",\"body\":{}}")]
    [InlineData("{\"version\":1,\"command\":\"overview\",\"body\":{\"x\":1}}")]
    [InlineData("{\"version\":1,\"command\":\"overview\",\"command\":\"investigate\",\"body\":{}}")]
    [InlineData("{\"version\":1,\"command\":\"history\",\"body\":{\"metric\":\"C:\\\\sensitive\"}}")]
    public void Rejects_mutations_unknown_fields_duplicates_and_arbitrary_series(string json)
        => Assert.Throws<InvalidDataException>(()=>ViewProtocol.Parse(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public async Task Overview_reads_durable_metrics_without_exposing_process_paths_or_network_addresses()
    {
        await using var f=await OperatingModeTests.Fixture.Create();
        var now=DateTimeOffset.UtcNow;
        await f.Store.SaveMetricSampleAsync(new(Guid.NewGuid(),"cpu.usage.percent","host",now.AddSeconds(-10),2),default);
        await f.Store.SaveMetricSampleAsync(new(Guid.NewGuid(),"memory.used.percent","host",now.AddSeconds(-10),1),default);
        await f.Store.SaveMetricSampleAsync(new(Guid.NewGuid(),"cpu.usage.percent","host",now,42),default);
        await f.Store.SaveMetricSampleAsync(new(Guid.NewGuid(),"memory.used.percent","host",now,64),default);
        await Seed(f.Store,"process-services",new ProcessServiceTelemetry(
            [new(42,"example","C:\\synthetic-private-secret.exe",3,12345,now)],[],[]),now);
        await Seed(f.Store,"network",new NetworkTelemetry(
            [new("private-id","private-name","private-desc","Up",["192.0.2.10"],[],[])],[]),now);
        await Seed(f.Store,"disk",new DiskTelemetry([new("C:\\","private-label","NTFS",100,50,50,50)],null,[]),now);
        var dispatch=new DashboardDispatcher(f.Store,new(),new(),TimeProvider.System);
        var bytes=await dispatch.DispatchAsync(ViewProtocol.Request("overview",new{}),default);
        using var reply=JsonDocument.Parse(bytes);
        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        var view=reply.RootElement.GetProperty("data").Deserialize<DashboardSnapshot>()!;
        Assert.Equal(42,view.Cpu!.Value);Assert.Equal(64,view.Memory!.Value);
        Assert.Equal("Shadow",view.Mode);Assert.True(view.ReadOnly);
        Assert.Equal(42,Assert.Single(view.Processes).Pid);Assert.Equal(1,view.ConnectedAdapters);
        Assert.Equal(50,Assert.Single(view.Disks).FreeBytes);
        Assert.DoesNotContain("synthetic-private",Encoding.UTF8.GetString(bytes));
        Assert.DoesNotContain("192.0.2",Encoding.UTF8.GetString(bytes));
        Assert.True(bytes.Length<=16_384);
        Assert.Equal(0,f.Helper.Calls);
    }

    [Fact]
    public async Task Overview_product_service_states_use_exact_names_before_the_generic_row_cap()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        var now = DateTimeOffset.Parse("2026-12-13T16:30:00Z");
        var at = now.AddSeconds(-20);
        ServiceTelemetry[] rows =
        [
            .. Enumerable.Range(0, 35).Select(i => new ServiceTelemetry($"A{i:00}", "HostAgent.Helper", HostServiceStatus.Running)),
            new("HostAgent.Helper.extra", "HostAgent.Helper", HostServiceStatus.Running),
            new("HOSTAGENT", "Private service display name", HostServiceStatus.Running),
            new("hostagent.helper", "Private helper display name", HostServiceStatus.Stopped)
        ];
        await Seed(fixture.Store, "process-services", ProductServiceSample(at, rows), at);

        var dispatcher = new DashboardDispatcher(fixture.Store, new(), new(), new DiskHistoryClock(now));
        var bytes = await dispatcher.DispatchAsync(ViewProtocol.Request("overview", new { }), default);
        using var reply = JsonDocument.Parse(bytes);
        var overview = reply.RootElement.GetProperty("data").Deserialize<DashboardSnapshot>()!;
        Assert.Equal(now, overview.GeneratedAtUtc);
        Assert.Equal(30, overview.Services.Count);
        Assert.DoesNotContain(overview.Services, row => row.Name.StartsWith("HostAgent", StringComparison.OrdinalIgnoreCase));
        var product = Assert.IsType<ViewProductServiceStates>(overview.ProductServiceStates);
        Assert.Equal(HostServiceStatus.Running, product.Service);
        Assert.Equal(HostServiceStatus.Stopped, product.Helper);
        Assert.Equal(new ViewDataState(ServiceStateCoverage.ServiceControllerSource, at, "available", null), product.Evidence);
        Assert.DoesNotContain("Private", Encoding.UTF8.GetString(bytes));
        Assert.Equal(0, fixture.Helper.Calls);
    }

    [Theory]
    [InlineData("complete_missing", "available", null, HostServiceStatus.Running)]
    [InlineData("unknown_enum", "unknown", "invalid_sample", null)]
    [InlineData("undefined_enum", "unknown", "invalid_sample", null)]
    [InlineData("denied", "access_denied", "access_denied", null)]
    [InlineData("unavailable", "unavailable", "collector_unavailable", null)]
    [InlineData("truncated", "unknown", "incomplete_sample", null)]
    [InlineData("wrong_source", "unknown", "invalid_sample", null)]
    [InlineData("wrong_time", "unknown", "invalid_sample", null)]
    [InlineData("wrong_count", "unknown", "invalid_sample", null)]
    [InlineData("duplicate", "unknown", "invalid_sample", null)]
    [InlineData("legacy", "unknown", "missing_sample", null)]
    [InlineData("stale", "stale", "sample_expired", null)]
    [InlineData("future", "unknown", "missing_sample", null)]
    [InlineData("later_failure", "unavailable", "read_timeout", null)]
    public async Task Overview_product_service_states_do_not_infer_helper_status_from_incomplete_evidence(
        string scenario, string state, string? reason, HostServiceStatus? expectedService)
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        var now = DateTimeOffset.Parse("2026-12-13T16:30:00Z");
        var at = scenario switch
        {
            "stale" => now.AddMinutes(-4),
            "future" => now.AddSeconds(1),
            _ => now.AddSeconds(-20)
        };
        var service = new ServiceTelemetry("HostAgent", "Service", HostServiceStatus.Running);
        var helper = new ServiceTelemetry("HostAgent.Helper", "Helper", HostServiceStatus.Running);
        var rows = scenario switch
        {
            "complete_missing" => new[] { service, helper with { ServiceName = "HostAgent.Helper.backup" } },
            "denied" or "unavailable" => [],
            "unknown_enum" => [service, helper with { Status = HostServiceStatus.Unknown }],
            "undefined_enum" => [service, helper with { Status = (HostServiceStatus)42 }],
            "duplicate" => [service, helper, helper with { ServiceName = "hostagent.helper" }],
            _ => [service, helper]
        };
        var sample = ProductServiceSample(at, rows);
        var coverage = sample.ServiceCoverage!;
        sample = sample with
        {
            ServiceCoverage = scenario switch
            {
                "denied" => coverage with { CatalogComplete = false, Reason = "service_catalog_access_denied" },
                "unavailable" => coverage with { CatalogComplete = false, Reason = "service_catalog_unavailable" },
                "truncated" => coverage with { CatalogComplete = false, Reason = "service_list_truncated" },
                "wrong_source" => coverage with { Source = "unverified" },
                "wrong_time" => coverage with { SampledAtUtc = at.AddSeconds(1) },
                "wrong_count" => coverage with { ServicesEnumerated = rows.Length + 1 },
                "legacy" => null,
                _ => coverage
            }
        };
        await Seed(fixture.Store, "process-services", sample, at);
        if (scenario == "later_failure")
            await fixture.Store.SaveServiceHealthAsync(
                new("process-services", now, "Failed", """{"ErrorCode":"collector_timeout"}"""), default);

        var dispatcher = new DashboardDispatcher(fixture.Store, new(), new(), new DiskHistoryClock(now));
        using var reply = JsonDocument.Parse(await dispatcher.DispatchAsync(ViewProtocol.Request("overview", new { }), default));
        var overview = reply.RootElement.GetProperty("data").Deserialize<DashboardSnapshot>()!;
        var product = Assert.IsType<ViewProductServiceStates>(overview.ProductServiceStates);
        Assert.Equal(state, product.Evidence.Status);
        Assert.Equal(reason, product.Evidence.Reason);
        Assert.Equal(expectedService, product.Service);
        Assert.Null(product.Helper);
        DateTimeOffset? expectedAt = scenario == "future" ? null : scenario == "later_failure" ? now : at;
        Assert.Equal(expectedAt, product.Evidence.AtUtc);
        Assert.Equal(0, fixture.Helper.Calls);
    }

    private static ProcessServiceTelemetry ProductServiceSample(DateTimeOffset at, IReadOnlyList<ServiceTelemetry> rows) =>
        new([], rows, [])
        {
            ServiceCoverage = new(ServiceStateCoverage.ServiceControllerSource, at, true, false, null, null, rows.Count, null)
        };

    [Fact]
    public void Overview_product_service_states_are_omitted_at_the_frame_cap_without_changing_the_other_fields()
    {
        var now = DateTimeOffset.Parse("2026-12-13T16:30:00Z");
        var legacy = new DashboardSnapshot(now, "Confirmation", true, true, null, null, null, [], [], [], null,
            [], [new("component", "x", false)], [], [])
        {
            KillSwitch = true,
            PhysicalMemory = new(4096, 2048, now),
            NetworkChecks = new(now, false, []),
            DiskHealth = [new("device", "healthy", null)]
        };
        const int cap = HelperProtocol.MaximumFrameBytes;
        var available = cap - Assert.IsType<byte[]>(AdminProtocol.TryReply(true, "overview", legacy)).Length;
        legacy = legacy with { Health = [new("component", new string('p', available + 1), false)] };
        var legacyBytes = Assert.IsType<byte[]>(AdminProtocol.TryReply(true, "overview", legacy));
        Assert.Equal(cap, legacyBytes.Length);
        var extended = legacy with
        {
            ProductServiceStates = new(new(ServiceStateCoverage.ServiceControllerSource, now, "available", null),
                HostServiceStatus.Running, HostServiceStatus.Stopped)
        };
        Assert.Null(AdminProtocol.TryReply(true, "overview", extended));

        var method = typeof(DashboardDispatcher).GetMethod("ReplyOverview", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.Equal(legacyBytes, Assert.IsType<byte[]>(method.Invoke(null, [extended])));
    }

    [Fact]
    public async Task Overview_exposes_physical_memory_only_from_the_matching_valid_cpu_memory_sample()
    {
        await using var f=await OperatingModeTests.Fixture.Create();
        var at=DateTimeOffset.UtcNow;
        await f.Store.SaveMetricSampleAsync(new(Guid.NewGuid(),"memory.used.percent","host",at,0),default);
        await Seed(f.Store,"cpu-memory",new CpuMemoryTelemetry(null,16_384,16_384,null,null,[],[]),at);
        var dispatcher=new DashboardDispatcher(f.Store,new(),new(),new DiskHistoryClock(at));
        using(var matching=JsonDocument.Parse(await dispatcher.DispatchAsync(ViewProtocol.Request("overview",new{}),default)))
        {
            var data=matching.RootElement.GetProperty("data");
            var capacity=data.GetProperty("PhysicalMemory");
            Assert.Equal(16_384,capacity.GetProperty("TotalBytes").GetInt64());
            Assert.Equal(16_384,capacity.GetProperty("AvailableBytes").GetInt64());
            Assert.Equal(at,capacity.GetProperty("AtUtc").GetDateTimeOffset());
        }

        await using var staleFixture=await OperatingModeTests.Fixture.Create();
        await staleFixture.Store.SaveMetricSampleAsync(new(Guid.NewGuid(),"memory.used.percent","host",at,0),default);
        await Seed(staleFixture.Store,"cpu-memory",new CpuMemoryTelemetry(null,16_384,0,null,null,[],[]),at.AddMinutes(-4));
        var staleDispatcher=new DashboardDispatcher(staleFixture.Store,new(),new(),new DiskHistoryClock(at));
        using(var stale=JsonDocument.Parse(await staleDispatcher.DispatchAsync(ViewProtocol.Request("overview",new{}),default)))
            Assert.False(stale.RootElement.GetProperty("data").TryGetProperty("PhysicalMemory",out _));

        await using var invalidFixture=await OperatingModeTests.Fixture.Create();
        await invalidFixture.Store.SaveMetricSampleAsync(new(Guid.NewGuid(),"memory.used.percent","host",at,0),default);
        await Seed(invalidFixture.Store,"cpu-memory",new CpuMemoryTelemetry(null,16_384,16_385,null,null,[],[]),at);
        var invalidDispatcher=new DashboardDispatcher(invalidFixture.Store,new(),new(),new DiskHistoryClock(at));
        using var invalid=JsonDocument.Parse(await invalidDispatcher.DispatchAsync(ViewProtocol.Request("overview",new{}),default));
        Assert.False(invalid.RootElement.GetProperty("data").TryGetProperty("PhysicalMemory",out _));
    }

    [Fact]
    public void Overview_frame_fallback_drops_only_the_new_optional_memory_extension_first()
    {
        var now=DateTimeOffset.UtcNow;
        var state=new ViewDataState("cpu-memory",now,"available",null);
        DashboardSnapshot Make(string padding, bool includePhysical) => new(now,"Shadow",true,false,
            new(now,0),new(now,100),null,[],[],[],null,[],
            Enumerable.Range(0,16).Select(index=>new ViewHealth("synthetic",index==0?padding:"x",false)).ToArray(),[],[])
        {
            DataState=new ViewOverviewData(state,state,state,state,state,state,state),
            PhysicalMemory=includePhysical?new(1_048_576,0,now):null,
            DiskHealth=[new("device","healthy",null)],
            DiskHealthState=state
        };

        const int cap=HelperProtocol.MaximumFrameBytes;
        var emptyPadding=Make("x",false);
        var emptyLegacyBytes=Assert.IsType<byte[]>(AdminProtocol.TryReply(true,"overview",emptyPadding));
        var paddingLength=cap-emptyLegacyBytes.Length;
        Assert.True(paddingLength>0);
        var legacy=Make(new string('p',paddingLength+1),false);
        var legacyBytes=Assert.IsType<byte[]>(AdminProtocol.TryReply(true,"overview",legacy));
        Assert.Equal(cap,legacyBytes.Length);
        var extended=legacy with { PhysicalMemory=new(1_048_576,0,now) };
        var extendedLength=JsonSerializer.SerializeToUtf8Bytes(new{version=1,ok=true,code="overview",data=extended}).Length;
        Assert.True(extendedLength>cap);
        Assert.Null(AdminProtocol.TryReply(true,"overview",extended));
        var method=typeof(DashboardDispatcher).GetMethod("ReplyOverview",BindingFlags.NonPublic|BindingFlags.Static)!;
        var bytes=Assert.IsType<byte[]>(method.Invoke(null,[extended]));
        Assert.Equal(legacyBytes,bytes);
        Assert.InRange(bytes.Length,1,cap);
        using var reply=JsonDocument.Parse(bytes);
        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        var data=reply.RootElement.GetProperty("data");
        Assert.False(data.TryGetProperty("PhysicalMemory",out _));
        Assert.True(data.TryGetProperty("DiskHealth",out _));
    }

    [Fact]
    public async Task Process_ranks_are_independent_and_do_not_treat_legacy_cpu_as_verified()
    {
        await using var fixture=await OperatingModeTests.Fixture.Create();
        var now=DateTimeOffset.UtcNow;
        var start=now.AddHours(-1);
        var rows=Enumerable.Range(1,12)
            .Select(pid=>new ProcessTelemetry(pid,"HighRam",null,null,10_000+pid,start){CpuIdentityVerified=true})
            .Append(new(42,"Busy",null,90,1,start){CpuIdentityVerified=true})
            .Append(new(43,"NoRam",null,20,null,start){CpuIdentityVerified=true})
            .Append(new(44,"Zero",null,0,2,start){CpuIdentityVerified=true})
            .Append(new(45,"Legacy",null,100,3,start))
            .Append(new(46,"Unknown",null,100,4,null){CpuIdentityVerified=true})
            .ToArray();
        await Seed(fixture.Store,"process-services",new ProcessServiceTelemetry(rows,[],[
            new("Spooler",HostServiceStatus.Running,HostServiceStatus.Stopped,now.AddSeconds(-5))
        ]),now);
        var bytes=await new DashboardDispatcher(fixture.Store,new(),new(),TimeProvider.System)
            .DispatchAsync(ViewProtocol.Request("overview",new{}),default);
        Assert.InRange(bytes.Length,1,16_384);
        using var reply=JsonDocument.Parse(bytes);
        var overview=reply.RootElement.GetProperty("data").Deserialize<DashboardSnapshot>()!;
        Assert.Equal(10,overview.Processes.Count);
        Assert.DoesNotContain(overview.Processes,row=>row.Pid==42);
        Assert.False(reply.RootElement.GetProperty("data").TryGetProperty("ProcessLoad",out _));
        using var rankings=JsonDocument.Parse(await new DashboardDispatcher(fixture.Store,new(),new(),TimeProvider.System)
            .DispatchAsync(ViewProtocol.Request("process-load",new{}),default));
        var load=Assert.IsType<ViewProcessLoad>(rankings.RootElement.GetProperty("data").Deserialize<ViewProcessLoad>());
        Assert.Equal(10,load.TopRam.Count);
        Assert.Equal(new[]{42,43,44},load.TopCpu.Select(row=>row.Pid));
        Assert.Equal(0d,load.TopCpu[2].CpuPercent);
        Assert.Null(load.TopCpu[1].MemoryBytes);
        Assert.Equal(start.UtcTicks,load.TopCpu[0].StartTimeUtcTicks);
        Assert.Equal(rows.Length,load.Sampled);
        Assert.Equal(3,load.CpuMeasured);
        Assert.Equal(rows.Length-1,load.RamMeasured);
        Assert.Equal("partial",load.CpuState.Status);
        Assert.Equal(now,load.CpuState.AtUtc);
        Assert.Single(load.ServiceChanges);
        Assert.Equal("Spooler",load.ServiceChanges[0].ServiceName);
        Assert.Equal("Running",load.ServiceChanges[0].PreviousState);
        Assert.Equal("Stopped",load.ServiceChanges[0].CurrentState);
        Assert.Equal("available",load.ServiceChangeData!.Status);
    }

    [Fact]
    public async Task Process_load_suppresses_stale_service_changes_but_preserves_their_state()
    {
        await using var fixture=await OperatingModeTests.Fixture.Create();
        var sampledAt=DateTimeOffset.UtcNow.AddMinutes(-4);
        await Seed(fixture.Store,"process-services",new ProcessServiceTelemetry([],[],[
            new("Spooler",HostServiceStatus.Running,HostServiceStatus.Stopped,sampledAt.AddSeconds(-1))
        ]),sampledAt);
        using var reply=JsonDocument.Parse(await new DashboardDispatcher(fixture.Store,new(),new(),TimeProvider.System)
            .DispatchAsync(ViewProtocol.Request("process-load",new{}),default));
        var load=reply.RootElement.GetProperty("data").Deserialize<ViewProcessLoad>()!;
        Assert.Empty(load.ServiceChanges);
        Assert.Equal("stale",load.ServiceChangeData!.Status);
        Assert.Equal("sample_expired",load.ServiceChangeData.Reason);
    }

    [Fact]
    public async Task Process_load_marks_valid_service_change_truncation_as_incomplete_not_invalid()
    {
        await using var fixture=await OperatingModeTests.Fixture.Create();
        var sampledAt=DateTimeOffset.UtcNow;
        var changes=Enumerable.Range(1,33)
            .Select(index=>new ServiceStateChange(
                $"Service{index}",
                HostServiceStatus.Running,
                HostServiceStatus.Stopped,
                sampledAt.AddSeconds(-index)))
            .ToArray();
        await Seed(fixture.Store,"process-services",new ProcessServiceTelemetry([],[],changes),sampledAt);

        using var reply=JsonDocument.Parse(await new DashboardDispatcher(fixture.Store,new(),new(),TimeProvider.System)
            .DispatchAsync(ViewProtocol.Request("process-load",new{}),default));
        var load=reply.RootElement.GetProperty("data").Deserialize<ViewProcessLoad>()!;

        Assert.Equal(32,load.ServiceChanges.Count);
        Assert.Equal("partial",load.ServiceChangeData!.Status);
        Assert.Equal("incomplete_sample",load.ServiceChangeData.Reason);
    }

    [Fact]
    public async Task Process_load_marks_all_invalid_service_changes_as_invalid()
    {
        await using var fixture=await OperatingModeTests.Fixture.Create();
        var sampledAt=DateTimeOffset.UtcNow;
        await Seed(fixture.Store,"process-services",new ProcessServiceTelemetry([],[],[
            new("",HostServiceStatus.Running,HostServiceStatus.Stopped,sampledAt),
            new("Future",HostServiceStatus.Running,HostServiceStatus.Stopped,sampledAt.AddHours(1))
        ]),sampledAt);

        using var reply=JsonDocument.Parse(await new DashboardDispatcher(fixture.Store,new(),new(),TimeProvider.System)
            .DispatchAsync(ViewProtocol.Request("process-load",new{}),default));
        var load=reply.RootElement.GetProperty("data").Deserialize<ViewProcessLoad>()!;

        Assert.Empty(load.ServiceChanges);
        Assert.Equal("unavailable",load.ServiceChangeData!.Status);
        Assert.Equal("invalid_sample",load.ServiceChangeData.Reason);
    }

    [Fact]
    public async Task Process_load_preserves_invalid_service_change_evidence_with_valid_rows()
    {
        await using var fixture=await OperatingModeTests.Fixture.Create();
        var sampledAt=DateTimeOffset.UtcNow;
        await Seed(fixture.Store,"process-services",new ProcessServiceTelemetry([],[],[
            new("Spooler",HostServiceStatus.Running,HostServiceStatus.Stopped,sampledAt),
            new("",HostServiceStatus.Running,HostServiceStatus.Stopped,sampledAt),
            new("Future",HostServiceStatus.Running,HostServiceStatus.Stopped,sampledAt.AddHours(1))
        ]),sampledAt);

        using var reply=JsonDocument.Parse(await new DashboardDispatcher(fixture.Store,new(),new(),TimeProvider.System)
            .DispatchAsync(ViewProtocol.Request("process-load",new{}),default));
        var load=reply.RootElement.GetProperty("data").Deserialize<ViewProcessLoad>()!;

        Assert.Single(load.ServiceChanges);
        Assert.Equal("partial",load.ServiceChangeData!.Status);
        Assert.Equal("invalid_sample",load.ServiceChangeData.Reason);
    }

    [Fact]
    public async Task Process_load_marks_missing_service_changes_as_invalid_without_losing_process_rankings()
    {
        await using var fixture=await OperatingModeTests.Fixture.Create();
        var sampledAt=DateTimeOffset.UtcNow;
        await Seed(fixture.Store,"process-services",new ProcessServiceTelemetry([
            new(42,"Busy",null,null,1_000,sampledAt){CpuIdentityVerified=true}
        ],[],null!),sampledAt);

        using var reply=JsonDocument.Parse(await new DashboardDispatcher(fixture.Store,new(),new(),TimeProvider.System)
            .DispatchAsync(ViewProtocol.Request("process-load",new{}),default));
        var load=reply.RootElement.GetProperty("data").Deserialize<ViewProcessLoad>()!;

        Assert.Equal(42,Assert.Single(load.TopRam).Pid);
        Assert.Empty(load.ServiceChanges);
        Assert.Equal("unavailable",load.ServiceChangeData!.Status);
        Assert.Equal("invalid_sample",load.ServiceChangeData.Reason);
    }

    [Fact]
    public async Task History_uses_fixed_series_and_24hour_15minute_buckets()
    {
        await using var f=await OperatingModeTests.Fixture.Create();var now=DateTimeOffset.UtcNow;
        for(var i=0;i<200;i++)await f.Store.SaveMetricSampleAsync(new(Guid.NewGuid(),"cpu.usage.percent","host",now.AddMinutes(-i),i%100),default);
        await f.Store.SaveMetricSampleAsync(new(Guid.NewGuid(),"cpu.usage.percent","host",now.AddDays(-2),99),default);
        using var reply=JsonDocument.Parse(await new DashboardDispatcher(f.Store,new(),new(),TimeProvider.System).DispatchAsync(ViewProtocol.Request("history",new{metric="cpu"}),default));
        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        var points=reply.RootElement.GetProperty("data").Deserialize<ViewMetric[]>()!;
        Assert.InRange(points.Length,10,97);Assert.All(points,p=>Assert.InRange(p.Value,0,100));
        Assert.All(points,p=>Assert.True(p.AtUtc>=now.AddHours(-24)));
    }

    [Fact]
    public async Task Disk_history_preserves_zero_and_gaps_without_reusing_history_as_current()
    {
        await using var fixture=await OperatingModeTests.Fixture.Create();
        var now=new DateTimeOffset(2026,11,21,12,0,0,TimeSpan.Zero);
        const string read="disk.read.bytes_per_second";
        const string write="disk.write.bytes_per_second";
        await fixture.Store.SaveMetricSampleAsync(new(Guid.NewGuid(),read,"host",now.AddHours(-24),0),default);
        var lastRead=now.AddHours(-23.5);
        var lastWrite=now.AddHours(-23).AddSeconds(37);
        await fixture.Store.SaveMetricSampleAsync(new(Guid.NewGuid(),read,"host",lastRead,2_000),default);
        await fixture.Store.SaveMetricSampleAsync(new(Guid.NewGuid(),read,"host",now.AddMinutes(-2),-1),default);
        await fixture.Store.SaveMetricSampleAsync(new(Guid.NewGuid(),read,"host",now.AddSeconds(1),3_000),default);
        await fixture.Store.SaveMetricSampleAsync(new(Guid.NewGuid(),write,"host",now.AddHours(-24).AddSeconds(-1),99),default);
        await fixture.Store.SaveMetricSampleAsync(new(Guid.NewGuid(),write,"host",lastWrite,0),default);
        await fixture.Store.SaveMetricSampleAsync(new(Guid.NewGuid(),write,"device",now,97),default);
        await Seed(fixture.Store,"disk",new DiskTelemetry([],new(false,null,null,null,"disk_io_query_unavailable"),[]),now);
        var dispatcher=new DashboardDispatcher(fixture.Store,new(),new(),new DiskHistoryClock(now));
        var bytes=await dispatcher.DispatchAsync(ViewProtocol.Request("disk-history",new{group="throughput"}),default);
        Assert.InRange(bytes.Length,1,16_384);
        using var reply=JsonDocument.Parse(bytes);
        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        var history=reply.RootElement.GetProperty("data").Deserialize<ViewDiskHistory>()!;
        var series=history.Series[0];
        Assert.Equal(96,series.Values.Count);
        Assert.Equal(0d,series.Values[0]);
        Assert.Null(series.Values[1]);
        Assert.Equal(2_000d,series.Values[2]);
        Assert.Equal("partial",series.Coverage);
        Assert.Null(series.Current);
        Assert.Equal("unavailable",series.CurrentState.Status);
        Assert.Equal(now,series.CurrentState.AtUtc);
        Assert.Equal("disk_io_query_unavailable",series.CurrentState.Reason);
        Assert.Equal(lastRead,series.LatestValidSampleAtUtc);
        Assert.Null(series.Values[^1]);
        var writeSeries=history.Series[1];
        Assert.Equal(lastWrite,writeSeries.LatestValidSampleAtUtc);
        Assert.Equal(0d,writeSeries.Values[4]);
        Assert.Throws<InvalidDataException>(()=>ViewProtocol.Request("disk-history",new{group="cpu"}));
        Assert.Throws<InvalidDataException>(()=>ViewProtocol.Request("disk-history",new{group="latency",scope="device"}));
    }

    [Fact]
    public async Task Populated_disk_history_stays_bounded_and_current_zero_is_independent_of_coverage()
    {
        await using var fixture=await OperatingModeTests.Fixture.Create();
        var now=new DateTimeOffset(2026,11,21,12,0,0,TimeSpan.Zero);
        foreach(var metric in new[]{"disk.read.bytes_per_second","disk.write.bytes_per_second"})
            for(var bucket=0;bucket<96;bucket++)
                await fixture.Store.SaveMetricSampleAsync(new(Guid.NewGuid(),metric,"host",
                    now.AddHours(-24).AddMinutes(bucket*15),double.MaxValue),default);
        await Seed(fixture.Store,"disk",new DiskTelemetry([],new(true,0,null,0,"some_disk_io_counters_unavailable"),[]),now);
        var dispatcher=new DashboardDispatcher(fixture.Store,new(),new(),new DiskHistoryClock(now));
        var bytes=await dispatcher.DispatchAsync(ViewProtocol.Request("disk-history",new{group="throughput"}),default);
        Assert.InRange(bytes.Length,1,16_384);
        using var reply=JsonDocument.Parse(bytes);
        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        var history=reply.RootElement.GetProperty("data").Deserialize<ViewDiskHistory>()!;
        Assert.All(history.Series,row=>
        {
            Assert.Equal("available",row.Coverage);
            Assert.Equal(96,row.Values.Count);
            Assert.All(row.Values,value=>Assert.Equal(double.MaxValue,value));
        });
        Assert.Equal(0d,history.Series[0].Current!.Value);
        Assert.Equal("available",history.Series[0].CurrentState.Status);
        Assert.Null(history.Series[1].Current);
        using var latency=JsonDocument.Parse(await dispatcher.DispatchAsync(ViewProtocol.Request("disk-history",new{group="latency"}),default));
        var latencyRow=Assert.Single(latency.RootElement.GetProperty("data").Deserialize<ViewDiskHistory>()!.Series);
        Assert.Equal("ms",latencyRow.Unit);
        Assert.Equal(0d,latencyRow.Current!.Value);
        Assert.Equal("unknown",latencyRow.Coverage);
        Assert.Null(latencyRow.LatestValidSampleAtUtc);
        Assert.False(latency.RootElement.GetProperty("data").GetProperty("Series")[0]
            .TryGetProperty("LatestValidSampleAtUtc",out _));
    }

    [Theory]
    [InlineData(19_999,false)]
    [InlineData(20_000,true)]
    public async Task Disk_history_preserves_latest_latency_only_for_uncapped_history(int count,bool capped)
    {
        await using var fixture=await OperatingModeTests.Fixture.Create();
        var now=new DateTimeOffset(2026,11,21,12,0,0,TimeSpan.Zero);
        var lastLatency=now.AddMinutes(-10).AddSeconds(29);
        await Seed(fixture.Store,"disk",new DiskTelemetry([],new(true,4,5,6,null),[]),lastLatency);
        var store=DispatchProxy.Create<IHostAgentStore,DiskHistoryCapacityStoreProxy>();
        var proxy=(DiskHistoryCapacityStoreProxy)(object)store;
        proxy.Inner=fixture.Store;
        proxy.Rows=Enumerable.Repeat(new MetricSample(Guid.NewGuid(),"disk.latency.milliseconds","host",
            lastLatency,0),count).ToArray();

        var dispatcher=new DashboardDispatcher(store,new(),new(),new DiskHistoryClock(now));
        using var reply=JsonDocument.Parse(await dispatcher.DispatchAsync(
            ViewProtocol.Request("disk-history",new{group="latency"}),default));
        var row=Assert.Single(reply.RootElement.GetProperty("data").Deserialize<ViewDiskHistory>()!.Series);

        Assert.Equal(capped?"unavailable":"partial",row.Coverage);
        Assert.Equal(capped?"history_capacity":"incomplete_sample",row.CoverageReason);
        Assert.Equal(capped?(DateTimeOffset?)null:lastLatency,row.LatestValidSampleAtUtc);
        Assert.Equal(capped?(double?)null:0d,row.Values[^1]);
        Assert.Null(row.Current);
        Assert.Equal("stale",row.CurrentState.Status);
    }

    public class DiskHistoryCapacityStoreProxy : DispatchProxy
    {
        public IHostAgentStore Inner { get; set; } = null!;
        public IReadOnlyList<MetricSample> Rows { get; set; } = [];

        protected override object? Invoke(MethodInfo? targetMethod,object?[]? args)
        {
            if(targetMethod!.Name!=nameof(IHostAgentStore.ReadMetricSeriesAsync))
                return targetMethod.Invoke(Inner,args);

            Assert.Equal("disk.latency.milliseconds",args![0]);
            Assert.Equal("host",args[1]);
            Assert.Equal(20_000,args[4]);
            return ValueTask.FromResult(Rows);
        }
    }

    private sealed class DiskHistoryClock(DateTimeOffset now):TimeProvider
    {
        public override DateTimeOffset GetUtcNow()=>now;
    }

    [Fact]
    public async Task Incident_export_exposes_numeric_evidence_and_codes_without_arbitrary_text_or_xml()
    {
        await using var f=await OperatingModeTests.Fixture.Create();
        var saved=Assert.Single(await f.Store.ReadIncidentHeadsAsync(default));
        await f.Store.SaveIncidentBundleAsync(saved with{LatestDiagnosis=saved.LatestDiagnosis with{
            ProbableRootCause=new("service_crash","synthetic-private-token","C:\\private"),
            Evidence=[new("id","eventlog.bugcheck","<xml>synthetic-private-token</xml>",10,DateTimeOffset.UtcNow)]}},default);
        using var reply=JsonDocument.Parse(await new DashboardDispatcher(f.Store,new(),new(),TimeProvider.System).DispatchAsync(ViewProtocol.Request("incident",new{incidentId=saved.IncidentId}),default));
        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        Assert.DoesNotContain("synthetic-private",reply.RootElement.GetRawText());Assert.DoesNotContain("private",reply.RootElement.GetRawText());
        Assert.Equal(90,reply.RootElement.GetProperty("data").GetProperty("Incident").GetProperty("Confidence").GetInt32());
        Assert.Equal(10,reply.RootElement.GetProperty("data").GetProperty("Evidence")[0].GetProperty("Value").GetInt32());
    }

    [Fact]
    public async Task Incident_detail_links_each_same_code_WER_record_only_to_its_exact_stored_event()
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        var saved = Assert.Single(await fixture.Store.ReadIncidentHeadsAsync(default));
        var now = DateTimeOffset.UtcNow;
        var firstAt = now.AddMinutes(-11);
        var secondAt = now.AddMinutes(-4);
        var first = new EventLogEntryMetadata("System", "Microsoft-Windows-WER-SystemErrorReporting", 4201, 1001,
            "Error", firstAt, "private-machine")
        {
            BugCheckCode = 0xA,
            CrashDumpFileName = "101226-1200-01.dmp",
            EventFingerprint = "fingerprint-at-diagnosis"
        };
        var second = first with { RecordId = 4202, OccurredAtUtc = secondAt, CrashDumpFileName = null };
        var storedFirst = first with { EventFingerprint = "fingerprint-at-readback" };
        var firstEvidence = new DiagnosticEvidence("wer-first", "eventlog.bugcheck", "Windows recorded bugcheck 0xA.",
            0xA, firstAt) { WerEvent = WerEventEvidenceReference.From(first) };
        var secondEvidence = new DiagnosticEvidence("wer-second", "eventlog.bugcheck", "Windows recorded bugcheck 0xA.",
            0xA, secondAt) { WerEvent = WerEventEvidenceReference.From(second) };
        var diagnosis = saved.LatestDiagnosis with
        {
            DiagnosisId = Guid.NewGuid().ToString("N"),
            ObservedAtUtc = now,
            ProbableRootCause = new("windows_bugcheck", "Windows recorded a crash report.", null),
            Evidence = [firstEvidence, secondEvidence]
        };
        var snapshot = new IncidentSnapshot(Guid.NewGuid().ToString("N"), saved.IncidentId, now,
            null, null, null, null, null, new EventLogTelemetry(now, [storedFirst, second], []), [], [firstEvidence, secondEvidence]);
        var laterSnapshot = new IncidentSnapshot(Guid.NewGuid().ToString("N"), saved.IncidentId, now.AddMinutes(1),
            null, null, null, null, null, new EventLogTelemetry(now.AddMinutes(1), [], []), [], [firstEvidence, secondEvidence]);
        await fixture.Store.SaveIncidentBundleAsync(saved with
        {
            UpdatedAtUtc = now,
            LatestDiagnosis = diagnosis,
            Snapshots = [snapshot, laterSnapshot]
        }, default);

        var dispatcher = new DashboardDispatcher(fixture.Store, new(), new(), TimeProvider.System);
        using var reply = JsonDocument.Parse(await dispatcher.DispatchAsync(
            ViewProtocol.Request("incident", new { incidentId = saved.IncidentId }), default));

        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        var evidence = reply.RootElement.GetProperty("data").GetProperty("Evidence").EnumerateArray().ToArray();
        Assert.Equal(2, evidence.Length);
        var links = evidence.Select(item => item.GetProperty("WerEvent")).ToArray();
        Assert.Equal(new long[] { 4201, 4202 }, links.Select(item => item.GetProperty("RecordId").GetInt64()).ToArray());
        Assert.All(links, item =>
        {
            Assert.Equal(1001, item.GetProperty("EventId").GetInt32());
            Assert.Equal("System", item.GetProperty("LogName").GetString());
            Assert.Equal("Microsoft-Windows-WER-SystemErrorReporting", item.GetProperty("Provider").GetString());
        });
        Assert.Equal(firstAt, links[0].GetProperty("AtUtc").GetDateTimeOffset());
        Assert.Equal(secondAt, links[1].GetProperty("AtUtc").GetDateTimeOffset());
        Assert.DoesNotContain("private-machine", reply.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(41, "Microsoft-Windows-Kernel-Power", "eventlog.unexpected-shutdown", "unexpected_shutdown_event")]
    [InlineData(18, "Microsoft-Windows-WHEA-Logger", "eventlog.whea", "whea_event_recorded")]
    public async Task Incident_detail_projects_saved_windows_event_reference_only_from_its_exact_snapshot(
        int eventId, string provider, string evidenceSource, string diagnosisCode)
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        var saved = Assert.Single(await fixture.Store.ReadIncidentHeadsAsync(default));
        var now = DateTimeOffset.UtcNow;
        var at = now.AddMinutes(-4);
        var entry = new EventLogEntryMetadata("System", provider, 7123, eventId,
            "Error", at, "private-machine");
        var reference = Assert.IsType<SavedWindowsEventReference>(SavedWindowsEventReference.From(entry));
        var evidence = new DiagnosticEvidence("saved-windows-event", evidenceSource,
            "Windows recorded a saved event.", null, at) { SavedWindowsEvent = reference };
        var diagnosis = saved.LatestDiagnosis with
        {
            DiagnosisId = Guid.NewGuid().ToString("N"),
            ObservedAtUtc = now,
            ProbableRootCause = new(diagnosisCode, "Windows recorded a saved event.", null),
            Evidence = [evidence]
        };
        var matching = new IncidentSnapshot(Guid.NewGuid().ToString("N"), saved.IncidentId, now,
            null, null, null, null, null, new EventLogTelemetry(now, [entry], []), [], [evidence]);
        var laterWithoutEvent = new IncidentSnapshot(Guid.NewGuid().ToString("N"), saved.IncidentId, now.AddMinutes(1),
            null, null, null, null, null, new EventLogTelemetry(now.AddMinutes(1), [], []), [], [evidence]);
        await fixture.Store.SaveIncidentBundleAsync(saved with
        {
            UpdatedAtUtc = now,
            LatestDiagnosis = diagnosis,
            Snapshots = [matching, laterWithoutEvent]
        }, default);

        var dispatcher = new DashboardDispatcher(fixture.Store, new(), new(), TimeProvider.System);
        using var reply = JsonDocument.Parse(await dispatcher.DispatchAsync(
            ViewProtocol.Request("incident", new { incidentId = saved.IncidentId }), default));

        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        var row = Assert.Single(reply.RootElement.GetProperty("data").GetProperty("Evidence").EnumerateArray());
        var projected = row.GetProperty("SavedWindowsEvent");
        Assert.Equal(eventId, projected.GetProperty("EventId").GetInt32());
        Assert.Equal(7123, projected.GetProperty("RecordId").GetInt64());
        Assert.Equal(at, projected.GetProperty("AtUtc").GetDateTimeOffset());
        Assert.Equal(provider, projected.GetProperty("Provider").GetString());
        Assert.Equal("System", projected.GetProperty("LogName").GetString());
        Assert.DoesNotContain("private-machine", reply.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("record")]
    [InlineData("machine")]
    [InlineData("log")]
    [InlineData("provider")]
    [InlineData("time")]
    [InlineData("event")]
    [InlineData("duplicate")]
    public async Task Incident_detail_omits_WER_link_for_mismatched_or_ambiguous_stored_identity(string variant)
    {
        await using var fixture = await OperatingModeTests.Fixture.Create();
        var saved = Assert.Single(await fixture.Store.ReadIncidentHeadsAsync(default));
        var now = DateTimeOffset.UtcNow;
        var at = now.AddMinutes(-2);
        var expected = new EventLogEntryMetadata("System", "Microsoft-Windows-WER-SystemErrorReporting", 6201, 1001,
            "Error", at, "synthetic-machine") { BugCheckCode = 0x1A };
        var mismatched = variant switch
        {
            "record" => expected with { RecordId = 6202 },
            "machine" => expected with { MachineName = "different-machine" },
            "log" => expected with { LogName = "Application" },
            "provider" => expected with { Provider = "Other-WER-Provider" },
            "time" => expected with { OccurredAtUtc = at.AddSeconds(1) },
            "event" => expected with { EventId = 1002 },
            _ => expected
        };
        IReadOnlyList<EventLogEntryMetadata> stored = variant == "duplicate"
            ? new[] { expected, expected }
            : new[] { mismatched };
        var evidence = new DiagnosticEvidence("wer-identity", "eventlog.bugcheck", "Windows recorded a bugcheck.",
            0x1A, at) { WerEvent = WerEventEvidenceReference.From(expected) };
        var diagnosis = saved.LatestDiagnosis with
        {
            DiagnosisId = Guid.NewGuid().ToString("N"),
            ObservedAtUtc = now,
            ProbableRootCause = new("windows_bugcheck", "Windows recorded a crash report.", null),
            Evidence = [evidence]
        };
        var snapshot = new IncidentSnapshot(Guid.NewGuid().ToString("N"), saved.IncidentId, now,
            null, null, null, null, null, new EventLogTelemetry(now, stored, []), [], [evidence]);
        await fixture.Store.SaveIncidentBundleAsync(saved with { UpdatedAtUtc = now, LatestDiagnosis = diagnosis, Snapshots = [snapshot] }, default);

        var dispatcher = new DashboardDispatcher(fixture.Store, new(), new(), TimeProvider.System);
        using var reply = JsonDocument.Parse(await dispatcher.DispatchAsync(
            ViewProtocol.Request("incident", new { incidentId = saved.IncidentId }), default));

        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        var row = Assert.Single(reply.RootElement.GetProperty("data").GetProperty("Evidence").EnumerateArray());
        Assert.Equal("eventlog", row.GetProperty("Source").GetString());
        Assert.False(row.TryGetProperty("WerEvent", out _));
    }

    [Fact]
    public async Task Incident_detail_projects_bounded_device_health_evidence_without_raw_instance_id()
    {
        await using var fixture=await OperatingModeTests.Fixture.Create();
        var saved=Assert.Single(await fixture.Store.ReadIncidentHeadsAsync(default));
        var structured=new DeviceHealthEvidenceDetail("partial","enumeration_limit",8,10,
            "Wi-Fi adapter\nPrimary",Guid.Parse("4d36e96f-e325-11ce-bfc1-08002be10318"),10,
            "pnp-0123456789abcdef0123456789abcdef","unhealthy","identified");
        var deviceIncident=saved with{LatestDiagnosis=saved.LatestDiagnosis with{
            ProbableRootCause=new("device_health_problem","Windows reports a device problem",null),
            Evidence=[new("device-evidence","device_health.pnp.finding","RAW-INSTANCE-SENTINEL",10,DateTimeOffset.UtcNow)
                { DeviceHealth=structured }]
        }};
        await fixture.Store.SaveIncidentBundleAsync(deviceIncident,default);

        using var reply=JsonDocument.Parse(await new DashboardDispatcher(fixture.Store,new(),new(),TimeProvider.System)
            .DispatchAsync(ViewProtocol.Request("incident",new{incidentId=saved.IncidentId}),default));
        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        var root=reply.RootElement.GetProperty("data");
        var evidence=Assert.Single(root.GetProperty("Evidence").EnumerateArray());
        Assert.Equal("device_health_finding",evidence.GetProperty("Source").GetString());
        var device=evidence.GetProperty("DeviceHealth");
        Assert.Equal("Wi-Fi adapter Primary",device.GetProperty("DeviceName").GetString());
        Assert.Equal("partial",device.GetProperty("CoverageStatus").GetString());
        Assert.Equal("pnp-0123456789abcdef0123456789abcdef",device.GetProperty("DeviceReference").GetString());
        Assert.DoesNotContain("RAW-INSTANCE-SENTINEL",reply.RootElement.GetRawText(),StringComparison.Ordinal);
        Assert.DoesNotContain("InstanceId",reply.RootElement.GetRawText(),StringComparison.Ordinal);
    }

    [Fact]
    public async Task Incident_detail_projects_only_the_validated_Defender_diagnostic_snapshot()
    {
        await using var fixture=await OperatingModeTests.Fixture.Create();
        var saved=Assert.Single(await fixture.Store.ReadIncidentHeadsAsync(default));
        var defender=new DefenderStatusEvidence(DefenderStatusEvidence.WindowsWmiSource,"partial",DateTimeOffset.UtcNow,
            "protection_not_enabled","active",true,false,true);
        var defenderIncident=saved with{LatestDiagnosis=saved.LatestDiagnosis with{
            ProbableRootCause=new("defender_protection_limited","Microsoft Defender reports real-time protection turned off.",null),
            Evidence=[new("defender-evidence","defender.protection","Microsoft Defender reports real-time protection turned off.",null,defender.ObservedAtUtc!.Value)
                { DefenderStatus=defender }]
        }};
        await fixture.Store.SaveIncidentBundleAsync(defenderIncident,default);

        using var reply=JsonDocument.Parse(await new DashboardDispatcher(fixture.Store,new(),new(),TimeProvider.System)
            .DispatchAsync(ViewProtocol.Request("incident",new{incidentId=saved.IncidentId}),default));

        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        var root=reply.RootElement.GetProperty("data");
        Assert.Equal("direct_observation",root.GetProperty("ConfidenceScope").GetString());
        var evidence=Assert.Single(root.GetProperty("Evidence").EnumerateArray());
        Assert.Equal("defender.protection",evidence.GetProperty("Source").GetString());
        var projected=evidence.GetProperty("DefenderStatus");
        Assert.Equal(DefenderStatusEvidence.WindowsWmiSource,projected.GetProperty("Source").GetString());
        Assert.Equal("partial",projected.GetProperty("State").GetString());
        Assert.Equal("protection_not_enabled",projected.GetProperty("Reason").GetString());
        Assert.False(projected.GetProperty("RealTimeProtectionEnabled").GetBoolean());
        Assert.True(projected.GetProperty("OnAccessProtectionEnabled").GetBoolean());
    }

    [Fact]
    public async Task Incident_detail_projects_only_the_validated_Secure_Boot_diagnostic_snapshot()
    {
        await using var fixture=await OperatingModeTests.Fixture.Create();
        var saved=Assert.Single(await fixture.Store.ReadIncidentHeadsAsync(default));
        var secureBoot=new SecureBootStatusEvidence(SecureBootStatusEvidence.RegistrySource,"available",
            DateTimeOffset.UtcNow,null,false,true);
        var invalidSecureBoot=secureBoot with { Source="unexpected-source", Enabled=true };
        var incident=saved with{LatestDiagnosis=saved.LatestDiagnosis with{
            ProbableRootCause=new("secure_boot_not_enabled","Secure Boot is supported but disabled.",null),
            Evidence=[
                new("secure-boot-evidence","secure_boot.status","Supported but disabled",null,secureBoot.ObservedAtUtc!.Value)
                    { SecureBootStatus=secureBoot },
                new("invalid-secure-boot-evidence","secure_boot.status","Invalid source",null,secureBoot.ObservedAtUtc.Value)
                    { SecureBootStatus=invalidSecureBoot }
            ]
        }};
        await fixture.Store.SaveIncidentBundleAsync(incident,default);

        using var reply=JsonDocument.Parse(await new DashboardDispatcher(fixture.Store,new(),new(),TimeProvider.System)
            .DispatchAsync(ViewProtocol.Request("incident",new{incidentId=saved.IncidentId}),default));

        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        var root=reply.RootElement.GetProperty("data");
        Assert.Equal("direct_observation",root.GetProperty("ConfidenceScope").GetString());
        var evidenceRows=root.GetProperty("Evidence").EnumerateArray().ToArray();
        Assert.Equal(2,evidenceRows.Length);
        var evidence=evidenceRows.Single(item=>item.TryGetProperty("SecureBootStatus",out _));
        Assert.Equal("secure_boot_status",evidence.GetProperty("Source").GetString());
        var projected=evidence.GetProperty("SecureBootStatus");
        Assert.Equal(SecureBootStatusEvidence.RegistrySource,projected.GetProperty("Source").GetString());
        Assert.Equal("available",projected.GetProperty("State").GetString());
        Assert.False(projected.GetProperty("Enabled").GetBoolean());
        Assert.True(projected.GetProperty("Capable").GetBoolean());
        var rejected=evidenceRows.Single(item=>!item.TryGetProperty("SecureBootStatus",out _));
        Assert.False(rejected.TryGetProperty("SecureBootStatus",out _));
    }

    [Fact]
    public async Task Incident_detail_projects_firewall_evidence_only_for_the_matching_validated_profile()
    {
        await using var fixture=await OperatingModeTests.Fixture.Create();
        var saved=Assert.Single(await fixture.Store.ReadIncidentHeadsAsync(default));
        var at=DateTimeOffset.UtcNow.AddMinutes(-1);
        var valid=new FirewallPostureEvidence(FirewallPostureEvidence.LocalSettingsSource,
            FirewallPostureEvidence.LocalSettingsScope,"partial","profile_read_incomplete",at,0x3,
            "private","available",null,false);
        var mismatched=valid with { Profile="domain" };
        var mismatchedTime=valid with { ObservedAtUtc=at.AddSeconds(-1) };
        var incident=saved with{LatestDiagnosis=saved.LatestDiagnosis with{
            ProbableRootCause=new("firewall_profile_disabled","Local firewall setting is off.","private"),
            Evidence=[
                new("firewall-evidence","firewall.profile.private","Firewall profile is locally off.",null,at)
                    { FirewallPosture=valid },
                new("mismatched-firewall-evidence","firewall.profile.private","Different profile.",null,at)
                    { FirewallPosture=mismatched },
                new("mismatched-firewall-time","firewall.profile.private","Different sample time.",null,at)
                    { FirewallPosture=mismatchedTime }
            ]
        }};
        await fixture.Store.SaveIncidentBundleAsync(incident,default);

        using var reply=JsonDocument.Parse(await new DashboardDispatcher(fixture.Store,new(),new(),TimeProvider.System)
            .DispatchAsync(ViewProtocol.Request("incident",new{incidentId=saved.IncidentId}),default));

        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        var root=reply.RootElement.GetProperty("data");
        Assert.Equal("direct_observation",root.GetProperty("ConfidenceScope").GetString());
        var rows=root.GetProperty("Evidence").EnumerateArray().ToArray();
        Assert.Equal(3,rows.Length);
        var projected=Assert.Single(rows,row=>row.TryGetProperty("FirewallPosture",out _));
        Assert.Equal("firewall.profile.private",projected.GetProperty("Source").GetString());
        var status=projected.GetProperty("FirewallPosture");
        Assert.Equal(FirewallPostureEvidence.LocalSettingsSource,status.GetProperty("Source").GetString());
        Assert.Equal("private",status.GetProperty("Profile").GetString());
        Assert.False(status.GetProperty("LocalEnabled").GetBoolean());
        Assert.Equal(2,rows.Count(row=>!row.TryGetProperty("FirewallPosture",out _)));
    }

    [Fact]
    public async Task Incident_detail_projects_only_a_fresh_bounded_process_cpu_contributor()
    {
        await using var fixture=await OperatingModeTests.Fixture.Create();
        var saved=Assert.Single(await fixture.Store.ReadIncidentHeadsAsync(default));
        var now=DateTimeOffset.UtcNow;
        var intervalFrom=now.AddMinutes(-2);
        var intervalThrough=now.AddMinutes(-1);
        var detail=new ProcessCpuContributorEvidenceDetail(
            ProcessCpuCoverage.WindowsProcessCpuSource,"available",42,"SyntheticWorker",
            now.AddHours(-2),31.4,intervalFrom,intervalThrough,now.AddMinutes(-1.5),now.AddSeconds(-20),50,48);
        var rejected=detail with { ProcessName="PrivateProcess", Source="unexpected-source" };
        var idle=detail with { ProcessName="IdleProcess", CpuUsagePercent=0 };
        var overlong=detail with
        {
            ProcessName="StaleProcess",
            CpuUsagePercent=20,
            CpuIntervalFromUtc=now.AddMinutes(-5),
            CpuIntervalThroughUtc=now.AddSeconds(-20)
        };
        var incident=saved with{LatestDiagnosis=saved.LatestDiagnosis with{
            ObservedAtUtc=now,
            ProbableRootCause=new("cpu_host_saturation","Sustained host CPU saturation",null),
            Evidence=[
                new("cpu-contributor","process.cpu.concurrent_contributor",
                    "A process measurement overlapped the host CPU window.",31.4,intervalThrough)
                    { ProcessCpuContributor=detail },
                new("rejected-cpu-contributor","process.cpu.concurrent_contributor",
                    "Invalid process detail must be omitted.",31.4,intervalThrough)
                    { ProcessCpuContributor=rejected },
                new("idle-cpu-contributor","process.cpu.concurrent_contributor",
                    "A zero CPU measurement is not a contributor.",0,intervalThrough)
                    { ProcessCpuContributor=idle },
                new("overlong-cpu-contributor","process.cpu.concurrent_contributor",
                    "An overlong CPU interval must be omitted.",20,overlong.CpuIntervalThroughUtc)
                    { ProcessCpuContributor=overlong }
            ]
        }};
        await fixture.Store.SaveIncidentBundleAsync(incident,default);

        using var reply=JsonDocument.Parse(await new DashboardDispatcher(fixture.Store,new(),new(),TimeProvider.System)
            .DispatchAsync(ViewProtocol.Request("incident",new{incidentId=saved.IncidentId}),default));

        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        var root=reply.RootElement.GetProperty("data");
        var rows=root.GetProperty("Evidence").EnumerateArray().ToArray();
        var projected=Assert.Single(rows,row=>row.TryGetProperty("ProcessCpuContributor",out _));
        var process=projected.GetProperty("ProcessCpuContributor");
        Assert.Equal(ProcessCpuCoverage.WindowsProcessCpuSource,process.GetProperty("Source").GetString());
        Assert.Equal(42,process.GetProperty("ProcessId").GetInt32());
        Assert.Equal("SyntheticWorker",process.GetProperty("ProcessName").GetString());
        Assert.Equal(31.4,process.GetProperty("CpuUsagePercent").GetDouble());
        Assert.Equal(intervalThrough,projected.GetProperty("AtUtc").GetDateTimeOffset());
        Assert.Equal(3,rows.Count(row=>!row.TryGetProperty("ProcessCpuContributor",out _)));
        Assert.DoesNotContain("PrivateProcess",reply.RootElement.GetRawText(),StringComparison.Ordinal);
        Assert.DoesNotContain("IdleProcess",reply.RootElement.GetRawText(),StringComparison.Ordinal);
        Assert.DoesNotContain("StaleProcess",reply.RootElement.GetRawText(),StringComparison.Ordinal);
    }

    [Fact]
    public async Task Incident_detail_keeps_contributor_fresh_at_diagnosis_and_omits_one_stale_at_diagnosis()
    {
        await using var fixture=await OperatingModeTests.Fixture.Create();
        var saved=Assert.Single(await fixture.Store.ReadIncidentHeadsAsync(default));
        var now=DateTimeOffset.UtcNow;
        var diagnosisAt=now.AddMinutes(-10);
        var intervalFrom=diagnosisAt.AddMinutes(-2);
        var intervalThrough=diagnosisAt.AddMinutes(-1);
        var freshAtDiagnosis=new ProcessCpuContributorEvidenceDetail(
            ProcessCpuCoverage.WindowsProcessCpuSource,"available",42,"FreshAtDiagnosis",
            diagnosisAt.AddHours(-2),31.4,intervalFrom,intervalThrough,
            diagnosisAt.AddMinutes(-1),diagnosisAt.AddSeconds(-30),50,48);
        var staleAtDiagnosis=freshAtDiagnosis with
        {
            ProcessId=43,
            ProcessName="StaleAtDiagnosis",
            CpuIntervalFromUtc=diagnosisAt.AddMinutes(-6),
            CpuIntervalThroughUtc=diagnosisAt.AddMinutes(-5),
            ProcessSnapshotStartedAtUtc=diagnosisAt.AddMinutes(-5.5),
            ProcessSnapshotCompletedAtUtc=diagnosisAt.AddMinutes(-4)
        };
        var incident=saved with{LatestDiagnosis=saved.LatestDiagnosis with{
            ObservedAtUtc=diagnosisAt,
            ProbableRootCause=new("cpu_host_saturation","Sustained host CPU saturation",null),
            Evidence=[
                new("fresh-historical-contributor","process.cpu.concurrent_contributor",
                    "This contributor was current when the diagnosis was created.",31.4,intervalThrough)
                    { ProcessCpuContributor=freshAtDiagnosis },
                new("stale-historical-contributor","process.cpu.concurrent_contributor",
                    "This contributor was already stale when the diagnosis was created.",31.4,staleAtDiagnosis.CpuIntervalThroughUtc)
                    { ProcessCpuContributor=staleAtDiagnosis }
            ]
        }};
        await fixture.Store.SaveIncidentBundleAsync(incident,default);

        using var reply=JsonDocument.Parse(await new DashboardDispatcher(fixture.Store,new(),new(),TimeProvider.System)
            .DispatchAsync(ViewProtocol.Request("incident",new{incidentId=saved.IncidentId}),default));

        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        var rows=reply.RootElement.GetProperty("data").GetProperty("Evidence").EnumerateArray().ToArray();
        var projected=Assert.Single(rows,row=>row.TryGetProperty("ProcessCpuContributor",out _));
        Assert.Equal("FreshAtDiagnosis",projected.GetProperty("ProcessCpuContributor")
            .GetProperty("ProcessName").GetString());
        Assert.DoesNotContain("StaleAtDiagnosis",reply.RootElement.GetRawText(),StringComparison.Ordinal);
    }

    [Fact]
    public async Task Service_incident_exposes_only_a_validated_affected_service_identifier()
    {
        await using var f=await OperatingModeTests.Fixture.Create();
        var saved=Assert.Single(await f.Store.ReadIncidentHeadsAsync(default));
        var serviceIncident=saved with{LatestDiagnosis=saved.LatestDiagnosis with{
            ProbableRootCause=new("service_stopped","A previously running service stopped unexpectedly","Spooler")}};
        await f.Store.SaveIncidentBundleAsync(serviceIncident,default);
        var dispatcher=new DashboardDispatcher(f.Store,new(),new(),TimeProvider.System);
        using(var overview=JsonDocument.Parse(await dispatcher.DispatchAsync(ViewProtocol.Request("overview",new{}),default)))
        {
            var item=overview.RootElement.GetProperty("data").GetProperty("Incidents")[0];
            Assert.Equal("Spooler",item.GetProperty("AffectedService").GetString());
        }

        using(var detail=JsonDocument.Parse(await dispatcher.DispatchAsync(
            ViewProtocol.Request("incident",new{incidentId=saved.IncidentId}),default)))
        {
            var item=detail.RootElement.GetProperty("data").GetProperty("Incident");
            Assert.Equal("Spooler",item.GetProperty("AffectedService").GetString());
        }

        await f.Store.SaveIncidentBundleAsync(serviceIncident with{LatestDiagnosis=serviceIncident.LatestDiagnosis with{
            ProbableRootCause=new("service_stopped","A previously running service stopped unexpectedly","C:\\Users\\private\\service.exe")}},default);
        using var redacted=JsonDocument.Parse(await dispatcher.DispatchAsync(
            ViewProtocol.Request("incident",new{incidentId=saved.IncidentId}),default));
        Assert.Equal(JsonValueKind.Null,redacted.RootElement.GetProperty("data").GetProperty("Incident").GetProperty("AffectedService").ValueKind);
        Assert.DoesNotContain("C:\\Users\\private",redacted.RootElement.GetRawText());

        await f.Store.SaveIncidentBundleAsync(serviceIncident with{LatestDiagnosis=serviceIncident.LatestDiagnosis with{
            ProbableRootCause=new("memory_pressure","Memory pressure was observed.","private-token")}},default);
        using var unrelated=JsonDocument.Parse(await dispatcher.DispatchAsync(
            ViewProtocol.Request("incident",new{incidentId=saved.IncidentId}),default));
        Assert.Equal(JsonValueKind.Null,unrelated.RootElement.GetProperty("data").GetProperty("Incident").GetProperty("AffectedService").ValueKind);
        Assert.DoesNotContain("private-token",unrelated.RootElement.GetRawText());
    }

    [Fact]
    public async Task Incident_detail_reevaluates_the_exact_service_condition_from_bounded_stored_sources_only()
    {
        await using var f = await OperatingModeTests.Fixture.Create();
        var saved = Assert.Single(await f.Store.ReadIncidentHeadsAsync(default));
        var now = DateTimeOffset.UtcNow;
        var incident = saved with
        {
            State = IncidentLifecycleState.Active,
            LatestDiagnosis = saved.LatestDiagnosis with
            {
                ObservedAtUtc = now.AddMinutes(-2),
                IncidentState = IncidentLifecycleState.Active,
                ProbableRootCause = new("service_stopped", "A previously running service stopped unexpectedly", "Spooler")
            }
        };
        await f.Store.SaveIncidentBundleAsync(incident, default);

        var actionCompletedAt = now.AddSeconds(-50);
        var readback = new ServiceRecoveryReadback(Guid.NewGuid(), HostAgent.Core.Models.Remediation.HelperOperation.StartService,
            incident.IncidentId, "Spooler", actionCompletedAt,
            now.AddSeconds(-45), true, true, ServiceRecoveryReadback.ServiceControllerSource);
        var beforeAt = now.AddSeconds(-60);
        var serviceAt = now.AddSeconds(-20);
        await Seed(f.Store, "process-services", new ProcessServiceTelemetry([], [
            new ServiceTelemetry("Spooler", "Print Spooler", HostServiceStatus.Running)
        ], [])
        {
            ServiceCoverage = new ServiceStateCoverage(ServiceStateCoverage.ServiceControllerSource, beforeAt,
                true, false, null, null, 1, null)
        }, beforeAt);
        await Seed(f.Store, "process-services", new ProcessServiceTelemetry([], [
            new ServiceTelemetry("Spooler", "Print Spooler", HostServiceStatus.Running)
        ], [])
        {
            ServiceCoverage = new ServiceStateCoverage(ServiceStateCoverage.ServiceControllerSource, serviceAt,
                true, true, beforeAt, serviceAt, 1, null)
        }, serviceAt);

        var eventAt = now.AddSeconds(-10);
        await Seed(f.Store, "event-log", new EventLogTelemetry(eventAt, [], [])
        {
            SystemServiceCoverage = new SystemServiceEventCoverage(SystemServiceEventCoverage.SystemSource,
                SystemServiceEventCoverage.Complete, now.AddHours(-24).AddSeconds(-10), eventAt, null)
        }, eventAt);

        var store = DispatchProxy.Create<IHostAgentStore, ServiceConditionHistoryStoreProxy>();
        var historyStore = (ServiceConditionHistoryStoreProxy)(object)store;
        historyStore.Inner = f.Store;
        var dispatcher = new DashboardDispatcher(store, new(), new(), TimeProvider.System);
        using var reply = JsonDocument.Parse(await dispatcher.DispatchAsync(
            ViewProtocol.Request("incident", new { incidentId = incident.IncidentId, serviceRecoveryReadback = readback }), default));

        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        var data = reply.RootElement.GetProperty("data");
        var verification = data.GetProperty("ServiceConditionVerification");
        Assert.Equal(ServiceConditionVerification.NotObserved, verification.GetProperty("State").GetString());
        Assert.Equal("condition_not_observed", verification.GetProperty("Reason").GetString());
        Assert.Equal("Spooler", verification.GetProperty("ServiceName").GetString());
        Assert.Equal("Active", data.GetProperty("Incident").GetProperty("State").GetString());
        Assert.Equal(20_000, historyStore.EventHistoryLimit);
    }

    [Fact]
    public async Task Incident_detail_includes_events_from_the_full_window_of_an_almost_stale_latest_sample()
    {
        await using var f = await OperatingModeTests.Fixture.Create();
        var saved = Assert.Single(await f.Store.ReadIncidentHeadsAsync(default));
        var now = DateTimeOffset.UtcNow;
        var incident = saved with
        {
            State = IncidentLifecycleState.Active,
            LatestDiagnosis = saved.LatestDiagnosis with
            {
                ObservedAtUtc = now.AddMinutes(-2),
                IncidentState = IncidentLifecycleState.Active,
                ProbableRootCause = new("service_stopped", "A previously running service stopped unexpectedly", "Spooler")
            }
        };
        await f.Store.SaveIncidentBundleAsync(incident, default);

        var actionCompletedAt = now.AddSeconds(-181);
        var readback = new ServiceRecoveryReadback(Guid.NewGuid(), HostAgent.Core.Models.Remediation.HelperOperation.StartService,
            incident.IncidentId, "Spooler", actionCompletedAt,
            actionCompletedAt.AddSeconds(5), true, true, ServiceRecoveryReadback.ServiceControllerSource);
        var beforeAt = actionCompletedAt.AddSeconds(-10);
        await Seed(f.Store, "process-services", ServiceSnapshot(beforeAt, beforeAt, continuous: false), beforeAt);
        var firstAfterActionAt = actionCompletedAt.AddSeconds(30);
        await Seed(f.Store, "process-services", ServiceSnapshot(firstAfterActionAt, beforeAt, continuous: true), firstAfterActionAt);
        var secondAfterActionAt = actionCompletedAt.AddSeconds(150);
        await Seed(f.Store, "process-services", ServiceSnapshot(secondAfterActionAt, firstAfterActionAt, continuous: true), secondAfterActionAt);
        var serviceAt = now.AddSeconds(-20);
        await Seed(f.Store, "process-services", ServiceSnapshot(serviceAt, secondAfterActionAt, continuous: true), serviceAt);

        var latestEventAt = now.AddSeconds(-179);
        var olderEventSampleAt = now.AddHours(-24).AddSeconds(-30);
        var olderCrash = new EventLogEntryMetadata("System", "Service Control Manager", 7034, 7034,
            "Error", olderEventSampleAt, "synthetic-host") { AffectedServiceName = "Spooler" };
        await Seed(f.Store, "event-log", new EventLogTelemetry(olderEventSampleAt, [olderCrash], [])
        {
            SystemServiceCoverage = new SystemServiceEventCoverage(SystemServiceEventCoverage.SystemSource,
                SystemServiceEventCoverage.Complete, olderEventSampleAt.AddHours(-24), olderEventSampleAt, null)
        }, olderEventSampleAt);
        await Seed(f.Store, "event-log", new EventLogTelemetry(latestEventAt, [], [])
        {
            SystemServiceCoverage = new SystemServiceEventCoverage(SystemServiceEventCoverage.SystemSource,
                SystemServiceEventCoverage.Complete, latestEventAt.AddHours(-24), latestEventAt, null)
        }, latestEventAt);

        var store = DispatchProxy.Create<IHostAgentStore, ServiceConditionHistoryStoreProxy>();
        var historyStore = (ServiceConditionHistoryStoreProxy)(object)store;
        historyStore.Inner = f.Store;
        var dispatcher = new DashboardDispatcher(store, new(), new(), new FixedNow(now));
        using var reply = JsonDocument.Parse(await dispatcher.DispatchAsync(
            ViewProtocol.Request("incident", new { incidentId = incident.IncidentId, serviceRecoveryReadback = readback }), default));

        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        var verification = reply.RootElement.GetProperty("data").GetProperty("ServiceConditionVerification");
        Assert.Equal(ServiceConditionVerification.Unverified, verification.GetProperty("State").GetString());
        Assert.Equal("historical_crash_evidence_present",
            verification.GetProperty("Reason").GetString());
        Assert.NotNull(historyStore.EventHistoryFromUtc);
        Assert.True(historyStore.EventHistoryFromUtc <= olderEventSampleAt);

        static ProcessServiceTelemetry ServiceSnapshot(DateTimeOffset sampledAt, DateTimeOffset from, bool continuous) =>
            new([], [new ServiceTelemetry("Spooler", "Print Spooler", HostServiceStatus.Running)], [])
            {
                ServiceCoverage = new ServiceStateCoverage(ServiceStateCoverage.ServiceControllerSource,
                    sampledAt, true, continuous, continuous ? from : null, continuous ? sampledAt : null, 1, null)
            };
    }

    public class ServiceConditionHistoryStoreProxy : DispatchProxy
    {
        public IHostAgentStore Inner { get; set; } = null!;
        public int EventHistoryLimit { get; private set; }
        public DateTimeOffset? EventHistoryFromUtc { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IHostAgentStore.ReadTelemetrySnapshotsAsync)
                && args is { Length: >= 4 }
                && args[0] is string collectorId
                && collectorId == "event-log"
                && args[3] is int limit
                && limit > 1)
            {
                EventHistoryLimit = limit;
                if (args[1] is DateTimeOffset fromUtc) EventHistoryFromUtc = fromUtc;
            }

            return targetMethod.Invoke(Inner, args);
        }
    }

    [Fact]
    public async Task Missing_or_old_metrics_are_not_returned_as_current_and_invalid_request_is_fixed()
    {
        await using var f=await OperatingModeTests.Fixture.Create();
        await f.Store.SaveMetricSampleAsync(new(Guid.NewGuid(),"cpu.usage.percent","host",DateTimeOffset.UtcNow.AddHours(-1),99),default);
        var dispatcher=new DashboardDispatcher(f.Store,new(),new(),TimeProvider.System);
        using var reply=JsonDocument.Parse(await dispatcher.DispatchAsync(ViewProtocol.Request("overview",new{}),default));
        Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(JsonValueKind.Null,reply.RootElement.GetProperty("data").GetProperty("Cpu").ValueKind);
        using var rejected=JsonDocument.Parse(await dispatcher.DispatchAsync("synthetic-private-invalid"u8.ToArray(),default));
        Assert.False(rejected.RootElement.GetProperty("ok").GetBoolean());Assert.Equal("view_request_rejected",rejected.RootElement.GetProperty("code").GetString());
    }
    private static async Task Seed<T>(IHostAgentStore store,string id,T value,DateTimeOffset at) where T:class
        =>_=await new TelemetryCollectionJob<T>(new SyntheticCollector<T>(id,value,at),store).CollectAndPersistAsync(default);
    private sealed class SyntheticCollector<T>(string id,T value,DateTimeOffset at):ITelemetryCollector<T> where T:class
    {
        public string CollectorId=>id;
        public ValueTask<CollectorResult<T>> CollectAsync(CancellationToken token)=>ValueTask.FromResult(CollectorResult<T>.Success(id,at,value));
    }
}
