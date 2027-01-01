using System.Diagnostics;
using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Providers.Live;

// Retained-job permission contract. Desktop composition uses the actual
// authenticated interactive process and a fresh authenticated service policy
// gate. The native interface is testable without running the spooler.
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

// Only the adapter creates/retains one prepared reference and native job
// object. The caller cannot fabricate authorization from the preview or owner
// flag, or redirect confirmation to a newly opened, potentially recycled ID.
internal sealed record PrinterJobPermissionTicket(PrinterJobControlTarget Target,
    PrinterJobControlAction Action,DateTimeOffset ExpiresAtUtc);
internal enum PrintJobPreparationDenial { None, PolicyUnavailableOrRestricted, InteractiveActorUnavailable, NativeJobPermissionDenied, PreparationContextChanged }
internal sealed record PrinterJobPermissionResult(PrintJobPermissionStatus Status,
    PrinterJobPermissionTicket? Ticket=null,bool SystemMayHaveChanged=false,
    PrintJobPreparationDenial PreparationDenial=PrintJobPreparationDenial.None);

internal sealed class PrinterJobPermissionContract
{
    private readonly IPrinterJobPermissionNative _native;
    private readonly Func<bool> _livePolicy;
    private readonly IPrinterJobReservationProvider _reservations;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _ticketLifetime;
    private readonly object _state=new();
    private DateTimeOffset? _highWater;
    private Session? _active;
    internal static readonly TimeSpan TicketLifetime=TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SnapshotAge=TimeSpan.FromSeconds(30);

    internal PrinterJobPermissionContract(IPrinterJobPermissionNative native,Func<bool> livePolicy,IPrinterJobReservationProvider reservations,
        TimeProvider? clock=null,TimeSpan? nativeTimeout=null,TimeSpan? ticketLifetime=null)
    {
        _native=native??throw new ArgumentNullException(nameof(native));
        _livePolicy=livePolicy??throw new ArgumentNullException(nameof(livePolicy));
        _reservations=reservations??throw new ArgumentNullException(nameof(reservations));
        _clock=clock??TimeProvider.System;
        _timeout=nativeTimeout??TimeSpan.FromSeconds(5);
        _ticketLifetime=ticketLifetime??TicketLifetime;
        if(_ticketLifetime<=TimeSpan.Zero||_ticketLifetime>TicketLifetime)throw new ArgumentOutOfRangeException(nameof(ticketLifetime));
        if(_timeout<=TimeSpan.Zero||_timeout>TimeSpan.FromSeconds(30))throw new ArgumentOutOfRangeException(nameof(nativeTimeout));
    }

    internal async Task<PrinterJobPermissionResult> PrepareAsync(PrinterSnapshot? snapshot,PrinterJobControlTarget target,
        PrinterJobControlAction action,CancellationToken token)
    {
        using var timeout=new CancellationTokenSource(_timeout);
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(timeout.Token,token);
        var session=new Session(new DeadlineFence(linked.Token));
        lock(_state)
        {
            if(_active is not null)return new(PrintJobPermissionStatus.Busy);
            if(token.IsCancellationRequested)return new(PrintJobPermissionStatus.Cancelled);
            if(!ReadClock(out var now))return new(PrintJobPermissionStatus.Unavailable);
            var preview=PrinterJobControlPreview.CreateForWindowsPermissionCandidate(snapshot,target,action,now,SnapshotAge);
            if(preview.Status!=PrinterJobControlPreviewStatus.Ready)
                return new(preview.Status==PrinterJobControlPreviewStatus.NoChange
                    ?PrintJobPermissionStatus.NoChange:PrintJobPermissionStatus.StaleIdentity);
            if(!WinspoolJobPermissionNative.ValidQueueName(target.PrinterStableId))return new(PrintJobPermissionStatus.StaleIdentity);
            _active=session;
        }
        // One synchronous worker owns the OS-visible mutex and retained native
        // job object from proof through consent, write, readback and cleanup.
        // No UI thread wait, no job-content I/O, no releasing the mutex on an
        // unrelated continuation thread.
        _=Task.Run(()=>RunSession(session,target,action,snapshot!.MeasuredAt));
        try
        {
            var result=await session.Ready.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            if(!linked.IsCancellationRequested)return result;
        }
        catch(OperationCanceledException){}
        session.Preparation.Stop();
        session.Consent.TrySetResult(null);
        return new(token.IsCancellationRequested?PrintJobPermissionStatus.Cancelled:PrintJobPermissionStatus.Unavailable);
    }

    internal async Task<PrinterJobPermissionResult> ExecuteAsync(PrinterJobPermissionTicket ticket,bool confirmed,CancellationToken token)
    {
        using var timeout=new CancellationTokenSource(_timeout);
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(timeout.Token,token);
        var fence=new DeadlineFence(linked.Token);
        Session session;
        PrintJobPermissionStatus? refusal=null;
        lock(_state)
        {
            if(_active is not {} active||ticket is null||!ReferenceEquals(ticket,active.Ticket)||active.ConsentSubmitted)
                return new(PrintJobPermissionStatus.Denied);
            session=active;session.ConsentSubmitted=true; // consume exact reference once
            if(!confirmed)refusal=PrintJobPermissionStatus.ConfirmationRequired;
            else if(token.IsCancellationRequested)refusal=PrintJobPermissionStatus.Cancelled;
            else if(!ReadClock(out var now)||now>=ticket.ExpiresAtUtc)refusal=PrintJobPermissionStatus.StaleIdentity;
            if(refusal is not null)session.Consent.TrySetResult(null);
            else if(!session.Consent.TrySetResult(fence))return new(PrintJobPermissionStatus.StaleIdentity);
        }
        if(refusal is not null)
        {
            // Decline/expiration never writes; let the worker close its bound
            // object before a new operation acquires the reservation.
            try{await session.Result.Task.WaitAsync(linked.Token).ConfigureAwait(false);}
            catch(OperationCanceledException){}
            return new(refusal.Value);
        }
        try
        {
            var result=await session.Result.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            if(!linked.IsCancellationRequested)return result;
        }
        catch(OperationCanceledException){}
        var wrote=fence.Stop();
        // Native work may still be in RPC or close; worker owns the lease until
        // it really exits. Do not retry an uncertain operation.
        return new(wrote?PrintJobPermissionStatus.Uncertain:token.IsCancellationRequested?
            PrintJobPermissionStatus.Cancelled:PrintJobPermissionStatus.Unavailable,SystemMayHaveChanged:wrote);
    }

    // Window/connection lifetime can end while the user is considering consent.
    // Consume only the exact pending reference; never dispatch or release a
    // native lease on this caller thread.
    internal void Abandon(PrinterJobPermissionTicket ticket)
    {
        lock (_state)
        {
            if (_active is not { } session || !ReferenceEquals(ticket, session.Ticket) || session.ConsentSubmitted) return;
            session.ConsentSubmitted = true;
            session.Consent.TrySetResult(null);
        }
    }
    private void RunSession(Session session,PrinterJobControlTarget target,PrinterJobControlAction action,
        DateTimeOffset measuredAt)
    {
        PrinterJobPermissionResult result=new(PrintJobPermissionStatus.Unavailable);
        DeadlineFence? execution=null;
        try { result=RunBound(session,target,action,measuredAt,out execution); }
        catch(Exception)
        { var wrote=execution?.Dispatched==true;result=new(wrote?PrintJobPermissionStatus.Uncertain:PrintJobPermissionStatus.Unavailable,SystemMayHaveChanged:wrote); }
        finally
        {
            // RunBound's using scopes have exited, including RPC close/mutex release.
            lock(_state){if(ReferenceEquals(_active,session))_active=null;}
            session.Ready.TrySetResult(result);
            session.Result.TrySetResult(result);
        }
    }

    private PrinterJobPermissionResult RunBound(Session session,PrinterJobControlTarget target,PrinterJobControlAction action,
        DateTimeOffset measuredAt,out DeadlineFence? execution)
    {
        execution=null;
        var fence=session.Preparation;
        if(fence.Stopped)return new(PrintJobPermissionStatus.Denied);
        if(!PolicyAllows())return new(PrintJobPermissionStatus.Denied,PreparationDenial:PrintJobPreparationDenial.PolicyUnavailableOrRestricted);
        var actor=_native.InteractiveActor();
        if(string.IsNullOrWhiteSpace(actor))return new(PrintJobPermissionStatus.Denied,PreparationDenial:PrintJobPreparationDenial.InteractiveActorUnavailable);
        var reservation=_reservations.TryAcquire(target);
        using var lease=reservation.Lease;
        if(lease is null)return new(reservation.Busy?PrintJobPermissionStatus.Busy:PrintJobPermissionStatus.Unavailable);
        if(!QueueMatches(target)||fence.Stopped)return new(PrintJobPermissionStatus.StaleIdentity);
        var opened=_native.OpenJob(target.PrinterStableId!,target.JobId);
        using var handle=opened.Handle;
        if(handle is null)return new(opened.AccessDenied?PrintJobPermissionStatus.Denied:PrintJobPermissionStatus.Unavailable,PreparationDenial:opened.AccessDenied?PrintJobPreparationDenial.NativeJobPermissionDenied:PrintJobPreparationDenial.None);
        var job=handle.Read();
        if(!Matches(target,job)||!ActionValid(action,job!.State))return new(PrintJobPermissionStatus.StaleIdentity);
        if(!QueueMatches(target)||!ActorAndPolicyMatch(actor)||fence.Stopped)return new(PrintJobPermissionStatus.Denied,PreparationDenial:PrintJobPreparationDenial.PreparationContextChanged);
        PrinterJobPermissionTicket ticket;
        lock(_state)
        {
            if(!ReadClock(out var now)||now<measuredAt||now-measuredAt>SnapshotAge||!fence.TryPublish())
                return new(PrintJobPermissionStatus.Unavailable);
            ticket=new(target,action,now+_ticketLifetime);
            session.Ticket=ticket;
            session.Ready.TrySetResult(new(PrintJobPermissionStatus.ReadyForConfirmation,ticket));
        }
        // Blocking only this dedicated native worker, never the UI. Retain the
        // exact job object and OS-visible reservation while user considers it.
        var waitStarted = Stopwatch.GetTimestamp();
        while (true)
        {
            var remaining = _ticketLifetime - Stopwatch.GetElapsedTime(waitStarted);
            if (remaining <= TimeSpan.Zero)
            { session.Consent.TrySetResult(null); return new(PrintJobPermissionStatus.StaleIdentity); }
            // Cancel the retained lease on actual session disconnect/logoff even
            // if a modal confirmation is still open; do not query/spam the spooler.
            if (!string.Equals(actor, _native.InteractiveActor(), StringComparison.Ordinal))
            { session.Consent.TrySetResult(null); return new(PrintJobPermissionStatus.Denied); }
            try
            {
                execution = session.Consent.Task.WaitAsync(remaining < TimeSpan.FromMilliseconds(250)
                    ? remaining : TimeSpan.FromMilliseconds(250)).GetAwaiter().GetResult();
                break;
            }
            catch (TimeoutException) { }
        }
        if(execution is null)return new(PrintJobPermissionStatus.Cancelled);
        return ExecuteBound(ticket,actor,handle,execution);
    }

    private PrinterJobPermissionResult ExecuteBound(PrinterJobPermissionTicket ticket,string actor,
        IPrinterJobPermissionHandle retained,DeadlineFence fence)
    {
        var target=ticket.Target;
        if(fence.Stopped||!ActorAndPolicyMatch(actor))return new(PrintJobPermissionStatus.Denied);
        if(!QueueMatches(target))return new(PrintJobPermissionStatus.StaleIdentity);
        var job=retained.Read();
        if(!Matches(target,job)||!ActionValid(ticket.Action,job!.State))return new(PrintJobPermissionStatus.StaleIdentity);
        // Re-open job-specific rights to check the actual current Windows ACL.
        // Never dispatch through this new handle: only the original object is
        // bound to the user's ticket. A revoked right fails closed.
        var opened=_native.OpenJob(target.PrinterStableId!,target.JobId);
        using var freshPermission=opened.Handle;
        if(freshPermission is null)return new(opened.AccessDenied?PrintJobPermissionStatus.Denied:PrintJobPermissionStatus.Unavailable);
        var current=freshPermission.Read();
        if(!Matches(target,current)||!ActionValid(ticket.Action,current!.State))return new(PrintJobPermissionStatus.StaleIdentity);
        if(!QueueMatches(target)||!ActorAndPolicyMatch(actor))return new(PrintJobPermissionStatus.Denied);
        var final=retained.Read();
        if(!Matches(target,final)||!ActionValid(ticket.Action,final!.State))return new(PrintJobPermissionStatus.StaleIdentity);
        if(!ActorAndPolicyMatch(actor))return new(PrintJobPermissionStatus.Denied);
        lock(_state)
        {
            if(!ReadClock(out var now)||now>=ticket.ExpiresAtUtc)return new(PrintJobPermissionStatus.StaleIdentity);
            if(!fence.TryDispatch())return new(PrintJobPermissionStatus.Cancelled);
        }
        var written=retained.Set(ticket.Action);
        if(written==PrintNativeWriteResult.Denied)return new(PrintJobPermissionStatus.Denied);
        if(written!=PrintNativeWriteResult.Accepted||fence.Stopped)return new(PrintJobPermissionStatus.Uncertain,SystemMayHaveChanged:true);
        // Same-handle observation plus independent new job handle and queue
        // fingerprint. Disappearance or ambiguous resume is not success.
        var after=retained.Read();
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
            (_highWater is { } high&&now<high))return false;
        _highWater=now;return true;
    }

    private sealed class Session(DeadlineFence preparation)
    {
        internal readonly DeadlineFence Preparation=preparation;
        internal readonly TaskCompletionSource<PrinterJobPermissionResult> Ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<DeadlineFence?> Consent=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<PrinterJobPermissionResult> Result=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal PrinterJobPermissionTicket? Ticket;
        internal bool ConsentSubmitted;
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
