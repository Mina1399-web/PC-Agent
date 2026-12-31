using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Providers.Live;

// Inert source contract; no existing provider/UI registration. A future caller
// must use the authenticated interactive Desktop process and its actual live
// policy gate. The native interface is testable without running the spooler.
internal enum PrintJobPermissionStatus
{
    ReadyForConfirmation, ConfirmationRequired, Denied, StaleIdentity, Unavailable,
    NoChange, Busy, Cancelled, Uncertain, Verified
}
internal sealed record PrinterNativeJob(string Queue,int JobId,string Fingerprint,
    DateTimeOffset SubmittedAt,PrintJobState State);
internal enum PrintNativeWriteResult { Accepted, Denied, Uncertain }
internal interface IPrinterJobPermissionHandle:IDisposable
{
    PrinterNativeJob? Read();
    PrintNativeWriteResult Set(PrinterJobControlAction action);
}
internal readonly record struct PrinterJobHandleResult(IPrinterJobPermissionHandle? Handle,bool AccessDenied=false);
internal interface IPrinterJobPermissionNative
{
    string? InteractiveActor();
    string? ReadQueueFingerprint(string queue);
    PrinterJobHandleResult OpenJob(string queue,int jobId);
}

// Only the adapter creates/retains one prepared reference. The caller cannot
// fabricate authorization by providing a candidate preview or owner flag.
internal sealed record PrinterJobPermissionTicket(PrinterJobControlTarget Target,
    PrinterJobControlAction Action,DateTimeOffset ExpiresAtUtc);
internal sealed record PrinterJobPermissionResult(PrintJobPermissionStatus Status,
    PrinterJobPermissionTicket? Ticket=null,bool SystemMayHaveChanged=false);

internal sealed class PrinterJobPermissionContract
{
    private readonly IPrinterJobPermissionNative _native;
    private readonly Func<bool> _livePolicy;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _timeout;
    private readonly object _state=new();
    private bool _busy;
    private DateTimeOffset? _highWater;
    private PrinterJobPermissionTicket? _ticket;
    private string? _actor;
    internal static readonly TimeSpan TicketLifetime=TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SnapshotAge=TimeSpan.FromSeconds(30);

    internal PrinterJobPermissionContract(IPrinterJobPermissionNative native,Func<bool> livePolicy,
        TimeProvider? clock=null,TimeSpan? nativeTimeout=null)
    {
        _native=native??throw new ArgumentNullException(nameof(native));
        _livePolicy=livePolicy??throw new ArgumentNullException(nameof(livePolicy));
        _clock=clock??TimeProvider.System;
        _timeout=nativeTimeout??TimeSpan.FromSeconds(5);
        if(_timeout<=TimeSpan.Zero||_timeout>TimeSpan.FromSeconds(30))throw new ArgumentOutOfRangeException(nameof(nativeTimeout));
    }

    internal Task<PrinterJobPermissionResult> PrepareAsync(PrinterSnapshot? snapshot,PrinterJobControlTarget target,
        PrinterJobControlAction action,CancellationToken token)
    {
        lock(_state)
        {
            if(_busy)return Task.FromResult(new PrinterJobPermissionResult(PrintJobPermissionStatus.Busy));
            _ticket=null;_actor=null;
            if(token.IsCancellationRequested)return Task.FromResult(new PrinterJobPermissionResult(PrintJobPermissionStatus.Cancelled));
            if(!ReadClock(out var now))return Task.FromResult(new PrinterJobPermissionResult(PrintJobPermissionStatus.Unavailable));
            var preview=PrinterJobControlPreview.CreateForWindowsPermissionCandidate(snapshot,target,action,now,SnapshotAge);
            if(preview.Status!=PrinterJobControlPreviewStatus.Ready)
                return Task.FromResult(new PrinterJobPermissionResult(preview.Status==PrinterJobControlPreviewStatus.NoChange
                    ?PrintJobPermissionStatus.NoChange:PrintJobPermissionStatus.StaleIdentity));
            if(!WinspoolJobPermissionNative.ValidQueueName(target.PrinterStableId))return Task.FromResult(new PrinterJobPermissionResult(PrintJobPermissionStatus.StaleIdentity));
            _busy=true;
        }
        return RunAsync(fence=>PrepareCore(target,action,snapshot!.MeasuredAt,fence),token);
    }

    internal Task<PrinterJobPermissionResult> ExecuteAsync(PrinterJobPermissionTicket ticket,bool confirmed,CancellationToken token)
    {
        string actor;
        lock(_state)
        {
            if(_busy)return Task.FromResult(new PrinterJobPermissionResult(PrintJobPermissionStatus.Busy));
            if(!ReferenceEquals(ticket,_ticket)||ticket is null||_actor is null)
                return Task.FromResult(new PrinterJobPermissionResult(PrintJobPermissionStatus.Denied));
            actor=_actor;_ticket=null;_actor=null; // one attempt, even declined or timed out
            if(!confirmed)return Task.FromResult(new PrinterJobPermissionResult(PrintJobPermissionStatus.ConfirmationRequired));
            if(token.IsCancellationRequested)return Task.FromResult(new PrinterJobPermissionResult(PrintJobPermissionStatus.Cancelled));
            if(!ReadClock(out var now)||now>=ticket.ExpiresAtUtc)
                return Task.FromResult(new PrinterJobPermissionResult(PrintJobPermissionStatus.StaleIdentity));
            _busy=true;
        }
        return RunAsync(fence=>ExecuteCore(ticket,actor,fence),token);
    }

    private PrinterJobPermissionResult PrepareCore(PrinterJobControlTarget target,PrinterJobControlAction action,
        DateTimeOffset measuredAt,DeadlineFence fence)
    {
        if(fence.Stopped||!PolicyAllows())return new(PrintJobPermissionStatus.Denied);
        var actor=_native.InteractiveActor();
        if(string.IsNullOrWhiteSpace(actor))return new(PrintJobPermissionStatus.Denied);
        if(!QueueMatches(target)||fence.Stopped)return new(PrintJobPermissionStatus.StaleIdentity);
        var opened=_native.OpenJob(target.PrinterStableId!,target.JobId);
        using var handle=opened.Handle;
        if(handle is null)return new(opened.AccessDenied?PrintJobPermissionStatus.Denied:PrintJobPermissionStatus.Unavailable);
        var job=handle.Read();
        if(!Matches(target,job)||!ActionValid(action,job!.State))return new(PrintJobPermissionStatus.StaleIdentity);
        if(!QueueMatches(target)||!string.Equals(actor,_native.InteractiveActor(),StringComparison.Ordinal)||
            !PolicyAllows()||fence.Stopped)return new(PrintJobPermissionStatus.Denied);
        lock(_state)
        {
            if(!ReadClock(out var now)||now<measuredAt||now-measuredAt>SnapshotAge||!fence.TryPublish())
                return new(PrintJobPermissionStatus.Unavailable);
            var ticket=new PrinterJobPermissionTicket(target,action,now+TicketLifetime);
            _ticket=ticket;_actor=actor;
            return new(PrintJobPermissionStatus.ReadyForConfirmation,ticket);
        }
    }

    private PrinterJobPermissionResult ExecuteCore(PrinterJobPermissionTicket ticket,string actor,DeadlineFence fence)
    {
        var target=ticket.Target;
        if(fence.Stopped||!ActorAndPolicyMatch(actor))return new(PrintJobPermissionStatus.Denied);
        if(!QueueMatches(target))return new(PrintJobPermissionStatus.StaleIdentity);
        var opened=_native.OpenJob(target.PrinterStableId!,target.JobId);
        using var handle=opened.Handle;
        if(handle is null)return new(opened.AccessDenied?PrintJobPermissionStatus.Denied:PrintJobPermissionStatus.Unavailable);
        var job=handle.Read();
        if(!Matches(target,job)||!ActionValid(ticket.Action,job!.State))return new(PrintJobPermissionStatus.StaleIdentity);
        if(!QueueMatches(target)||!ActorAndPolicyMatch(actor))return new(PrintJobPermissionStatus.Denied);
        // Final metadata observation is from the exact handle used for SetJob.
        var final=handle.Read();
        if(!Matches(target,final)||!ActionValid(ticket.Action,final!.State))return new(PrintJobPermissionStatus.StaleIdentity);
        if(!ActorAndPolicyMatch(actor))return new(PrintJobPermissionStatus.Denied);
        lock(_state)
        {
            if(!ReadClock(out var now)||now>=ticket.ExpiresAtUtc)return new(PrintJobPermissionStatus.StaleIdentity);
            if(!fence.TryDispatch())return new(PrintJobPermissionStatus.Cancelled);
        }
        var written=handle.Set(ticket.Action);
        if(written==PrintNativeWriteResult.Denied)return new(PrintJobPermissionStatus.Denied);
        if(written!=PrintNativeWriteResult.Accepted||fence.Stopped)return new(PrintJobPermissionStatus.Uncertain,SystemMayHaveChanged:true);
        // Same-handle observation plus independent new job handle and queue
        // fingerprint. Disappearance or ambiguous resume is not success.
        var after=handle.Read();
        if(!Matches(target,after)||!ReadbackMatches(ticket.Action,after!.State)||
            !QueueMatches(target)||!ActorAndPolicyMatch(actor)||fence.Stopped)
            return new(PrintJobPermissionStatus.Uncertain,SystemMayHaveChanged:true);
        var reread=_native.OpenJob(target.PrinterStableId!,target.JobId);
        using var independent=reread.Handle;
        var observed=independent?.Read();
        if(!Matches(target,observed)||!ReadbackMatches(ticket.Action,observed!.State)||
            !QueueMatches(target)||!ActorAndPolicyMatch(actor)||fence.Stopped)
            return new(PrintJobPermissionStatus.Uncertain,SystemMayHaveChanged:true);
        return new(PrintJobPermissionStatus.Verified,SystemMayHaveChanged:true);
    }

    private async Task<PrinterJobPermissionResult> RunAsync(Func<DeadlineFence,PrinterJobPermissionResult> work,CancellationToken token)
    {
        using var timeout=new CancellationTokenSource(_timeout);
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(timeout.Token,token);
        var fence=new DeadlineFence(linked.Token);
        var task=Task.Run(()=>
        {
            try { return work(fence); }
            catch(Exception) { return new PrinterJobPermissionResult(fence.Dispatched?PrintJobPermissionStatus.Uncertain:
                PrintJobPermissionStatus.Unavailable,SystemMayHaveChanged:fence.Dispatched); }
        });
        try
        {
            var result=await task.WaitAsync(linked.Token).ConfigureAwait(false);
            if(linked.IsCancellationRequested)
            {
                var wrote=fence.Stop();
                lock(_state){_ticket=null;_actor=null;}
                return new(wrote?PrintJobPermissionStatus.Uncertain:token.IsCancellationRequested?
                    PrintJobPermissionStatus.Cancelled:PrintJobPermissionStatus.Unavailable,SystemMayHaveChanged:wrote);
            }
            return result;
        }
        catch(OperationCanceledException)
        {
            var wrote=fence.Stop();
            lock(_state){_ticket=null;_actor=null;}
            return new(wrote?PrintJobPermissionStatus.Uncertain:token.IsCancellationRequested?
                PrintJobPermissionStatus.Cancelled:PrintJobPermissionStatus.Unavailable,SystemMayHaveChanged:wrote);
        }
        finally
        {
            // A timed-out job may not be retried while RPC is in flight.
            // Keep the reservation until both the waiter and native work exit.
            if(task.IsCompleted)ReleaseBusy();
            else _=task.ContinueWith(_=>ReleaseBusy(),CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        }
    }

    private void ReleaseBusy(){lock(_state){_busy=false;}}
    private bool QueueMatches(PrinterJobControlTarget target)=>
        string.Equals(target.PrinterFingerprint,_native.ReadQueueFingerprint(target.PrinterStableId!),StringComparison.Ordinal);
    private bool PolicyAllows(){try{return _livePolicy();}catch{return false;}}
    private bool ActorAndPolicyMatch(string actor)=>PolicyAllows()&&string.Equals(actor,_native.InteractiveActor(),StringComparison.Ordinal);
    private static bool Matches(PrinterJobControlTarget target,PrinterNativeJob? job)=>job is not null&&
        target.JobId==job.JobId&&string.Equals(target.PrinterStableId,job.Queue,StringComparison.Ordinal)&&
        string.Equals(target.JobFingerprint,job.Fingerprint,StringComparison.Ordinal)&&target.SubmittedAt==job.SubmittedAt;
    private static bool ActionValid(PrinterJobControlAction action,PrintJobState state)=>action switch
    {
        PrinterJobControlAction.Pause=>state is PrintJobState.Normal or PrintJobState.Printing or PrintJobState.Spooling,
        PrinterJobControlAction.Resume=>state==PrintJobState.Paused,
        _=>false
    };
    private static bool ReadbackMatches(PrinterJobControlAction action,PrintJobState state)=>action switch
    {
        PrinterJobControlAction.Pause=>state==PrintJobState.Paused,
        PrinterJobControlAction.Resume=>state is PrintJobState.Normal or PrintJobState.Printing or PrintJobState.Spooling,
        _=>false
    };
    private bool ReadClock(out DateTimeOffset now)
    {
        try{now=_clock.GetUtcNow();}catch{now=default;return false;}
        if(now<=DateTimeOffset.UnixEpoch||now.Offset!=TimeSpan.Zero||now>DateTimeOffset.MaxValue-TicketLifetime||
            (_highWater is { } high&&now<high)){_ticket=null;_actor=null;return false;}
        _highWater=now;return true;
    }

    // One lock establishes whether a dispatch might occur after caller timeout.
    private sealed class DeadlineFence(CancellationToken token)
    {
        private readonly object _gate=new();
        private bool _stopped,_dispatched;
        internal bool Stopped{get{lock(_gate)return _stopped||token.IsCancellationRequested;}}
        internal bool Dispatched{get{lock(_gate)return _dispatched;}}
        internal bool TryPublish(){lock(_gate)return !_stopped&&!token.IsCancellationRequested;}
        internal bool TryDispatch()
        {
            lock(_gate)
            {
                if(_stopped||token.IsCancellationRequested||_dispatched)return false;
                _dispatched=true;return true;
            }
        }
        internal bool Stop(){lock(_gate){_stopped=true;return _dispatched;}}
    }
}
