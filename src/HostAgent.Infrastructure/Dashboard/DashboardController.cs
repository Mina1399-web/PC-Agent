using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Incidents;
using System.Text.Json;
using System.Threading;
using HostAgent.Infrastructure.Pipes;
namespace HostAgent.Infrastructure.Dashboard;

public sealed record DashboardControllerContext(
    DashboardSnapshot? Snapshot, string State, long SnapshotGeneration, long StateGeneration);

public sealed class DashboardController(Func<byte[],CancellationToken,ValueTask<byte[]>> send)
{
    private readonly object _refreshGate = new();
    private long _refreshRequestVersion;
    private long _processLoadRequestVersion;
    private long _contextGeneration;
    private DashboardControllerContext _currentContext = new(null, "disconnected", 0, 0);
    public ViewProcessLoad? ProcessLoad {get;private set;}
    public DashboardControllerContext CurrentContext => Volatile.Read(ref _currentContext);
    public DashboardSnapshot? Snapshot => CurrentContext.Snapshot;
    public string State => CurrentContext.State;
    private TaskCompletionSource<bool>? _latestRefreshCompletion;
    private enum RefreshDisposition { Fresh, NotApproved, Superseded }
    private sealed record RefreshResult(long Version, RefreshDisposition Disposition);

    public async ValueTask RefreshAsync(CancellationToken token) =>
        _ = await RefreshCoreAsync(token);

    // Every refresh has its own completion and the newest request alone may
    // publish. An older response cannot make an action eligible again.
    private async Task<RefreshResult> RefreshCoreAsync(CancellationToken token)
    {
        long requestVersion;
        TaskCompletionSource<bool> completion;
        lock (_refreshGate)
        {
            _latestRefreshCompletion?.TrySetResult(false);
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _latestRefreshCompletion = completion;
            requestVersion = ++_refreshRequestVersion;
            _processLoadRequestVersion++;
            PublishContext(null, "disconnected");
        }
        try
        {
            token.ThrowIfCancellationRequested();
            var value = await ReadAsync<DashboardSnapshot>("overview", new {}, token);
            lock (_refreshGate)
            {
                if (requestVersion != _refreshRequestVersion) return new(requestVersion, RefreshDisposition.Superseded);
                token.ThrowIfCancellationRequested();
                if (value is null) { ProcessLoad = null; return new(requestVersion, RefreshDisposition.NotApproved); }
                if (!ViewFreshness.IsFresh(value.GeneratedAtUtc, DateTimeOffset.UtcNow))
                {
                    ProcessLoad = null;
                    PublishContext(null, "stale");
                    return new(requestVersion, RefreshDisposition.NotApproved);
                }
                if (value.Mode is not ("Shadow" or "Confirmation") || value.Disks is null || value.Incidents is null || value.Health is null
                    || value.RecentCpu is null || value.RecentMemory is null || value.Processes is null || value.Services is null)
                {
                    ProcessLoad = null;
                    return new(requestVersion, RefreshDisposition.NotApproved);
                }
                PublishContext(value, "connected");
                return new(requestVersion, IsApproved(value) ? RefreshDisposition.Fresh : RefreshDisposition.NotApproved);
            }
        }
        finally
        {
            lock (_refreshGate)
                completion.TrySetResult(requestVersion == _refreshRequestVersion);
        }
    }

    // A maintenance authorization read may be superseded by ordinary UI polling.
    // Wait for that newer request once, without issuing another read or retrying
    // any mutation. A newer loss of availability, stale data or denial is final.
    internal ValueTask<DashboardSnapshot?> ReadFreshMaintenanceSnapshotAsync(CancellationToken token) =>
        ReadFreshMaintenanceSnapshotAsync(TimeSpan.FromSeconds(5), token);

    internal async ValueTask<DashboardSnapshot?> ReadFreshMaintenanceSnapshotAsync(TimeSpan timeout, CancellationToken token) =>
        (await ReadFreshMaintenanceContextAsync(timeout, token))?.Snapshot;

    internal ValueTask<DashboardControllerContext?> ReadFreshMaintenanceContextAsync(CancellationToken token) =>
        ReadFreshMaintenanceContextAsync(TimeSpan.FromSeconds(5), token);

    private async ValueTask<DashboardControllerContext?> ReadFreshMaintenanceContextAsync(TimeSpan timeout, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            var result = await RefreshCoreAsync(deadline.Token).WaitAsync(deadline.Token);
            if (result.Disposition == RefreshDisposition.NotApproved) return null;
            Task<bool>? latestCompletion;
            long latestVersion;
            lock (_refreshGate)
            {
                deadline.Token.ThrowIfCancellationRequested();
                latestVersion = _refreshRequestVersion;
                if (result.Version == latestVersion) return FreshApprovedContext();
                latestCompletion = _latestRefreshCompletion?.Task;
            }
            if (latestCompletion is null || !await latestCompletion.WaitAsync(deadline.Token)) return null;
            lock (_refreshGate)
            {
                deadline.Token.ThrowIfCancellationRequested();
                return latestVersion == _refreshRequestVersion ? FreshApprovedContext() : null;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return null;
        }
    }

    private DashboardControllerContext? FreshApprovedContext() =>
        CurrentContext is { State: "connected", Snapshot: { } snapshot } context
            && IsApproved(snapshot) && ViewFreshness.IsFresh(snapshot.GeneratedAtUtc, DateTimeOffset.UtcNow) ? context : null;

    // The local maintenance writer binds its last approval read to the exact
    // immutable publication. No newer refresh may invalidate it between the
    // generation check and synchronous durable intent/rename dispatch.
    internal bool TryDispatchMaintenance(DashboardControllerContext expected, CancellationToken token, Action dispatch)
    {
        lock (_refreshGate)
        {
            token.ThrowIfCancellationRequested();
            var current = FreshApprovedContext();
            if (current is null || !ReferenceEquals(current, expected) || current.StateGeneration != expected.StateGeneration
                || current.SnapshotGeneration != expected.SnapshotGeneration) return false;
            dispatch();
            return true;
        }
    }


    private static bool IsApproved(DashboardSnapshot snapshot) =>
        snapshot is { Mode: "Confirmation", ReadOnly: false, KillSwitch: false };
    private void PublishContext(DashboardSnapshot? snapshot, string state)
    {
        var generation = Interlocked.Increment(ref _contextGeneration);
        Volatile.Write(ref _currentContext, new DashboardControllerContext(snapshot, state, generation, generation));
    }
    public async ValueTask<bool> RefreshProcessLoadAsync(CancellationToken token)
    {
        if (Snapshot is not { } snapshot) return false;
        var version=++_processLoadRequestVersion;
        var value=await ReadAsync<ViewProcessLoad>("process-load",new{},token);
        if (version!=_processLoadRequestVersion || !ReferenceEquals(Snapshot,snapshot)) return false;
        ProcessLoad=value is { TopCpu.Count: <=10, TopRam.Count: <=10, CpuState: not null, RamState: not null }
            ? value : null;
        return true;
    }
    public async ValueTask<T?> ReadAsync<T>(string command,object body,CancellationToken token) where T:class
    {
        var outcome = await ReadOutcomeAsync<T>(command, body, token);
        return outcome.Value;
    }
    public async ValueTask<(T? Value, bool Failed)> ReadOutcomeAsync<T>(string command, object body, CancellationToken token) where T:class
    {
        try
        {
            var bytes=await send(ViewProtocol.Request(command,body),token);
            var maxBytes = command == "incident-page" ? ViewProtocol.MaximumIncidentPageBytes : HelperProtocol.MaximumFrameBytes;
            if(bytes.Length>maxBytes)return (null,true);
            using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=16});
            var root=doc.RootElement;HelperProtocol.Exact(root,"version","ok","code","data");
            if(root.GetProperty("version").GetInt32()!=1)return (null,true);
            if(!root.GetProperty("ok").GetBoolean() || root.GetProperty("code").GetString()!=command)
                return (null,false);
            var value=root.GetProperty("data").Deserialize<T>();
            return (value,value is null);
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
        catch{return (null,true);}
    }

    public async ValueTask<ViewIncidentPage?> ReadIncidentPageAsync(IncidentHistoryCursor? before, CancellationToken token)
    {
        var page = await ReadAsync<ViewIncidentPage>("incident-page", new
        {
            before = before is null ? null : new { createdAtUtcTicks = before.CreatedAtUtcTicks, incidentId = before.IncidentId }
        }, token);
        if (page?.Rows is not { Count: <= IncidentHistoryCursor.PageSize }) return null;

        var previous = before;
        foreach (var row in page.Rows)
        {
            if (row?.CreatedAtUtc is not { } created || row.UpdatedAtUtc is not { } updated || updated < created)
                return null;
            var cursor = new IncidentHistoryCursor(created.UtcTicks, row.Id);
            if (!cursor.IsValid() || previous is not null
                && (cursor.CreatedAtUtcTicks > previous.CreatedAtUtcTicks ||
                    cursor.CreatedAtUtcTicks == previous.CreatedAtUtcTicks &&
                    string.CompareOrdinal(cursor.IncidentId, previous.IncidentId) >= 0))
                return null;
            previous = cursor;
        }
        if (page.Next is not null && (page.Rows.Count != IncidentHistoryCursor.PageSize || page.Next != previous))
            return null;
        return page;
    }
    public static string Export(ViewIncidentDetail detail)=>JsonSerializer.Serialize(new{format=1,incident=detail.Incident,
        confidenceScope=detail.ConfidenceScope,evidence=detail.Evidence,truncated=detail.Truncated},new JsonSerializerOptions{WriteIndented=true});
}
