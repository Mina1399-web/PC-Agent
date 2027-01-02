using HostAgent.Core.Contracts;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Collectors;
using HostAgent.Infrastructure.Security;
using HostAgent.Infrastructure.Dashboard;
using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Diagnosis;
using HostAgent.Core.Models.Telemetry;
using HostAgent.Core.Models.Incidents;
using HostAgent.Core.Models.Security;
using HostAgent.Core.Models.Inventory;
using HostAgent.Core.Orchestration;
using System.Text.Json;
using System.Text;
using System.Diagnostics;
namespace HostAgent.Service;

public sealed partial class DashboardDispatcher(IHostAgentStore store,ServiceConfiguration configuration,AgentRuntimeHealth health,
    TimeProvider clock,Action<DashboardDispatchDiagnostic>? reportDiagnostic=null, HardwareInventoryCache? hardwareInventory=null, DeviceHealthCache? deviceHealth=null,
    DefenderStatusCache? defenderStatus=null, FirewallPostureCache? firewallPosture=null,
    SecureBootStatusCache? secureBootStatus=null, TpmBitLockerStatusCache? tpmBitLockerStatus=null,
    GpuEngineStatusCache? gpuEngineStatus=null, INotificationHistoryReader? notificationHistory=null)
{
    // CollectionIntervalSeconds is configurable down to 5s. A 24-hour event window
    // plus the maximum 3-minute source age needs at most 17,317 snapshots; leave
    // bounded headroom so a full supported window is not mistaken for truncation.
    private const int ServiceConditionEventHistoryLimit = 20_000;
    // The accepted readback is at most 3 minutes old and service continuity starts
    // 2 minutes before completion, so this comfortably exceeds the 5-minute bound
    // even at the minimum 5-second collection interval.
    private const int ServiceConditionServiceHistoryLimit = 128;
    private const int NotificationDeliveryHistoryLimit = 8;
    private static readonly JsonSerializerOptions ServiceReadbackJsonOptions = new(JsonSerializerDefaults.Web);

    public async ValueTask<byte[]> DispatchAsync(byte[] payload,CancellationToken token)
    {
        try
        {
            var request=Timed("request_parse",()=>ViewProtocol.Parse(payload));var now=clock.GetUtcNow();
            switch(request.Command)
            {
                case "device-health":
                    return Reply("serialize_device_health", true, "device-health",
                        deviceHealth?.Read(now) ?? DeviceHealthCache.Missing(null, "unknown", "waiting_for_sample"));
                case "defender-status":
                    return Reply("serialize_defender_status", true, "defender-status",
                        defenderStatus?.Read(now) ?? new ViewDefenderStatus(WindowsDefenderStatusReader.Source,
                            "unavailable", null, "waiting_for_sample", null, null, null, null));
                case "firewall-posture":
                    return Reply("serialize_firewall_posture", true, "firewall-posture",
                        firewallPosture?.Read(now) ?? new ViewFirewallPosture(WindowsFirewallPostureReader.Source,
                            "local_settings", null, "unavailable", "waiting_for_sample", null, []));
                case "secure-boot-status":
                    return Reply("serialize_secure_boot_status", true, "secure-boot-status",
                        secureBootStatus?.Read(now) ?? new ViewSecureBootStatus(WindowsSecureBootStatusReader.Source,
                            "unavailable", null, "waiting_for_sample", null, null));
                case "tpm-bitlocker-status":
                    return Reply("serialize_tpm_bitlocker_status", true, "tpm-bitlocker-status",
                        tpmBitLockerStatus?.Read(now) ?? new ViewTpmBitLockerStatus(
                            new ViewTpmStatus(TpmStatusEvidence.WmiSource, "unavailable", null, "waiting_for_sample",
                                null, null, null, null),
                            new ViewBitLockerStatus(BitLockerStatusEvidence.WmiSource, "unavailable", null,
                                "waiting_for_sample", [])));
                case "gpu-engine-status":
                    return Reply("serialize_gpu_engine_status", true, "gpu-engine-status",
                        gpuEngineStatus?.Read(now) ?? new ViewGpuEngineStatus(
                            WindowsGpuEngineCounterReader.Source, "unavailable", null, "waiting_for_sample", []));
                case "hardware-inventory":
                    var category = request.Body.GetProperty("category").GetString()!;
                    var inventory = hardwareInventory?.Read(category, now)
                        ?? HardwareInventoryCache.Unavailable(category, null, "unavailable", "collector_unavailable");
                    return Timed("serialize_hardware_inventory", () => ReplyInventory(inventory));
                case "overview":
                    var cpu=await Timed("metric_cpu",()=>Metrics("cpu.usage.percent",now.AddMinutes(-6),now,128,token));
                    var memory=await Timed("metric_memory",()=>Metrics("memory.used.percent",now.AddMinutes(-6),now,128,token));
                    var uptime=await Timed("metric_uptime",()=>Metrics("system.uptime.seconds",now.AddMinutes(-3),now,1,token));
                    var cpuSource=await Timed("telemetry_cpu_memory",()=>Latest<CpuMemoryTelemetry>("cpu-memory",now,token));
                    var system=await Timed("telemetry_system",()=>Latest<SystemTelemetry>("system",now,token));
                    var disk=await Timed("telemetry_disk",()=>Latest<DiskTelemetry>("disk",now,token));
                    var process=await Timed("telemetry_process_services",()=>Latest<ProcessServiceTelemetry>("process-services",now,token));
                    var network=await Timed("telemetry_network",()=>Latest<NetworkTelemetry>("network",now,token));
                    var cpuPoint=CurrentMetric(cpuSource, cpuSource.Value?.CpuUsagePercent is >= 0 and <= 100
                        ? cpuSource.Value?.CpuUsagePercent : null, cpu, now,
                        cpuSource.Value?.CpuUsagePercent is not null || cpuSource.HasWarning("system_cpu_counter_invalid") ? "invalid_sample"
                            : cpuSource.HasWarning("system_cpu_counter_access_denied") ? "access_denied"
                            : cpuSource.HasWarning("cpu_baseline_not_ready") ? "waiting_for_sample" : "collector_unavailable",
                        "GetSystemTimes");
                    var memoryPoint=CurrentMetric(cpuSource, cpuSource.Value?.MemoryPressurePercent, memory, now,
                        cpuSource.HasWarning("global_memory_status_access_denied") ? "access_denied"
                            : cpuSource.HasWarning("global_memory_status_unavailable") ? "collector_unavailable" : "invalid_sample",
                        "GlobalMemoryStatusEx");
                    var uptimePoint=CurrentMetric(system, system.Value?.Uptime.TotalSeconds, uptime, now,
                        "invalid_sample", "system");
                    var volumes=(disk.Value?.Volumes ?? []).Where(x=>x is not null && x.HasValidCapacity && ValidDrive(x.RootPath)).ToArray();
                    var ramProcesses=UsableProcesses(process)?.Where(x=>x.MemoryBytes is >=0).ToArray();
                    var services=process.Value?.Services?.Where(x=>x is not null && !string.IsNullOrWhiteSpace(x.ServiceName)).ToArray();
                    var adapters=network.Value?.Adapters?.Where(x=>x is not null && Enum.TryParse<System.Net.NetworkInformation.OperationalStatus>(x.Status,out var status)
                        && Enum.IsDefined(status) && status!=System.Net.NetworkInformation.OperationalStatus.Unknown).ToArray();
                    var diskState=ListState(disk, volumes.Length, disk.Value?.Volumes?.Count, "volumes",
                        "volume_metrics_access_denied", "volume_metrics_invalid", "volume_not_ready", "volume_metrics_unavailable");
                    var diskHealthState=DescribeDiskHealth(disk,now);
                    var processState=ProcessRamState(process,ramProcesses?.Length);
                    var serviceState=ListState(process, services?.Length, process.Value?.Services?.Count, "services",
                        "service_catalog_access_denied", "service_catalog_unavailable", "service_list_truncated", "some_service_states_unavailable",
                        "some_service_start_modes_unavailable","some_service_triggers_unavailable");
                    if(serviceState.Status=="available" && services?.Any(x=>x.Status==HostServiceStatus.Unknown || !Enum.IsDefined(x.Status))==true)
                        serviceState=serviceState with {Status="partial",Reason="incomplete_sample"};
                    var networkState=ListState(network, adapters?.Length,network.Value?.Adapters?.Count,"network",
                        "some_network_adapter_details_access_denied", "some_network_adapter_details_unavailable","no_network_adapters_available");
                    var incidents=await Timed("incident_heads",()=>Heads(token));
                    var notificationDelivery = await Timed("notification_history", () => ReadNotificationHistory(notificationHistory, now, token));
                    var overviewHealth=health.CaptureOverviewHealth(configuration);
                    var snapshot=new DashboardSnapshot(now,configuration.Mode.ToString(),configuration.ReadOnly,overviewHealth.Degraded,
                        cpuPoint.Point,memoryPoint.Point,uptimePoint.Point,
                        volumes.Take(8).Select(x=>new ViewDisk(x.RootPath.TrimEnd('\\'),x.FreeBytes,x.CapacityBytes,disk.At!.Value) { IsLowSpace = x.IsLowSpace, UsedPercent = x.UsedPercent }).ToArray(),
                        TopRam(ramProcesses,process.At),
                        services?.OrderBy(x=>x.ServiceName,StringComparer.Ordinal).Take(30).Select(x=>new ViewService(SafeName(x.ServiceName),
                            Enum.IsDefined(x.Status)?x.Status.ToString():"Unknown")).ToArray()??[],
                        networkState.Status=="available" ? adapters?.Count(x=>x.Status=="Up") : null,incidents,
                        overviewHealth.Components.Take(16).Select(x=>new ViewHealth(x.Component,x.Code,x.Degraded,x.Reasons)).ToArray(),MinuteMinimum(cpu),MinuteMinimum(memory))
                        {
                            NotificationDeliveryHistory = notificationDelivery,
                            OutboundLoadedConfiguration = configuration.ConfigurationAvailable
                                ? new(configuration.EnablePushover, configuration.EnableHeartbeat, now.ToUniversalTime()) : null,
                            KillSwitch=configuration.KillSwitch,
                            PrinterControlReady=overviewHealth.PrinterControlReady,
                            AutomationReadOnlyEvidenceReady=overviewHealth.AutomationReadOnlyEvidenceReady,
                            SupportsIncidentHistory=true,
                            DataState=new(cpuPoint.State,memoryPoint.State,uptimePoint.State,diskState,processState,serviceState,networkState),
                            ProductServiceStates=ProjectProductServiceStates(process),
                            PhysicalMemory=ProjectPhysicalMemory(cpuSource, memoryPoint),
                            DiskHealth=ProjectDiskHealth(disk.Value?.Health),
                            DiskHealthState=diskHealthState,
                            DiskIoDiagnostics=disk.Value is not null && disk.Raw is {} raw
                                ? ReadDiskDiagnostics(raw) : new(null,"unavailable",[]),
                            NetworkChecks=network.Value?.Probes is {} probes && network.At is {} networkAt
                                ?new(networkAt,configuration.EnableNetworkProbes,probes
                                    .Where(p=>p is not null&&Enum.IsDefined(p.Kind)&&Enum.IsDefined(p.Status))
                                    .GroupBy(p=>p.Kind).Select(group=>group.First())
                                    .Select(p=>new ViewNetworkProbe(p.Kind.ToString(),p.Status.ToString())).ToArray())
                                :null
                        };
                    return Timed("serialize_overview", () => ReplyOverview(snapshot));
                case "network-diagnostics":
                    var includeRates = !request.Body.TryGetProperty("includeRates", out var includeRatesElement)
                        || includeRatesElement.GetBoolean();
                    var diagnostics = await Timed("network_diagnostics", () => ReadNetworkDiagnostics(now, token, includeRates));
                    return Timed("serialize_network_diagnostics", () => ReplyNetworkDiagnostics(diagnostics));
                case "network-rates":
                    return Timed("serialize_network_rates", ReplyNetworkRates);
                case "disk-history":
                    var group=request.Body.GetProperty("group").GetString()!;
                    var diskHistory=await Timed("disk_history",()=>ReadDiskHistory(group,now,token));
                    return Reply("serialize_disk_history",true,"disk-history",diskHistory);
                case "process-load":
                    var loadSource=await Timed("process_load",()=>Latest<ProcessServiceTelemetry>("process-services",now,token));
                    return Reply("serialize_process_load",true,"process-load",ProjectProcessLoad(loadSource));
                case "history":
                    var metric=request.Body.GetProperty("metric").GetString()=="cpu"?"cpu.usage.percent":"memory.used.percent";
                    // Minimum supported interval is 5s: 24h has at most 17,281 samples.
                    var samples=await Timed("metric_history",()=>Metrics(metric,now.AddHours(-24),now,20_000,token));
                    if(samples.Length==20_000)return Reply("serialize_history",false,"view_history_capacity",null);
                    var points=samples.GroupBy(x=>x.AtUtc.UtcTicks/TimeSpan.FromMinutes(15).Ticks)
                        .OrderBy(x=>x.Key).Select(g=>new ViewMetric(g.Max(x=>x.AtUtc),g.Average(x=>x.Value))).TakeLast(97).ToArray();
                    return Reply("serialize_history",true,"history",points);
                case "incident-page":
                    var before = ViewProtocol.ReadIncidentCursor(request.Body);
                    var heads = await Timed("incident_page", () => store.ReadIncidentHistoryAsync(before, token));
                    var rows = heads.Take(IncidentHistoryCursor.PageSize).Select(head => Project(head) with
                    {
                        CreatedAtUtc = head.CreatedAtUtc,
                        UpdatedAtUtc = head.UpdatedAtUtc
                    }).ToArray();
                    var last = rows.LastOrDefault();
                    var next = heads.Count > IncidentHistoryCursor.PageSize && last?.CreatedAtUtc is { } created
                        ? new IncidentHistoryCursor(created.UtcTicks, last.Id) : null;
                    var page = Reply("serialize_incident_page", true, "incident-page", new ViewIncidentPage(rows, next));
                    return page.Length <= ViewProtocol.MaximumIncidentPageBytes
                        ? page : Reply("serialize_incident_page_limit", false, "view_incident_page_capacity", null);
                case "incident":
                    var id=request.Body.GetProperty("incidentId").GetString();
                    var incident=await Timed("incident_summary",()=>store.ReadIncidentSummaryAsync(id!,token));
                    if(incident is null)return Reply("serialize_incident",false,"view_incident_not_found",null);
                    Incident? savedEventSnapshotSource = null;
                    if (incident.LatestDiagnosis.Evidence.Any(item => item.WerEvent is not null || item.SavedWindowsEvent is not null))
                    {
                        try
                        {
                            var fullIncident = await Timed("incident_saved_event_snapshot", () => store.ReadIncidentAsync(id!, token));
                            if (fullIncident?.IncidentId == incident.IncidentId
                                && fullIncident.LatestDiagnosis.DiagnosisId == incident.LatestDiagnosis.DiagnosisId)
                                savedEventSnapshotSource = fullIncident;
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch
                        {
                            // Generic incident evidence still renders; no saved-record detail
                            // is offered when its bounded stored snapshot cannot be verified.
                        }
                    }
                    var serviceCondition = await ReadServiceConditionVerification(request.Body, incident, now, token);
                    var incidentDetail = new ViewIncidentDetail(Project(incident) with
                    {
                        CreatedAtUtc = incident.CreatedAtUtc,
                        UpdatedAtUtc = incident.UpdatedAtUtc
                    },
                        incident.LatestDiagnosis.ProbableRootCause.Code switch
                        {
                            var code when IsCrash(code) => "stop_code_classification_only",
                            "defender_protection_limited" => "direct_observation",
                            "secure_boot_not_enabled" => "direct_observation",
                            "firewall_profile_disabled" => "direct_observation",
                            "unexpected_shutdown_event" => "direct_observation",
                            "disk_failure_predicted" => "direct_observation",
                            _ => "probable_cause_estimate"
                        },
                        incident.LatestDiagnosis.Evidence.Take(16).Select(x=>new ViewEvidence(SafeSource(x.Source),
                            x.NumericValue is {} v && double.IsFinite(v)?v:null,x.ObservedAtUtc)
                        {
                            DeviceHealth = SafeDeviceHealthEvidence(x.DeviceHealth),
                            DefenderStatus = SafeDefenderStatusEvidence(x.DefenderStatus),
                            SecureBootStatus = SafeSecureBootStatusEvidence(x.SecureBootStatus),
                            FirewallPosture = SafeFirewallPostureEvidence(x.Source, x.FirewallPosture,
                                incident.LatestDiagnosis.ProbableRootCause, x.ObservedAtUtc, now),
                            DiskHealth = SafeDiskHealthEvidence(x.DiskHealth,now),
                            ProcessCpuContributor = SafeProcessCpuContributor(x.ProcessCpuContributor, x.Source,
                                x.NumericValue, x.ObservedAtUtc, incident.LatestDiagnosis.ObservedAtUtc, now),
                            WerEvent = savedEventSnapshotSource is null ? null : SafeWerEventEvidence(x, savedEventSnapshotSource),
                            SavedWindowsEvent = savedEventSnapshotSource is null ? null : SafeSavedWindowsEventEvidence(x, savedEventSnapshotSource)
                        }).ToArray(),incident.LatestDiagnosis.Evidence.Count>16)
                    {
                        ServiceConditionVerification = serviceCondition
                    };
                    return Reply("serialize_incident",true,"incident",incidentDetail);
                case "investigate":
                    // Read stored evidence only: no checkpoint changes, probes, process launches or dump uploads.
                    var logs=await Timed("telemetry_event_log",()=>store.ReadTelemetrySnapshotsAsync("event-log",now.AddHours(-24),now,256,token));
                    var eventSource=await Latest<EventLogTelemetry>("event-log",now,token);
                    var systemSource=await Timed("telemetry_system",()=>Latest<SystemTelemetry>("system",now,token));
                    var eventState=ListState(eventSource,eventSource.Value?.Events?.Count,eventSource.Value?.Events?.Count,"event-log",
                        eventSource.Warnings);
                    if(eventState.Status=="available" && (logs.Count==256 || logs.Any(log=>!IsCompleteEventSample(log))))
                        eventState=eventState with {Status="partial", Reason="incomplete_sample"};
                    var events=new List<ViewEvent>();
                    foreach(var log in logs)
                    {
                        var value=ReadPayload<EventLogTelemetry>(log);
                        if(value?.Events is null)continue;
                        events.AddRange(value.Events.Where(x=>x is not null && x.EventId is (1001 or 41 or 6008) && x.OccurredAtUtc is {} at && at<=now && now-at<=TimeSpan.FromHours(24))
                            .Select(x=>new ViewEvent(x.EventId,x.RecordId,x.OccurredAtUtc!.Value,x.BugCheckCode,SafeDump(x.CrashDumpFileName))));
                    }
                    var investigateHeads=await Timed("incident_heads",()=>Heads(token));
                    return Reply("serialize_investigation",true,"investigate",new ViewInvestigation(now,
                        events.Distinct().OrderByDescending(x=>x.AtUtc).Take(16).ToArray(),investigateHeads,
                        "stored_metadata_only_latest_256_samples_no_driver_attribution")
                    {
                        EventData=eventState,
                        SystemData=systemSource.Describe("system"),
                        LastSystemLifecycleEvent=ProjectLifecycle(systemSource.Value, now)
                    });
            }
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
        catch { /* Never echo exception text, paths, caller data or database payload. */ }
        return Reply("serialize_rejected",false,"view_request_rejected",null);
    }

    private static async ValueTask<ViewNotificationDeliveryHistory> ReadNotificationHistory(
        INotificationHistoryReader? reader, DateTimeOffset now, CancellationToken token)
    {
        if (reader is null)
            return new("unavailable", "store_unavailable", now, []);
        try
        {
            var history = await reader.ReadRecentAsync(NotificationDeliveryHistoryLimit, now, token);
            if (history.Status is not ("available" or "empty" or "partial" or "unavailable"))
                return new("unavailable", "invalid_history", now, []);
            if (history.SampledAtUtc > now)
                return new("partial", "invalid_sample_time", history.SampledAtUtc, []);
            if (history.Status is "empty" or "unavailable")
                return new(history.Status, history.Reason is "store_missing" or "store_unavailable"
                    ? history.Reason : null, history.SampledAtUtc, []);
            var events = history.Entries.Where(item => item.State is { } state && Enum.IsDefined(state)
                    && item.AtUtc <= now)
                .Take(NotificationDeliveryHistoryLimit)
                .Select(item => new ViewNotificationDeliveryEvent(item.State!.Value.ToString(), item.AtUtc)
                {
                    CurrentRecordedState = item.CurrentRecordedState is { } current && Enum.IsDefined(current)
                        ? current.ToString() : null
                })
                .ToArray();
            var dropped = events.Length != history.Entries.Count;
            var status = dropped ? "partial" : history.Status;
            if (status == "available" && events.Length == 0) status = "empty";
            return new(status, history.Reason is "store_missing" or "store_unavailable" or "invalid_event" or "invalid_sample_time"
                    ? history.Reason : status == "partial" ? "invalid_event" : null,
                history.SampledAtUtc, events);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return new("unavailable", "store_unavailable", now, []); }
    }

    private static byte[] ReplyInventory(HardwareInventoryCategory inventory)
    {
        const string code = "hardware-inventory";
        if (inventory.Category == "gpu")
        {
            var current = inventory.Current.Select(GpuViewItem).ToArray();
            var evidence = inventory.Evidence;
            if (evidence.Status == "available" && current.Any(item => item.Fields.Any(field => field.Text is null)))
                evidence = evidence with { Status = "partial", Reason = "incomplete_sample" };
            inventory = inventory with
            {
                Evidence = evidence,
                Current = current,
                Prior = inventory.Prior.Select(GpuViewItem).ToArray()
            };
        }
        if (AdminProtocol.TryReply(true, code, inventory) is { } full) return full;

        // Current observations take precedence. A wire-size limit must not
        // discard the previously observed rows retained inside the cache.
        for (var retained = inventory.Prior.Count - 1; retained >= 0; retained--)
        {
            var bounded = inventory with
            {
                Prior = inventory.Prior.Take(retained).ToArray(),
                PriorOmitted = inventory.Prior.Count - retained
            };
            if (AdminProtocol.TryReply(true, code, bounded) is { } response) return response;
        }
        return AdminProtocol.Reply(false, "control_response_limit");
    }

    private static InventoryItem GpuViewItem(InventoryItem item) => item with
    {
        // Local slot hashes are used only inside the cache to retain prior observations.
        SlotId = null,
        Fields = item.Fields.Where(field => field.Name is "name" or "pnp_enumeration").Select(field =>
        {
            var text = field.Text;
            var allowed = field.Name == "name"
                ? text is { Length: > 0 and <= 64 } && !text.Contains('\\') && !text.Any(char.IsControl)
                : text is "software_enumerated" or "root_enumerated" or "pci_enumerated" or "other_enumerator";
            return allowed
                ? field with { Number = null }
                : field with
                {
                    Text = null, Number = null,
                    Evidence = field.Evidence with { Status = "unknown", Reason = "missing_or_invalid" }
                };
        }).ToArray()
    };

    private async ValueTask<T> Timed<T>(string stage,Func<ValueTask<T>> action)
    {
        var started=Stopwatch.GetTimestamp();
        try{var result=await action();Report(stage,"completed",started);return result;}
        catch(Exception error){Report(stage,FailureKind(error),started);throw;}
    }
    private T Timed<T>(string stage,Func<T> action)
    {
        var started=Stopwatch.GetTimestamp();
        try{var result=action();Report(stage,"completed",started);return result;}
        catch(Exception error){Report(stage,FailureKind(error),started);throw;}
    }
    private byte[] Reply(string stage,bool ok,string code,object? data)
    {
        var started=Stopwatch.GetTimestamp();
        try{var result=AdminProtocol.Reply(ok,code,data);Report(stage,"completed",started);return result;}
        catch(Exception error){Report(stage,FailureKind(error),started);throw;}
    }
    private void Report(string stage,string kind,long started)
    {
        try{reportDiagnostic?.Invoke(new(stage,kind,(long)Math.Max(0,Stopwatch.GetElapsedTime(started).TotalMilliseconds)));}catch{}
    }
    private static string FailureKind(Exception error)=>error switch
    {
        OperationCanceledException=>"cancelled",
        IOException=>"io",
        UnauthorizedAccessException=>"unauthorized",
        JsonException or InvalidDataException=>"invalid_data",
        InvalidOperationException=>"invalid_operation",
        _=>"unexpected"
    };

    private async ValueTask<ViewMetric[]> Metrics(string name,DateTimeOffset from,DateTimeOffset through,int limit,CancellationToken token)
        =>(await store.ReadMetricSeriesAsync(name,"host",from,through,limit,token)).Where(x=>double.IsFinite(x.Value) && x.Value>=0
            && (name=="system.uptime.seconds" || x.Value<=100))
            .OrderBy(x=>x.SampledAtUtc).Select(x=>new ViewMetric(x.SampledAtUtc,x.Value)).ToArray();
    private static ViewMetric[] MinuteMinimum(ViewMetric[] samples)=>samples.GroupBy(x=>x.AtUtc.UtcTicks/TimeSpan.FromMinutes(1).Ticks)
        .OrderBy(x=>x.Key).Select(g=>new ViewMetric(g.Max(x=>x.AtUtc),g.Min(x=>x.Value))).ToArray();
    private static bool IsCompleteEventSample(TelemetrySnapshot sample)
    {
        var value=ReadPayload<EventLogTelemetry>(sample);
        if(value?.Events is null || value.Events.Any(x=>x is null))return false;
        using var doc=JsonDocument.Parse(sample.PayloadJson);
        return doc.RootElement.GetProperty("Status").GetInt32()==(int)CollectorStatus.Success;
    }

    private static ViewDiskIoDiagnostics ReadDiskDiagnostics(TelemetrySnapshot sample)
    {
        using var doc=JsonDocument.Parse(sample.PayloadJson);
        return DiskDiagnostics(doc.RootElement.GetProperty("Value"),sample.SampledAtUtc);
    }

    private static ViewDiskIoDiagnostics DiskDiagnostics(JsonElement value,DateTimeOffset at)
    {
        var invalid=new ViewDiskIoDiagnostics(at,"invalid",[]);
        var absent=new ViewDiskIoDiagnostics(at,"not_recorded",[]);
        if(!value.TryGetProperty("IoCounters",out var io)||io.ValueKind==JsonValueKind.Null)return absent;
        if(io.ValueKind!=JsonValueKind.Object)return invalid;
        if(!io.TryGetProperty("Diagnostics",out var list)||list.ValueKind==JsonValueKind.Null)return absent;
        if(list.ValueKind!=JsonValueKind.Array||list.GetArrayLength()>10)return invalid;
        if(list.GetArrayLength()==0)return absent;
        var records=new List<ViewDiskIoDiagnostic>(10);
        var seen=new HashSet<(int,int)>();
        foreach(var item in list.EnumerateArray())
        {
            if(item.ValueKind!=JsonValueKind.Object
                ||!item.TryGetProperty("Stage",out var stageValue)||stageValue.ValueKind!=JsonValueKind.Number||!stageValue.TryGetInt32(out var stage)||stage is <0 or >5
                ||!item.TryGetProperty("Counter",out var counterValue)||counterValue.ValueKind!=JsonValueKind.Number||!counterValue.TryGetInt32(out var counter)||counter is <0 or >3
                ||!item.TryGetProperty("Status",out var statusValue)||statusValue.ValueKind!=JsonValueKind.Number||!statusValue.TryGetUInt32(out var status)
                ||!seen.Add((stage,counter)))return invalid;
            if((stage is 1 or 4)!=(counter is 1 or 2 or 3))return invalid;
            uint? dataStatus=null;
            if(item.TryGetProperty("DataStatus",out var data)&&data.ValueKind!=JsonValueKind.Null)
            {
                if(data.ValueKind!=JsonValueKind.Number||!data.TryGetUInt32(out var parsed)
                    ||stage!=4||status is not (0 or 0xC0000BC6u))return invalid;
                dataStatus=parsed;
            }
            bool? finite=null;
            if(item.TryGetProperty("ValueFinite",out var finiteValue)&&finiteValue.ValueKind!=JsonValueKind.Null)
            {
                if(finiteValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                    ||stage!=4||status!=0||dataStatus is not (0 or 1))return invalid;
                finite=finiteValue.GetBoolean();
            }
            var stageName=stage switch{0=>"open_query",1=>"add_counter",2=>"collect_first",3=>"collect_second",4=>"format_value",_=>"close_query"};
            var counterName=counter switch{1=>"read",2=>"write",3=>"latency",_=>"none"};
            records.Add(new(stageName,counterName,status,dataStatus,finite));
        }
        return new(at,"available",records.AsReadOnly());
    }

    private async ValueTask<SourceSample<T>> Latest<T>(string collector,DateTimeOffset now,CancellationToken token) where T:class
    {
        var attempt=await store.ReadLatestServiceHealthAsync(collector,now,token);
        var raw=(await store.ReadTelemetrySnapshotsAsync(collector,DateTimeOffset.MinValue,now,1,token)).FirstOrDefault();
        if(attempt is not null && (raw is null || attempt.ObservedAtUtc>=raw.SampledAtUtc))
        {
            var at=attempt.ObservedAtUtc;
            if(!ViewFreshness.IsFresh(at,now))return new(null,null,at,"stale","sample_expired",[]);
            if(attempt.Status is not ("Success" or "Partial"))
                return new(null,null,at,"unavailable",ReadFailureReason(attempt.PayloadJson),[]);
            if(raw?.SampledAtUtc!=at)return new(null,null,at,"unknown","missing_sample",[]);
        }
        if(raw is null)return new(null,null,null,"unknown","missing_sample",[]);
        if(!ViewFreshness.IsFresh(raw.SampledAtUtc,now))
            return new(null,null,raw.SampledAtUtc,"stale","sample_expired",[]);
        var value=typeof(T)==typeof(DiskTelemetry) ? ReadDiskPayload(raw) as T : ReadPayload<T>(raw);
        if(value is null)return new(null,null,raw.SampledAtUtc,"unavailable","invalid_sample",[]);
        using var doc=JsonDocument.Parse(raw.PayloadJson);
        var root=doc.RootElement;
        if(value is SystemTelemetry && !root.GetProperty("Value").TryGetProperty("Uptime",out _))
            return new(null,null,raw.SampledAtUtc,"unavailable","invalid_sample",[]);
        var warnings=root.TryGetProperty("Warnings",out var list)&&list.ValueKind==JsonValueKind.Array
            ? list.EnumerateArray().Where(x=>x.ValueKind==JsonValueKind.String).Select(x=>x.GetString()!).ToArray()
            : [];
        var partial=root.GetProperty("Status").GetInt32()==(int)CollectorStatus.Partial
            || (attempt is {Status:"Partial"} && attempt.ObservedAtUtc==raw.SampledAtUtc);
        return new(value,raw,raw.SampledAtUtc,partial?"partial":"available",partial?"incomplete_sample":null,warnings);
    }

    private async ValueTask<ServiceConditionVerification?> ReadServiceConditionVerification(
        JsonElement body,
        Incident incident,
        DateTimeOffset now,
        CancellationToken token)
    {
        if (!body.TryGetProperty("serviceRecoveryReadback", out var readbackNode)) return null;
        ServiceRecoveryReadback? readback;
        try
        {
            readback = readbackNode.Deserialize<ServiceRecoveryReadback>(ServiceReadbackJsonOptions);
        }
        catch (JsonException)
        {
            return InvalidServiceCondition(incident, now, "action_readback_invalid");
        }
        if (readback is null)
            return InvalidServiceCondition(incident, now, "action_readback_invalid");

        var target = incident.LatestDiagnosis.ProbableRootCause.Subject;
        if (incident.State == IncidentLifecycleState.Resolved
            || incident.LatestDiagnosis.ProbableRootCause.Code != "service_stopped"
            || target is not { Length: > 0 and <= 128 }
            || !readback.IsValidFor(readback.RequestId, HostAgent.Core.Models.Remediation.HelperOperation.StartService,
                incident.IncidentId, target, now))
        {
            return ServiceConditionReevaluation.Evaluate(new ServiceConditionReevaluationInput(
                incident, readback, now, [], false, [], false));
        }

        var serviceHistoryFloor = now - ServiceConditionVerification.EventWindow;
        var serviceFrom = readback.ActionCompletedAtUtc > serviceHistoryFloor.Add(ServiceStateCoverage.MaximumSampleGap)
            ? readback.ActionCompletedAtUtc - ServiceStateCoverage.MaximumSampleGap
            : serviceHistoryFloor;
        var serviceRows = await Timed("service_condition_service_history", () => store.ReadTelemetrySnapshotsAsync(
            "process-services", serviceFrom, now, ServiceConditionServiceHistoryLimit, token));
        var serviceSamples = new List<TelemetrySourceSample<ProcessServiceTelemetry>>(serviceRows.Count + 1);
        var serviceRowsValid = true;
        foreach (var row in serviceRows)
        {
            if (TryReadTelemetrySourceSample(row, "process-services", out TelemetrySourceSample<ProcessServiceTelemetry>? sample))
                serviceSamples.Add(sample!);
            else
                serviceRowsValid = false;
        }

        var latestServices = await Timed("service_condition_service_latest", () => Latest<ProcessServiceTelemetry>(
            "process-services", now, token));
        var serviceHistoryComplete = serviceRowsValid && serviceRows.Count < ServiceConditionServiceHistoryLimit;
        MergeLatestSourceSample(serviceSamples, latestServices, now, ref serviceHistoryComplete);

        // The latest eligible event sample may be up to MaximumSourceAge old. The
        // evaluator measures its 24-hour window from that sample, so include this
        // additional age in the bounded history query or an older crash can be missed.
        var eventFrom = now - ServiceConditionVerification.EventWindow
            - ServiceConditionVerification.MaximumSourceAge;
        var eventRows = await Timed("service_condition_event_history", () => store.ReadTelemetrySnapshotsAsync(
            "event-log", eventFrom, now, ServiceConditionEventHistoryLimit, token));
        var eventSamples = new List<TelemetrySourceSample<EventLogTelemetry>>(eventRows.Count + 1);
        var eventRowsValid = true;
        foreach (var row in eventRows)
        {
            if (TryReadTelemetrySourceSample(row, "event-log", out TelemetrySourceSample<EventLogTelemetry>? sample))
                eventSamples.Add(sample!);
            else
                eventRowsValid = false;
        }

        var latestEvents = await Timed("service_condition_event_latest", () => Latest<EventLogTelemetry>(
            "event-log", now, token));
        var eventHistoryComplete = eventRowsValid && eventRows.Count < ServiceConditionEventHistoryLimit;
        MergeLatestSourceSample(eventSamples, latestEvents, now, ref eventHistoryComplete);

        return ServiceConditionReevaluation.Evaluate(new ServiceConditionReevaluationInput(
            incident,
            readback,
            now,
            serviceSamples.OrderBy(sample => sample.SampledAtUtc).ToArray(),
            serviceHistoryComplete,
            eventSamples.OrderBy(sample => sample.SampledAtUtc).ToArray(),
            eventHistoryComplete));
    }

    private static ServiceConditionVerification InvalidServiceCondition(Incident incident, DateTimeOffset now, string reason) =>
        new(incident.IncidentId,
            incident.LatestDiagnosis.ProbableRootCause.Subject ?? string.Empty,
            now,
            now,
            ServiceConditionVerification.Unverified,
            reason,
            null,
            null,
            null,
            null,
            null);

    private static void MergeLatestSourceSample<T>(
        ICollection<TelemetrySourceSample<T>> samples,
        SourceSample<T> latest,
        DateTimeOffset now,
        ref bool historyComplete) where T : class
    {
        var at = latest.At ?? now;
        if (latest.Value is null)
        {
            samples.Add(new TelemetrySourceSample<T>(at, CollectorStatus.Unavailable, null)
            {
                Warnings = latest.Warnings
            });
            return;
        }

        if (latest.Raw is null)
        {
            historyComplete = false;
            return;
        }

        var index = -1;
        var current = samples.ToArray();
        for (var candidate = 0; candidate < current.Length; candidate++)
        {
            if (current[candidate].SampledAtUtc == latest.Raw.SampledAtUtc)
                index = candidate;
        }
        if (index < 0)
        {
            historyComplete = false;
            return;
        }

        var status = latest.Status == "partial" ? CollectorStatus.Partial : CollectorStatus.Success;
        var replacement = current[index] with { Status = status, Warnings = latest.Warnings };
        samples.Remove(current[index]);
        samples.Add(replacement);
    }

    private static bool TryReadTelemetrySourceSample<T>(
        TelemetrySnapshot snapshot,
        string expectedCollector,
        out TelemetrySourceSample<T>? sample) where T : class
    {
        sample = null;
        if (snapshot.PayloadSchemaVersion != TelemetryCollectionJob<T>.PayloadSchemaVersion
            || !string.Equals(snapshot.CollectorId, expectedCollector, StringComparison.Ordinal))
            return false;
        try
        {
            using var document = JsonDocument.Parse(snapshot.PayloadJson);
            var root = document.RootElement;
            if (!root.TryGetProperty("CollectorId", out var collector)
                || collector.ValueKind != JsonValueKind.String
                || !string.Equals(collector.GetString(), expectedCollector, StringComparison.Ordinal)
                || !root.TryGetProperty("SampledAtUtc", out var sampledAtValue)
                || !sampledAtValue.TryGetDateTimeOffset(out var sampledAt)
                || sampledAt != snapshot.SampledAtUtc
                || !root.TryGetProperty("Status", out var statusValue)
                || !statusValue.TryGetInt32(out var statusNumber)
                || !Enum.IsDefined(typeof(CollectorStatus), statusNumber)
                || !root.TryGetProperty("Warnings", out var warningsValue)
                || warningsValue.ValueKind != JsonValueKind.Array)
                return false;

            var warnings = new List<string>();
            foreach (var warning in warningsValue.EnumerateArray())
            {
                if (warning.ValueKind != JsonValueKind.String || warning.GetString() is not { Length: > 0 } text)
                    return false;
                warnings.Add(text);
            }

            var status = (CollectorStatus)statusNumber;
            T? value = null;
            if (status is CollectorStatus.Success or CollectorStatus.Partial)
            {
                if (!root.TryGetProperty("Value", out var valueElement)
                    || valueElement.ValueKind != JsonValueKind.Object)
                    return false;
                value = valueElement.Deserialize<T>();
                if (value is null) return false;
            }

            sample = new TelemetrySourceSample<T>(sampledAt, status, value)
            {
                Warnings = warnings.AsReadOnly()
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string ReadFailureReason(string json)
    {
        try
        {
            using var doc=JsonDocument.Parse(json);
            if(doc.RootElement.TryGetProperty("ErrorCode",out var code) && code.ValueKind==JsonValueKind.String)
                return code.GetString() switch
                {
                    "global_memory_status_access_denied" or "volume_enumeration_denied" or "volume_metrics_access_denied"
                        or "event_logs_access_denied" or "network_adapters_access_denied"=>"access_denied",
                    "volume_metrics_invalid"=>"invalid_sample",
                    "collector_timeout"=>"read_timeout",
                    _=>"collector_unavailable"
                };
        }
        catch(JsonException) { }
        catch(InvalidOperationException) { }
        return "collector_unavailable";
    }

    private static (ViewMetric? Point,ViewDataState State) CurrentMetric<T>(SourceSample<T> sample,double? value,
        ViewMetric[] series,DateTimeOffset now,string missingReason,string source) where T:class
    {
        if(sample.Value is not null)
            return value is >=0 and < double.PositiveInfinity && sample.At is {} at
                ? (new ViewMetric(at,value.Value),new(source,at,"available",null))
                : (null,new(source,sample.At,missingReason=="waiting_for_sample"?"unknown":"unavailable",missingReason));
        // Older stores/fixtures may have a metric without any collector envelope.
        // A newer collector attempt always takes precedence over that fallback.
        if(sample.At is null && series.LastOrDefault() is {} legacy)
            return ViewFreshness.IsFresh(legacy.AtUtc,now)
                ? (legacy,new(source,legacy.AtUtc,"partial","legacy_sample"))
                : (null,new(source,legacy.AtUtc,"stale","sample_expired"));
        return (null,sample.Describe(source));
    }

    private static ViewDataState ListState<T>(SourceSample<T> sample,int? count,int? rawCount,string source,
        params string[] relevantWarnings) where T:class
        => ListState(sample,count,rawCount,source,null,false,false,relevantWarnings);

    private static ViewDataState ListState<T>(SourceSample<T> sample,int? count,int? rawCount,string source,
        bool truncated, params string[] relevantWarnings) where T:class
        => ListState(sample,count,rawCount,source,null,truncated,false,relevantWarnings);

    private static ViewDataState ListState<T>(SourceSample<T> sample,int? count,int? rawCount,string source,
        int? validatedCount,
        bool truncated, bool missing, params string[] relevantWarnings) where T:class
    {
        if(sample.Value is null)return sample.Describe(source);
        if(count is null)return new(source,sample.At,"unavailable","invalid_sample");
        var warnings=relevantWarnings.Where(sample.HasWarning).ToArray();
        var denied=warnings.Any(code=>code.EndsWith("_access_denied",StringComparison.Ordinal));
        var invalid=missing || rawCount is { } raw && (validatedCount ?? count) is { } valid && valid!=raw
            || warnings.Contains("volume_metrics_invalid");
        var limited=truncated || invalid || warnings.Length>0 || (sample.Status=="partial" && sample.Warnings.Length==0);
        if(!limited)return new(source,sample.At,"available",null);
        var reason=denied?"access_denied":invalid?"invalid_sample":"incomplete_sample";
        return new(source,sample.At,count==0&&(invalid||warnings.Length>0)?"unavailable":"partial",reason);
    }

    private static ProcessTelemetry[]? UsableProcesses(SourceSample<ProcessServiceTelemetry> sample)
        => sample.Value?.Processes?.Where(row=>row is not null && row.ProcessId>=0
            && !string.IsNullOrWhiteSpace(row.ProcessName)).ToArray();

    private static ViewProcess[] TopRam(ProcessTelemetry[]? rows,DateTimeOffset? at)
        => rows?.OrderByDescending(row=>row.MemoryBytes).ThenBy(row=>row.ProcessId).Take(10)
            .Select(row=>ProjectProcess(row,at)).ToArray()??[];

    private static ViewDataState ProcessRamState(SourceSample<ProcessServiceTelemetry> sample,int? count)
        => ListState(sample,count,sample.Value?.Processes?.Count,"processes",
            "process_list_access_denied","process_list_unavailable","some_process_metrics_access_denied",
            "some_process_metrics_unavailable","some_process_start_times_unavailable",
            "some_executable_paths_unavailable","process_list_truncated");

    private static ViewProcessLoad ProjectProcessLoad(SourceSample<ProcessServiceTelemetry> sample)
    {
        var rows=UsableProcesses(sample);
        var cpu=rows?.Where(row=>VerifiedProcessCpu(row,sample.At) is not null).ToArray();
        var ram=rows?.Where(row=>row.MemoryBytes is >=0).ToArray();
        var topCpu=cpu?.OrderByDescending(row=>row.CpuUsagePercent).ThenBy(row=>row.ProcessId).Take(10)
            .Select(row=>ProjectProcess(row,sample.At)).ToArray()??[];
        var rawChanges=sample.Value?.ServiceChanges;
        var validChanges=rawChanges?
            .Where(change => change is not null
                && !string.IsNullOrWhiteSpace(change.ServiceName)
                && Enum.IsDefined(change.PreviousStatus)
                && Enum.IsDefined(change.CurrentStatus)
                && sample.At is { } at && change.ObservedAtUtc <= at)
            .OrderByDescending(change => change.ObservedAtUtc)
            .ToArray() ?? [];
        var changes=validChanges
            .Take(32)
            .Select(change => new ViewServiceStateChange(
                SafeName(change.ServiceName),
                change.PreviousStatus.ToString(),
                change.CurrentStatus.ToString(),
                change.ObservedAtUtc))
            .ToArray();
        var changeState=ListState(sample,changes.Length,sample.Value?.ServiceChanges?.Count,"service-changes",
            validChanges.Length,
            validChanges.Length>changes.Length,
            rawChanges is null,
            "service_catalog_access_denied","service_catalog_unavailable","service_list_truncated",
            "some_service_states_unavailable");
        return new(topCpu,TopRam(ram,sample.At),rows?.Length??0,cpu?.Length??0,ram?.Length??0,
            ProcessCpuState(sample,rows?.Length,cpu?.Length),ProcessRamState(sample,ram?.Length))
        {
            ServiceChanges=changes,
            ServiceChangeData=changeState
        };
    }

    private static double? VerifiedProcessCpu(ProcessTelemetry process,DateTimeOffset? sampledAt)
        => process.CpuIdentityVerified && process.StartedAtUtc is {UtcTicks:>0} start && sampledAt is {} at
            && start<=at && process.CpuUsagePercent is >=0 and <=100 ? process.CpuUsagePercent : null;

    private static ViewProcess ProjectProcess(ProcessTelemetry process,DateTimeOffset? sampledAt)
        => new(process.ProcessId,SafeName(process.ProcessName),VerifiedProcessCpu(process,sampledAt),
            process.MemoryBytes is >=0 ? process.MemoryBytes : null)
        {
            StartTimeUtcTicks=process.StartedAtUtc is {UtcTicks:>0} start && sampledAt is {} at && start<=at
                ? start.UtcTicks : null
        };

    private static ViewDataState ProcessCpuState(SourceSample<ProcessServiceTelemetry> sample,int? count,int? measured)
    {
        const string source="processes";
        if(sample.Value is null)return sample.Describe(source);
        if(count is null||measured is null)return new(source,sample.At,"unavailable","invalid_sample");
        var denied=sample.HasWarning("process_start_time_access_denied")||sample.HasWarning("process_cpu_time_access_denied")
            ||sample.HasWarning("process_list_access_denied");
        var incomplete=sample.HasWarning("process_list_truncated")||sample.HasWarning("some_process_metrics_unavailable")
            ||sample.HasWarning("some_process_start_times_unavailable");
        if(measured==0)
        {
            if(denied)return new(source,sample.At,"unavailable","access_denied");
            if(sample.HasWarning("process_list_unavailable"))return new(source,sample.At,"unavailable","collector_unavailable");
            if(count==0 && sample.Value.Processes.Count==0)
                return incomplete?new(source,sample.At,"unavailable","incomplete_sample"):new(source,sample.At,"available",null);
            return new(source,sample.At,"unknown","waiting_for_sample");
        }

        return measured<count||count!=sample.Value.Processes.Count||incomplete||denied
            ?new(source,sample.At,"partial",denied?"access_denied":"incomplete_sample")
            :new(source,sample.At,"available",null);
    }

    private static ViewSystemLifecycleEvent? ProjectLifecycle(SystemTelemetry? telemetry, DateTimeOffset now)
    {
        if (telemetry?.LastLifecycleEvent is not { } lifecycle
            || lifecycle.EventId <= 0
            || string.IsNullOrWhiteSpace(lifecycle.Provider)
            || lifecycle.OccurredAtUtc is { } occurred && occurred > now)
            return null;
        return new ViewSystemLifecycleEvent(
            lifecycle.EventId,
            SafeName(lifecycle.Provider),
            lifecycle.OccurredAtUtc);
    }

    private sealed record SourceSample<T>(T? Value,TelemetrySnapshot? Raw,DateTimeOffset? At,string Status,string? Reason,string[] Warnings)
        where T:class
    {
        public bool HasWarning(string code)=>Warnings.Contains(code,StringComparer.Ordinal);
        public ViewDataState Describe(string source)=>new(source,At,Status,Reason);
    }
    private static DiskTelemetry? ReadDiskPayload(TelemetrySnapshot sample)
    {
        if(sample.PayloadSchemaVersion!=1)return null;
        try
        {
            using var doc=JsonDocument.Parse(sample.PayloadJson);
            var root=doc.RootElement;
            if(root.GetProperty("CollectorId").GetString()!="disk"||root.GetProperty("Status").GetInt32() is not (0 or 1))
                return null;
            var value=root.GetProperty("Value");
            var volumes=value.GetProperty("Volumes").Deserialize<DiskVolumeTelemetry[]>();
            var health=ParseDiskHealth(value);
            return volumes is null ? null : new DiskTelemetry(volumes,null,health.Rows) { HealthCoverage = health.Coverage };
        }
        catch(Exception error) when(error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException){return null;}
    }
    private static ViewDataState DescribeDiskHealth(SourceSample<DiskTelemetry> sample,DateTimeOffset nowUtc)
    {
        if(sample.Value is null)return new("disk.health",sample.At,sample.Status,sample.Reason);
        var invalid=HasInvalidDiskHealthPayload(sample.Raw);
        var usable=sample.Value.Health.Any(x=>x.Status is "FailurePredicted" or "NoFailurePredicted");
        if(invalid)
            return new("disk.health",sample.At,usable?"partial":"unavailable",
                usable?"incomplete_sample":"invalid_sample");
        var coverage=sample.Value.HealthCoverage;
        if(coverage is null)
            return new("disk.health",sample.At,"unavailable","coverage_metadata_unavailable");
        if(coverage.Source!=DiskHealthCoverage.StoragePredictFailureSource
            ||coverage.Status is not (DiskHealthCoverage.DeviceScoped or DiskHealthCoverage.Unavailable))
            return new("disk.health",coverage.CompletedAtUtc??sample.At,"unavailable","invalid_sample");
        if(coverage.Status==DiskHealthCoverage.Unavailable)
            return new("disk.health",coverage.CompletedAtUtc??sample.At,"unavailable",
                coverage.Reason is DiskHealthCoverage.ReadTimeout or DiskHealthCoverage.NoSupportedResponses or DiskHealthCoverage.NoResponsesAccessDenied
                    ?coverage.Reason:"smart_health_unavailable");
        if(coverage.Reason!=DiskHealthCoverage.BoundedIndexScan
            ||coverage.CompletedAtUtc is not {} completedAtUtc
            ||coverage.RequestedAtUtc>completedAtUtc
            ||coverage.CandidateIndexesChecked!=DiskHealthCoverage.CandidateIndexLimit
            ||coverage.DevicesResponded!=sample.Value.Health.Count
            ||sample.Value.Health.Count==0)
            return new("disk.health",coverage.CompletedAtUtc??sample.At,"partial","incomplete_sample");
        if(completedAtUtc>nowUtc)
            return new("disk.health",completedAtUtc,"unavailable","invalid_sample");
        if(nowUtc-completedAtUtc>DiskHealthCoverage.MaximumAge)
            return new("disk.health",completedAtUtc,"stale","stale_sample");
        if(sample.Value.Health.Any(row=>row.ObservedAtUtc is not {} observedAtUtc
            ||observedAtUtc<coverage.RequestedAtUtc
            ||observedAtUtc>completedAtUtc
            ||observedAtUtc>nowUtc))
            return new("disk.health",completedAtUtc,"partial","incomplete_sample");
        return new("disk.health",completedAtUtc,"available",null);
    }
    private static IReadOnlyList<ViewDiskHealth> ProjectDiskHealth(IReadOnlyList<DiskHealthTelemetry>? health)
        =>health?.Where(ValidDiskHealth).Take(64).Select(x=>new ViewDiskHealth(x.DeviceId,x.Status,x.FailureCode)
            { ObservedAtUtc=x.ObservedAtUtc }).ToArray()??[];
    private static bool ValidDiskHealth(DiskHealthTelemetry value)
        =>value.DeviceId.StartsWith("PhysicalDrive",StringComparison.Ordinal)
            &&IsCanonicalPhysicalDrive(value.DeviceId)
            &&value.Status is "FailurePredicted" or "NoFailurePredicted" or "DeviceUnavailable"
            &&(value.Status=="FailurePredicted"
                ?value.FailureCode=="smart_failure_predicted"
                :value.FailureCode is null);
    private static bool IsCanonicalPhysicalDrive(string value)
    {
        if(!value.StartsWith("PhysicalDrive",StringComparison.Ordinal))return false;
        var suffix=value["PhysicalDrive".Length..];
        return suffix.Length is 1 or 2
            &&suffix.All(char.IsAsciiDigit)
            &&(suffix.Length==1||suffix[0]!='0')
            &&int.TryParse(suffix,out var index)&&index is >=0 and <64;
    }
    private sealed record DiskHealthRead(IReadOnlyList<DiskHealthTelemetry> Rows,DiskHealthCoverage? Coverage,bool Invalid);
    private static DiskHealthRead ParseDiskHealth(JsonElement value)
    {
        DiskHealthCoverage? coverage=null;
        var invalid=false;
        if(value.TryGetProperty("HealthCoverage",out var coverageElement))
        {
            if(coverageElement.ValueKind!=JsonValueKind.Object)invalid=true;
            else
            {
                try { coverage=coverageElement.Deserialize<DiskHealthCoverage>(); }
                catch(JsonException) { invalid=true; }
            }
        }
        if(!value.TryGetProperty("Health",out var health))return new([],coverage,invalid);
        if(health.ValueKind!=JsonValueKind.Array)return new([],coverage,true);
        var candidates=new List<DiskHealthTelemetry>(Math.Min(64,health.GetArrayLength()));
        invalid|=health.GetArrayLength()>64;
        foreach(var item in health.EnumerateArray())
        {
            if(item.ValueKind!=JsonValueKind.Object
                ||!item.TryGetProperty("DeviceId",out var device)||device.ValueKind!=JsonValueKind.String
                ||!item.TryGetProperty("Status",out var status)||status.ValueKind!=JsonValueKind.String)
            {
                invalid=true;
                continue;
            }
            var hasFailureCode=item.TryGetProperty("FailureCode",out var code);
            if(hasFailureCode&&code.ValueKind is not (JsonValueKind.Null or JsonValueKind.String))
            {
                invalid=true;
                continue;
            }
            var failureCode=hasFailureCode&&code.ValueKind==JsonValueKind.String?code.GetString():null;
            DateTimeOffset? observedAtUtc=null;
            if(item.TryGetProperty("ObservedAtUtc",out var observed))
            {
                if(observed.ValueKind==JsonValueKind.String&&observed.TryGetDateTimeOffset(out var parsedAt))observedAtUtc=parsedAt;
                else if(observed.ValueKind!=JsonValueKind.Null)invalid=true;
            }
            var row=new DiskHealthTelemetry(device.GetString()!,status.GetString()!,failureCode) { ObservedAtUtc=observedAtUtc };
            if(!ValidDiskHealth(row))
            {
                invalid=true;
                continue;
            }
            candidates.Add(row);
        }
        var conflicts=candidates.GroupBy(x=>x.DeviceId,StringComparer.Ordinal)
            .Where(group=>group.Select(x=>(x.Status,x.FailureCode)).Distinct().Count()>1)
            .Select(group=>group.Key).ToHashSet(StringComparer.Ordinal);
        var duplicate=candidates.GroupBy(x=>x.DeviceId,StringComparer.Ordinal).Any(group=>group.Count()>1);
        invalid|=duplicate;
        var rows=candidates.Where(x=>!conflicts.Contains(x.DeviceId))
            .GroupBy(x=>x.DeviceId,StringComparer.Ordinal).Select(group=>group.First()).Take(64).ToArray();
        return new(rows,coverage,invalid);
    }
    private static bool HasInvalidDiskHealthPayload(TelemetrySnapshot? sample)
    {
        if(sample is null)return false;
        try
        {
            using var doc=JsonDocument.Parse(sample.PayloadJson);
            var value=doc.RootElement.GetProperty("Value");
            return ParseDiskHealth(value).Invalid;
        }
        catch(Exception error) when(error is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return true;
        }
    }
    private static ViewProductServiceStates ProjectProductServiceStates(SourceSample<ProcessServiceTelemetry> sample)
    {
        const string source = ServiceStateCoverage.ServiceControllerSource;
        ViewProductServiceStates WithoutStates(string status, string? reason) =>
            new(new(source, sample.At, status, reason), null, null);

        if (sample.Value is null)
            return WithoutStates(sample.Status, sample.Reason);

        var coverage = sample.Value.ServiceCoverage;
        var services = sample.Value.Services;
        if (coverage is null)
            return WithoutStates("unknown", "missing_sample");
        if (coverage.Source != source || coverage.SampledAtUtc != sample.At
            || services is null || coverage.ServicesEnumerated != services.Count
            || services.Count > WindowsProcessServicesCollector.MaximumServices)
            return WithoutStates("unknown", "invalid_sample");
        if (coverage.Reason == "service_catalog_access_denied" || sample.HasWarning("service_catalog_access_denied"))
            return WithoutStates("access_denied", "access_denied");
        if (coverage.Reason == "service_catalog_unavailable" || sample.HasWarning("service_catalog_unavailable"))
            return WithoutStates("unavailable", "collector_unavailable");
        if (!coverage.CatalogComplete || coverage.Reason is not null
            || sample.HasWarning("service_list_truncated") || sample.HasWarning("some_service_states_unavailable"))
            return WithoutStates("unknown", "incomplete_sample");

        HostServiceStatus? service = null;
        HostServiceStatus? helper = null;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in services)
        {
            if (row is null || string.IsNullOrWhiteSpace(row.ServiceName) || !names.Add(row.ServiceName)
                || row.Status == HostServiceStatus.Unknown || !Enum.IsDefined(row.Status))
                return WithoutStates("unknown", "invalid_sample");

            if (StringComparer.OrdinalIgnoreCase.Equals(row.ServiceName, ViewProductServiceStates.ServiceName))
                service = row.Status;
            else if (StringComparer.OrdinalIgnoreCase.Equals(row.ServiceName, ViewProductServiceStates.HelperName))
                helper = row.Status;
        }

        return new(new(source, sample.At, "available", null), service, helper);
    }

    private static byte[] ReplyOverview(DashboardSnapshot snapshot)
    {
        var bytes=AdminProtocol.TryReply(true,"overview",snapshot);
        if(bytes is not null)return bytes;
        // Missing optional printer readiness is an explicit denial at the Desktop.
        // Never sacrifice the old overview payload to carry this optional field.
        snapshot=snapshot with { PrinterControlReady=null, AutomationReadOnlyEvidenceReady=null };
        bytes=AdminProtocol.TryReply(true,"overview",snapshot);
        if(bytes is not null)return bytes;
        // Preserve the pre-existing overview payload and fallback order if these optional states do not fit.
        snapshot=snapshot with { ProductServiceStates=null };
        bytes=AdminProtocol.TryReply(true,"overview",snapshot);
        if(bytes is not null)return bytes;
        // The optional extension must never make an otherwise valid legacy-sized
        // overview exceed the existing 16 KiB helper frame.
        bytes=AdminProtocol.TryReply(true,"overview",snapshot with { PhysicalMemory=null });
        if(bytes is not null)return bytes;
        return AdminProtocol.Reply(true,"overview",snapshot with { PhysicalMemory=null,DiskHealth=null,DiskHealthState=null});
    }

    private static ViewPhysicalMemory? ProjectPhysicalMemory(SourceSample<CpuMemoryTelemetry> source,
        (ViewMetric? Point,ViewDataState State) memory)
    {
        var value=source.Value;
        var total=value?.TotalPhysicalMemoryBytes;
        var available=value?.AvailablePhysicalMemoryBytes;
        var at=source.At;
        if(value is null || total is not > 0 || available is not >= 0 || available.Value>total.Value
            || at is not { } observedAt || memory.Point?.AtUtc!=observedAt || memory.State.AtUtc!=observedAt
            || memory.State.Status is not ("available" or "partial")) return null;
        return new(total.Value,available.Value,observedAt);
    }

    private static T? ReadPayload<T>(TelemetrySnapshot snapshot) where T:class
    {
        if(snapshot.PayloadSchemaVersion!=1)return null;
        try
        {
            using var doc=JsonDocument.Parse(snapshot.PayloadJson);
            var root=doc.RootElement;
            if(root.GetProperty("CollectorId").GetString()!=snapshot.CollectorId
                ||root.GetProperty("Status").GetInt32() is not (0 or 1))return null;
            return root.GetProperty("Value").Deserialize<T>();
        }
        catch(Exception error) when(error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException){return null;}
    }
    private async ValueTask<ViewIncident[]> Heads(CancellationToken token)
        =>(await store.ReadIncidentSummariesAsync(20,token)).Select(Project).ToArray();
    private static ViewIncident Project(Incident x)=>new(x.IncidentId,x.State.ToString(),SafeCause(x.LatestDiagnosis.ProbableRootCause.Code),
        x.LatestDiagnosis.Confidence,x.LatestDiagnosis.Severity.ToString(),x.LatestDiagnosis.ObservedAtUtc,x.RecurrenceCount)
        {
            AffectedService=SafeAffectedService(x.LatestDiagnosis.ProbableRootCause.Code,x.LatestDiagnosis.ProbableRootCause.Subject),
            AffectedDisk=SafeAffectedDisk(x.LatestDiagnosis.ProbableRootCause.Code,x.LatestDiagnosis.ProbableRootCause.Subject),
            OccurrenceStartedAtUtc=x.OccurrenceStartedAtUtc,
            ResolvedAtUtc=x.ResolvedAtUtc,
            RecoveryDurationSeconds=x.RecoveryDuration is { } duration
                ? duration.TotalSeconds : null
        };
    private static bool ValidDrive(string? name)=>name is {Length:2 or 3} && char.IsAsciiLetter(name[0]) && name[1]==':' && (name.Length==2||name[2]=='\\');
    private static string SafeName(string value)=>new(value.Take(64).Select(c=>char.IsAsciiLetterOrDigit(c)||c is '.' or '-' or '_'?c:'_').ToArray());
    private static bool IsCrash(string value)=>value=="windows_bugcheck"||value.StartsWith("bugcheck_",StringComparison.Ordinal);
    private static string? SafeAffectedService(string code,string? subject)
        => code is "service_stopped" or "service_crash"
            && subject is {Length:>0 and <=128}
            && subject.All(character=>char.IsAsciiLetterOrDigit(character)||character is '.' or '_' or '-')
                ?subject:null;
    private static string? SafeAffectedDisk(string code,string? subject)
        =>code=="disk_failure_predicted"&&subject is not null&&IsCanonicalPhysicalDrive(subject)?subject:null;
    private static ProcessCpuContributorEvidenceDetail? SafeProcessCpuContributor(
        ProcessCpuContributorEvidenceDetail? value,
        string source,
        double? numericValue,
        DateTimeOffset evidenceAtUtc,
        DateTimeOffset diagnosisAtUtc,
        DateTimeOffset nowUtc)
    {
        var name = value?.ProcessName;
        if (value is null
            || source != "process.cpu.concurrent_contributor"
            || value.Source != ProcessCpuCoverage.WindowsProcessCpuSource
            || value.ProcessSnapshotStatus != "available"
            || value.ProcessId <= 0
            || name is not { Length: > 0 and <= 64 }
            || !name.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-')
            || value.ProcessStartedAtUtc <= DateTimeOffset.MinValue
            || value.ProcessStartedAtUtc > value.CpuIntervalFromUtc
            || value.CpuIntervalFromUtc >= value.CpuIntervalThroughUtc
            || value.CpuIntervalThroughUtc - value.CpuIntervalFromUtc > ProcessCpuCoverage.MaximumInterval
            || value.CpuIntervalThroughUtc < value.ProcessSnapshotStartedAtUtc
            || value.CpuIntervalThroughUtc > value.ProcessSnapshotCompletedAtUtc
            || value.ProcessSnapshotCompletedAtUtc - value.CpuIntervalThroughUtc > ProcessCpuCoverage.MaximumAge
            || value.ProcessSnapshotStartedAtUtc > value.ProcessSnapshotCompletedAtUtc
            || value.ProcessSnapshotCompletedAtUtc > diagnosisAtUtc
            || value.ProcessSnapshotCompletedAtUtc > nowUtc
            || diagnosisAtUtc - value.ProcessSnapshotCompletedAtUtc > ProcessCpuCoverage.MaximumAge
            || value.ProcessesEnumerated is < 1 or > 4096
            || value.CpuIntervalsMeasured is < 1 or > 4096
            || value.CpuIntervalsMeasured > value.ProcessesEnumerated
            || !double.IsFinite(value.CpuUsagePercent)
            || value.CpuUsagePercent is <= 0 or > 100
            || numericValue is not { } numeric
            || !double.IsFinite(numeric)
            || Math.Abs(numeric - value.CpuUsagePercent) > 0.000001
            || evidenceAtUtc != value.CpuIntervalThroughUtc
            || value.CpuIntervalThroughUtc > diagnosisAtUtc)
            return null;

        return value with { ProcessName = name };
    }

    private static ViewWerEvent? SafeWerEventEvidence(DiagnosticEvidence evidence, Incident incident)
    {
        var reference = evidence.WerEvent;
        if (reference is null || evidence.Source != "eventlog.bugcheck" || !reference.IsValid()
            || evidence.ObservedAtUtc.ToUniversalTime() != reference.OccurredAtUtc.ToUniversalTime())
            return null;

        // Only snapshots that stored this exact evidence may supply the linked row.
        // A later telemetry sample can omit an older row; search the bounded history
        // instead of letting that newer partial/empty sample hide the saved record.
        EventLogEntryMetadata? entry = null;
        foreach (var snapshot in incident.Snapshots.Where(item => item.DiagnosticEvidence.Any(saved =>
                     saved.EvidenceId == evidence.EvidenceId && saved.WerEvent == reference)))
        {
            var matches = snapshot.EventLog?.Events?.Where(reference.Matches).Take(2).ToArray() ?? [];
            if (matches.Length > 1) return null;
            if (matches.Length == 0) continue;
            if (entry is not null && (matches[0].BugCheckCode != entry.BugCheckCode
                    || !string.Equals(matches[0].CrashDumpFileName, entry.CrashDumpFileName, StringComparison.Ordinal)
                    || !(matches[0].BugCheckParameters ?? []).SequenceEqual(entry.BugCheckParameters ?? [])))
                return null;
            entry ??= matches[0];
        }
        if (entry is null) return null;

        if (entry.RecordId is not { } recordId || entry.OccurredAtUtc is not { } occurredAt)
            return null;
        if (evidence.NumericValue is { } numeric)
        {
            if (!double.IsFinite(numeric) || numeric < 0 || numeric > uint.MaxValue
                || Math.Truncate(numeric) != numeric || entry.BugCheckCode != (uint)numeric)
                return null;
        }
        else if (entry.BugCheckCode is not null)
        {
            return null;
        }

        return new ViewWerEvent(entry.EventId, recordId, occurredAt, entry.BugCheckCode,
            SafeDump(entry.CrashDumpFileName), "System", "Microsoft-Windows-WER-SystemErrorReporting",
            entry.BugCheckParameters?.Take(4).ToArray() ?? []);
    }

    private static ViewSavedWindowsEvent? SafeSavedWindowsEventEvidence(DiagnosticEvidence evidence, Incident incident)
    {
        var reference = evidence.SavedWindowsEvent;
        if (reference is null || !reference.IsValid()
            || evidence.Source != (reference.EventId == 18 ? "eventlog.whea" : "eventlog.unexpected-shutdown")
            || evidence.ObservedAtUtc.ToUniversalTime() != reference.OccurredAtUtc.ToUniversalTime())
            return null;

        EventLogEntryMetadata? entry = null;
        foreach (var snapshot in incident.Snapshots.Where(item => item.DiagnosticEvidence.Any(saved =>
                     saved.EvidenceId == evidence.EvidenceId && saved.SavedWindowsEvent == reference)))
        {
            var matches = snapshot.EventLog?.Events?.Where(reference.Matches).Take(2).ToArray() ?? [];
            if (matches.Length > 1) return null;
            if (matches.Length == 0) continue;
            if (entry is not null) return null;
            entry = matches[0];
        }
        if (entry?.RecordId is not { } recordId || entry.OccurredAtUtc is not { } occurredAt)
            return null;

        return new ViewSavedWindowsEvent(entry.EventId, recordId, occurredAt, "System", entry.Provider);
    }

    private static string SafeCause(string value)=>value is "cpu_host_saturation" or "cpu_process_saturation" or "memory_pressure" or "disk_capacity"
        or "disk_failure_predicted"
        or "service_stopped" or "service_crash" or "windows_bugcheck" or "bugcheck_irql_not_less_or_equal"
        or "device_health_problem" or "defender_protection_limited" or "secure_boot_not_enabled" or "firewall_profile_disabled"
        or "unexpected_shutdown_event"
        or "whea_event_recorded"
        or "gateway_failure" or "dns_failure" or "internet_connectivity_failure"
        or "gateway_unreachable" or "dns_resolution_failure" or "internet_unreachable" or "network_unavailable"?value:"other_diagnosis";
    private static string SafeSource(string value)=>value=="defender.protection"?"defender.protection":
        value=="secure_boot.status"?"secure_boot_status":
        value is "firewall.profile.domain" or "firewall.profile.private" or "firewall.profile.public"?value:
        value=="device_health.pnp"?"device_health_summary":
        value=="device_health.pnp.finding"?"device_health_finding":
        value.StartsWith("eventlog",StringComparison.Ordinal)?"eventlog":
        value.StartsWith("cpu",StringComparison.Ordinal)?"cpu":value.StartsWith("memory",StringComparison.Ordinal)?"memory":
        value.StartsWith("disk",StringComparison.Ordinal)?"disk":value.StartsWith("service",StringComparison.Ordinal)?"service":"diagnostic";
    private static DeviceHealthEvidenceDetail? SafeDeviceHealthEvidence(DeviceHealthEvidenceDetail? value)
    {
        if (value is null) return null;
        var coverage = value.CoverageStatus is "available" or "partial" ? value.CoverageStatus : "unknown";
        var reason = value.CoverageReason is { Length: > 0 and <= 64 } code
            && code.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-') ? code : null;
        var enumerated = Math.Clamp(value.Enumerated, 0, 1024);
        var checkedCount = Math.Clamp(value.Checked, 0, enumerated);
        return new DeviceHealthEvidenceDetail(coverage, reason, checkedCount, enumerated,
            SafeDeviceHealthName(value.DeviceName), value.DeviceClass, value.ProblemCode,
            IsSafeDeviceReference(value.DeviceReference) ? value.DeviceReference : null,
            value.FindingState == "unhealthy" ? value.FindingState : null,
            value.IdentityStatus is "identified" or "unknown" ? value.IdentityStatus : "unknown");
    }

    private static DefenderStatusEvidence? SafeDefenderStatusEvidence(DefenderStatusEvidence? value)
    {
        if (value is null
            || value.Source != DefenderStatusEvidence.WindowsWmiSource
            || value.State != "partial"
            || value.Reason != "protection_not_enabled"
            || value.RunningMode != "active"
            || value.AntimalwareServiceEnabled is not true
            || value.ObservedAtUtc is null
            || (value.RealTimeProtectionEnabled is not false && value.OnAccessProtectionEnabled is not false))
            return null;

        return value with { };
    }

    private static SecureBootStatusEvidence? SafeSecureBootStatusEvidence(SecureBootStatusEvidence? value)
    {
        if (value is null
            || value.Source != SecureBootStatusEvidence.RegistrySource
            || value.State != "available"
            || value.Reason is not null
            || value.ObservedAtUtc is null
            || value.Capable is not true
            || value.Enabled is not false)
            return null;

        return value with { };
    }

    private static FirewallPostureEvidence? SafeFirewallPostureEvidence(string evidenceSource,
        FirewallPostureEvidence? value, ProbableRootCause rootCause, DateTimeOffset evidenceAtUtc,
        DateTimeOffset nowUtc)
    {
        if (value is null
            || rootCause.Code != "firewall_profile_disabled"
            || !string.Equals(rootCause.Subject, value.Profile, StringComparison.Ordinal)
            || !string.Equals(evidenceSource, $"firewall.profile.{value.Profile}", StringComparison.Ordinal)
            || FirewallPostureEvidence.ProfileFlag(value.Profile) is not { } profileFlag
            || value.Source != FirewallPostureEvidence.LocalSettingsSource
            || value.Scope != FirewallPostureEvidence.LocalSettingsScope
            || value.ObservedAtUtc is not { } atUtc
            || atUtc != evidenceAtUtc
            || atUtc > nowUtc
            || value.ActiveProfileMask is not { } mask
            || mask <= 0
            || (mask & ~FirewallPostureEvidence.KnownProfileMask) != 0
            || (mask & profileFlag) == 0
            || value.ProfileState != "available"
            || value.ProfileReason is not null
            || value.LocalEnabled is not false
            || !(value.State == "available" && value.Reason is null
                || value.State == "partial" && value.Reason == "profile_read_incomplete"))
            return null;

        return value with { };
    }

    private static DiskHealthEvidenceDetail? SafeDiskHealthEvidence(DiskHealthEvidenceDetail? value,DateTimeOffset nowUtc)
    {
        if(value is null
            ||value.Source!=DiskHealthCoverage.StoragePredictFailureSource
            ||!IsCanonicalPhysicalDrive(value.DeviceId)
            ||value.Status!="FailurePredicted"
            ||value.FailureCode!="smart_failure_predicted"
            ||value.CoverageStatus!=DiskHealthCoverage.DeviceScoped
            ||value.CoverageReason!=DiskHealthCoverage.BoundedIndexScan
            ||value.CandidateIndexesChecked!=DiskHealthCoverage.CandidateIndexLimit
            ||value.DevicesResponded is <1 or >DiskHealthCoverage.CandidateIndexLimit
            ||value.RequestedAtUtc>value.DeviceObservedAtUtc
            ||value.DeviceObservedAtUtc>value.CompletedAtUtc
            ||value.CompletedAtUtc>nowUtc
            ||value.CompletedAtUtc-value.DeviceObservedAtUtc>DiskHealthCoverage.MaximumAge)
            return null;

        return value with { };
    }
    private static string? SafeDeviceHealthName(string? value)
    {
        if (value is not { Length: > 0 and <= 512 }) return null;
        var result = new System.Text.StringBuilder(Math.Min(value.Length, 128));
        var runes = 0;
        var space = false;
        foreach (var rune in value.EnumerateRunes())
        {
            var category = System.Text.Rune.GetUnicodeCategory(rune);
            if (System.Text.Rune.IsWhiteSpace(rune) || category is System.Globalization.UnicodeCategory.Control
                or System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator)
            {
                if (result.Length > 0) space = true;
                continue;
            }
            if (runes >= 128) break;
            if (space)
            {
                result.Append(' ');
                runes++;
                space = false;
                if (runes >= 128) break;
            }
            result.Append(rune.ToString());
            runes++;
        }
        return result.Length == 0 ? null : result.ToString();
    }
    private static bool IsSafeDeviceReference(string? value)=>value is { Length:36 }
        && value.StartsWith("pnp-",StringComparison.Ordinal) && value.AsSpan(4).ToString().All(Uri.IsHexDigit);
    private static string? SafeDump(string? value)=>value is not null && value.Length<=64 && value.EndsWith(".dmp",StringComparison.OrdinalIgnoreCase)
        && value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '.' or '-' or '_')?value:null;
}
public sealed record DashboardDispatchDiagnostic(string Stage,string Kind,long ElapsedMilliseconds);
