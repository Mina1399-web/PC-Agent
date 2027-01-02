using System.Runtime.InteropServices;
using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Providers.Live;
using HostAgent.DeviceControlCenter.Services;
using Xunit;

namespace HostAgent.DeviceControlCenter.Tests;

public sealed class PrinterJobPermissionContractTests
{
    private const string Queue="Test Printer";
    private const int JobId=42;
    private const string QueueFingerprint=Queue+"|fingerprint";
    private static readonly DateTimeOffset Now=TestSnapshots.MeasuredAt;
    private static readonly DateTimeOffset Submitted=Now.AddMinutes(-1);
    private static readonly string Fingerprint=PrintJobIdentity.ComputeFingerprint(Queue,JobId,Submitted,"someone-else")!;
    private static readonly PrinterJobControlTarget Target=new(Queue,QueueFingerprint,JobId,Fingerprint,Submitted);
    private static PrinterSnapshot Snapshot(PrintJobState state=PrintJobState.Normal,bool owned=false)
    {
        var job=new PrintJobRecord{JobId=JobId,IdentityFingerprint=Fingerprint,SubmittedAt=Submitted,State=state,
            IsOwnedByCurrentUser=owned,PageCount=1};
        return TestSnapshots.Printers([TestSnapshots.Printer(Queue,jobCount:1,jobs:[job]) with { NativeControlJobs=[job] }],[]);
    }
    private static PrinterNativeJob Job(PrintJobState state=PrintJobState.Normal)=>new(Queue,JobId,Fingerprint,Submitted,state);
    private static PrinterJobPermissionContract Contract(Fake backend,Func<bool>? gate=null,TimeProvider? clock=null,TimeSpan? timeout=null,IPrinterJobReservationProvider? reservations=null,TimeSpan? ticketLifetime=null)=>
        new(backend,gate??(()=>true),reservations??new FakeReservation(),clock??new FixedTimeProvider(Now),timeout,ticketLifetime);
    private static async Task<PrinterJobPermissionTicket> Prepare(PrinterJobPermissionContract c,PrintJobState state=PrintJobState.Normal,
        PrinterJobControlAction action=PrinterJobControlAction.Pause)
    {
        var r=await c.PrepareAsync(Snapshot(state),Target,action,default);
        Assert.Equal(PrintJobPermissionStatus.ReadyForConfirmation,r.Status);return Assert.IsType<PrinterJobPermissionTicket>(r.Ticket);
    }

    [Theory]
    [InlineData(PrinterJobControlAction.Pause,PrintJobState.Normal,PrintJobState.Paused)]
    [InlineData(PrinterJobControlAction.Resume,PrintJobState.Paused,PrintJobState.Normal)]
    public async Task Delegated_windows_permitted_job_requires_exact_confirmation_and_independent_readback(
        PrinterJobControlAction action,PrintJobState initial,PrintJobState final)
    {
        var fake=new Fake{Current=Job(initial)};var c=Contract(fake);
        var preview=PrinterJobControlPreview.Create(Snapshot(initial),Target,action,Now,TimeSpan.FromSeconds(30));
        Assert.Equal(PrinterJobControlReasonCode.ForeignJob,preview.ReasonCode);
        var ticket=await Prepare(c,initial,action);
        Assert.Equal(0,fake.Writes);
        Assert.Equal(1,fake.Opens);
        var forged=ticket with {Action=action==PrinterJobControlAction.Resume?PrinterJobControlAction.Pause:PrinterJobControlAction.Resume};
        Assert.Equal(PrintJobPermissionStatus.Denied,(await c.ExecuteAsync(forged,true,default)).Status);
        var result=await c.ExecuteAsync(ticket,true,default);
        Assert.Equal(PrintJobPermissionStatus.Verified,result.Status);
        Assert.Equal(final,fake.Current!.State);Assert.Equal(1,fake.Writes);Assert.Equal(1,fake.WriteHandle);Assert.Equal(3,fake.Opens);
        Assert.Equal(3,fake.Disposals);Assert.True(result.SystemMayHaveChanged);
        Assert.Equal(PrintJobPermissionStatus.Denied,(await c.ExecuteAsync(ticket,true,default)).Status);
        Assert.Equal(1,fake.Writes);
    }

    [Fact]
    public async Task Public_consent_lease_preserves_exact_target_and_cannot_replay()
    {
        var fake = new Fake(); var control = new PrinterJobControl(Contract(fake));
        Assert.True(PrinterJobControl.CanRequest(Snapshot(), Target, PrinterJobControlAction.Pause, Now));
        var preparation = await control.PrepareAsync(Snapshot(), Target, PrinterJobControlAction.Pause, default);
        Assert.Equal(OperationOutcome.ConfirmationRequired, preparation.Result.Outcome);
        await using var prepared = Assert.IsType<PreparedPrinterJob>(preparation.Prepared);
        Assert.Equal(Target, prepared.Target); Assert.Equal(0, fake.Writes);
        Assert.Equal(OperationOutcome.Confirmed, (await prepared.CompleteAsync(true, default)).Outcome);
        Assert.Equal(OperationOutcome.Rejected, (await prepared.CompleteAsync(true, default)).Outcome);
        Assert.Equal(1, fake.Writes);
    }

    [Fact]
    public async Task Public_consent_lease_disposal_and_window_cancel_never_write()
    {
        var fake = new Fake(); var control = new PrinterJobControl(Contract(fake));
        var first = await control.PrepareAsync(Snapshot(), Target, PrinterJobControlAction.Pause, default);
        var lease = Assert.IsType<PreparedPrinterJob>(first.Prepared);
        await lease.DisposeAsync();
        Assert.Equal(OperationOutcome.Rejected, (await lease.CompleteAsync(true, default)).Outcome);
        using var lifetime = new CancellationTokenSource();
        var second = await control.PrepareAsync(Snapshot(), Target, PrinterJobControlAction.Pause, lifetime.Token);
        await using var active = Assert.IsType<PreparedPrinterJob>(second.Prepared);
        lifetime.Cancel();
        Assert.NotEqual(OperationOutcome.Confirmed, (await active.CompleteAsync(true, default)).Outcome);
        Assert.Equal(0, fake.Writes);
    }

    [Fact]
    public async Task Disconnected_actor_revokes_retained_job_while_waiting_for_consent()
    {
        var fake = new Fake(); var c = Contract(fake);
        var ticket = await Prepare(c);
        fake.Actor = null;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (Volatile.Read(ref fake.Disposals) == 0) await Task.Delay(20, limit.Token);
        Assert.Equal(PrintJobPermissionStatus.Denied, (await c.ExecuteAsync(ticket, true, default)).Status);
        Assert.Equal(0, fake.Writes);
        Assert.True(WinspoolJobPermissionNative.IsActiveSessionState(0, 4));
        Assert.False(WinspoolJobPermissionNative.IsActiveSessionState(4, 4));
        Assert.False(WinspoolJobPermissionNative.IsActiveSessionState(0, 0));
    }

    [Fact]
    public async Task Native_snapshot_identity_not_legacy_timestamp_authorizes_control()
    {
        var snapshot=Snapshot(owned:true);
        var printer=snapshot.Printers.Single();
        var legacy=printer.Jobs.Single() with { SubmittedAt=Submitted.AddHours(-1), IdentityFingerprint="legacy-wpf" };
        snapshot=snapshot with { Printers=[printer with { Jobs=[legacy] }] };
        Assert.True(PrinterJobControl.CanRequest(snapshot,Target,PrinterJobControlAction.Pause,Now));
        var legacyTarget=Target with { JobFingerprint=legacy.IdentityFingerprint, SubmittedAt=legacy.SubmittedAt };
        Assert.False(PrinterJobControl.CanRequest(snapshot,legacyTarget,PrinterJobControlAction.Pause,Now));
        Assert.Equal("legacy-wpf",WindowsPrinterProvider.LocateJob(snapshot,Queue,JobId,WindowsPrinterProvider.JobAction.Cancel).CurrentFingerprint);
        var fake=new Fake();var control=new PrinterJobControl(Contract(fake));
        var missing=snapshot with { Printers=[printer with { Jobs=[legacy], NativeControlJobs=null }] };
        Assert.False(PrinterJobControl.CanRequest(missing,Target,PrinterJobControlAction.Pause,Now));
        Assert.Null((await control.PrepareAsync(missing,Target,PrinterJobControlAction.Pause,default)).Prepared);
        Assert.Equal(0,fake.Opens);Assert.Equal(0,fake.Writes);
        fake.Current=Job() with { SubmittedAt=Submitted.AddMilliseconds(1) };
        Assert.Null((await control.PrepareAsync(snapshot,Target,PrinterJobControlAction.Pause,default)).Prepared);
        Assert.Equal(0,fake.Writes);
    }

    [Fact]
    public async Task Legacy_username_based_pause_resume_cannot_dispatch_even_when_confirmed()
    {
        var provider = new WindowsPrinterProvider();
        var pause = await provider.PauseJobAsync(Queue, Fingerprint, JobId, true, default);
        var resume = await provider.ResumeJobAsync(Queue, Fingerprint, JobId, true, default);
        Assert.All(new[] { pause, resume }, result => {
            Assert.Equal(OperationOutcome.ConfirmationRequired, result.Outcome);
            Assert.False(result.SystemMayHaveChanged);
        });
    }

    [Theory]
    [InlineData("policy", "ErrPrinterPolicyRestricted", 0)]
    [InlineData("actor", "ErrPrinterInteractiveActorUnavailable", 0)]
    [InlineData("native", "ErrPrinterWindowsJobPermissionDenied", 1)]
    [InlineData("changed", "ErrPrinterPreparationChanged", 1)]
    public async Task Prepare_denial_reports_closed_user_safe_reason_without_consent_or_mutation(string stage, string code, int opens)
    {
        var fake=new Fake();
        if(stage=="actor")fake.Actor=null;
        if(stage=="native")fake.DenyOpen=true;
        var checks=0;
        var control=new PrinterJobControl(Contract(fake,gate:()=>stage!="policy"&&(stage!="changed"||++checks==1)));
        var result=await control.PrepareAsync(Snapshot(),Target,PrinterJobControlAction.Pause,default);
        Assert.Null(result.Prepared);
        Assert.Equal(OperationOutcome.Rejected,result.Result.Outcome);
        Assert.Equal(code,result.Result.MessageCode);
        Assert.False(result.Result.SystemMayHaveChanged);
        Assert.Equal(opens,fake.Opens);
        Assert.Equal(0,fake.Writes);
        foreach(var language in new[]{"cs-CZ","en","de"})
        {
            var localization=new HostAgent.DeviceControlCenter.Localization.DeviceCenterLocalization(language);
            Assert.NotEqual(code,localization.Text(code));
        }
    }

    [Fact]
    public async Task Denied_native_permission_and_unknown_actor_never_issue_confirmation()
    {
        var fake=new Fake{DenyOpen=true};var c=Contract(fake);
        Assert.Equal(PrintJobPermissionStatus.Denied,(await c.PrepareAsync(Snapshot(),Target,PrinterJobControlAction.Pause,default)).Status);
        fake.DenyOpen=false;fake.Actor=null;
        Assert.Equal(PrintJobPermissionStatus.Denied,(await c.PrepareAsync(Snapshot(),Target,PrinterJobControlAction.Pause,default)).Status);
        Assert.Equal(1,fake.Opens);Assert.Equal(0,fake.Writes);
    }

    [Fact]
    public async Task Decline_replay_expiry_and_clock_rollback_never_write()
    {
        var fake=new Fake();var clock=new AdjustableClock(Now);var c=Contract(fake,clock:clock);
        var ticket=await Prepare(c);
        Assert.Equal(PrintJobPermissionStatus.ConfirmationRequired,(await c.ExecuteAsync(ticket,false,default)).Status);
        Assert.Equal(PrintJobPermissionStatus.Denied,(await c.ExecuteAsync(ticket,true,default)).Status);
        ticket=await Prepare(c);clock.Now=Now.AddSeconds(30);
        Assert.Equal(PrintJobPermissionStatus.StaleIdentity,(await c.ExecuteAsync(ticket,true,default)).Status);
        clock.Now=Now.AddSeconds(-1);
        Assert.Equal(PrintJobPermissionStatus.Unavailable,(await c.PrepareAsync(Snapshot(),Target,PrinterJobControlAction.Pause,default)).Status);
        Assert.Equal(0,fake.Writes);
    }

    [Theory]
    [InlineData("actor")]
    [InlineData("queue")]
    [InlineData("job")]
    [InlineData("gate")]
    [InlineData("native-deny")]
    [InlineData("state")]
    public async Task Revalidate_after_confirmation_blocks_changed_actor_queue_job_policy_permission_state(string change)
    {
        var fake=new Fake();var enabled=true;var c=Contract(fake,()=>enabled);var ticket=await Prepare(c);
        switch(change)
        {
            case "actor":fake.Actor="different-logon";break;
            case "queue":fake.QueueFingerprint="different";break;
            case "job":fake.Current=Job() with {SubmittedAt=Submitted.AddSeconds(1)};break;
            case "gate":enabled=false;break;
            case "native-deny":fake.DenyOpen=true;break;
            case "state":fake.Current=Job(PrintJobState.Deleting);break;
        }
        var result=await c.ExecuteAsync(ticket,true,default);
        Assert.Contains(result.Status,new[]{PrintJobPermissionStatus.Denied,PrintJobPermissionStatus.StaleIdentity});
        Assert.Equal(0,fake.Writes);
    }

    [Fact]
    public async Task Identical_metadata_replacement_invalidates_retained_object_before_dispatch()
    {
        var fake=new Fake();var c=Contract(fake);var ticket=await Prepare(c);
        // Same queue/id/time/hash and state; the original OS object disappeared.
        fake.ObjectGeneration++;
        var result=await c.ExecuteAsync(ticket,true,default);
        Assert.Equal(PrintJobPermissionStatus.StaleIdentity,result.Status);
        Assert.Equal(0,fake.Writes);Assert.Equal(1,fake.Opens);Assert.Equal(1,fake.Disposals);
    }

    [Fact]
    public async Task Final_same_handle_metadata_change_blocks_reused_id()
    {
        var fake=new Fake();var c=Contract(fake);var ticket=await Prepare(c);
        fake.BeforeRead=(n)=>{if(n==4)fake.Current=Job() with {Fingerprint="reused-id"};};
        var r=await c.ExecuteAsync(ticket,true,default);
        Assert.Equal(PrintJobPermissionStatus.StaleIdentity,r.Status);Assert.Equal(0,fake.Writes);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("mismatch")]
    [InlineData("disappear")]
    [InlineData("independent")]
    public async Task Unverified_postwrite_is_uncertain_not_success_or_retry(string kind)
    {
        var fake=new Fake();var c=Contract(fake);var ticket=await Prepare(c);
        switch(kind)
        {
            case "unknown":fake.WriteResult=PrintNativeWriteResult.Uncertain;break;
            case "mismatch":fake.ApplyWrite=false;break;
            case "disappear":fake.AfterWrite=()=>fake.Current=null;break;
            case "independent":fake.BeforeRead=n=>{if(n==6)fake.Current=Job() with {Fingerprint="other"};};break;
        }
        var r=await c.ExecuteAsync(ticket,true,default);
        Assert.Equal(PrintJobPermissionStatus.Uncertain,r.Status);Assert.True(r.SystemMayHaveChanged);
        Assert.Equal(1,fake.Writes);
        Assert.Equal(PrintJobPermissionStatus.Denied,(await c.ExecuteAsync(ticket,true,default)).Status);
        Assert.Equal(1,fake.Writes);
    }

    [Fact]
    public async Task Definitive_native_access_denial_at_dispatch_does_not_claim_system_changed()
    {
        var fake=new Fake{WriteResult=PrintNativeWriteResult.Denied};var c=Contract(fake);var ticket=await Prepare(c);
        var r=await c.ExecuteAsync(ticket,true,default);
        Assert.Equal(PrintJobPermissionStatus.Denied,r.Status);Assert.False(r.SystemMayHaveChanged);Assert.Equal(1,fake.Writes);
    }

    [Fact]
    public async Task Caller_timeout_before_native_dispatch_never_later_writes_and_keeps_single_flight()
    {
        var fake=new Fake();var c=Contract(fake,timeout:TimeSpan.FromMilliseconds(200));var ticket=await Prepare(c);
        using var entered=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
        fake.BeforeRead=n=>{if(n==2){entered.Set();release.Wait(TimeSpan.FromSeconds(5));}};
        var run=c.ExecuteAsync(ticket,true,default);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3)));
            var r=await run.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(PrintJobPermissionStatus.Unavailable,r.Status);Assert.False(r.SystemMayHaveChanged);
            Assert.Equal(PrintJobPermissionStatus.Busy,(await c.PrepareAsync(Snapshot(),Target,PrinterJobControlAction.Pause,default)).Status);
        }
        finally{release.Set();}
        Assert.True(SpinWait.SpinUntil(()=>Volatile.Read(ref fake.Disposals)>=2,TimeSpan.FromSeconds(3)));
        Assert.Equal(0,fake.Writes);
    }

    [Fact]
    public async Task Caller_timeout_after_native_dispatch_never_claims_verified_and_blocks_overlap()
    {
        var fake=new Fake();var c=Contract(fake,timeout:TimeSpan.FromMilliseconds(200));var ticket=await Prepare(c);
        using var entered=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
        fake.BeforeWrite=()=>{entered.Set();release.Wait(TimeSpan.FromSeconds(5));};
        var run=c.ExecuteAsync(ticket,true,default);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3)));
            var r=await run.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(PrintJobPermissionStatus.Uncertain,r.Status);Assert.True(r.SystemMayHaveChanged);
            Assert.Equal(PrintJobPermissionStatus.Busy,(await c.PrepareAsync(Snapshot(),Target,PrinterJobControlAction.Pause,default)).Status);
        }
        finally{release.Set();}
        Assert.True(SpinWait.SpinUntil(()=>Volatile.Read(ref fake.Disposals)>=2,TimeSpan.FromSeconds(3)));
        Assert.Equal(1,fake.Writes);
    }

    [Theory]
    [InlineData("Printer, Job 10")]
    [InlineData(" Printer")]
    [InlineData("Printer/other")]
    [InlineData("\\\\server\\printer\\other")]
    [InlineData("\\\\server\\..")]
    [InlineData("")]
    public void Native_job_name_rejects_suffix_or_ambiguous_path(string name)=>Assert.False(WinspoolJobPermissionNative.ValidQueueName(name));

    [Fact]
    public void Native_parser_uses_exact_utc_metadata_only_and_rejects_bad_pointer_or_reused_job()
    {
        var size=Marshal.SizeOf<WinspoolJobPermissionNative.JobInfo1>();var bytes=(uint)(size+256);
        var buffer=Marshal.AllocHGlobal((int)bytes);
        try
        {
            Marshal.Copy(new byte[(int)bytes],0,buffer,(int)bytes);
            var printer=buffer+size;var user=printer+64;
            Marshal.Copy((Queue+"\0").ToCharArray(),0,printer,Queue.Length+1);
            Marshal.Copy(("synthetic-user"+"\0").ToCharArray(),0,user,"synthetic-user".Length+1);
            var exact=Submitted.AddMilliseconds(16);var t=exact.UtcDateTime;
            var info=new WinspoolJobPermissionNative.JobInfo1{JobId=JobId,PrinterName=printer,UserName=user,Status=1,
                Submitted=new(){Year=(ushort)t.Year,Month=(ushort)t.Month,Day=(ushort)t.Day,Hour=(ushort)t.Hour,Minute=(ushort)t.Minute,Second=(ushort)t.Second,Milliseconds=(ushort)t.Millisecond}};
            Marshal.StructureToPtr(info,buffer,false);
            var result=WinspoolJobPermissionNative.ParseJob(buffer,bytes,Queue,JobId);
            Assert.NotNull(result);Assert.Equal(exact,result.SubmittedAt);Assert.Equal(TimeSpan.Zero,result.SubmittedAt.Offset);Assert.Equal(PrintJobState.Paused,result.State);
            Assert.Equal(PrintJobIdentity.ComputeFingerprint(Queue,JobId,exact,"synthetic-user"),result.Fingerprint);
            Assert.Null(WinspoolJobPermissionNative.ParseJob(buffer,bytes,Queue,JobId+1));
            info.UserName=buffer+(int)bytes+2;Marshal.StructureToPtr(info,buffer,false);
            Assert.Null(WinspoolJobPermissionNative.ParseJob(buffer,bytes,Queue,JobId));
        }
        finally{Marshal.FreeHGlobal(buffer);}
        Assert.Equal(PrintJobState.Unknown,WinspoolJobPermissionNative.ReadState(0x80000000));
        Assert.Equal(PrintJobState.Error,WinspoolJobPermissionNative.ReadState(1|2));
    }

    [Fact]
    public async Task Unanswered_confirmation_expires_and_disposes_retained_handle_and_reservation()
    {
        var shared=new FakeReservation();var fake=new Fake();
        var c=Contract(fake,reservations:shared,ticketLifetime:TimeSpan.FromMilliseconds(80));
        var ticket=await Prepare(c);
        Assert.True(shared.IsHeld);Assert.Equal(0,fake.Disposals);
        Assert.True(SpinWait.SpinUntil(()=>!shared.IsHeld&&Volatile.Read(ref fake.Disposals)==1,TimeSpan.FromSeconds(3)));
        var r=await c.ExecuteAsync(ticket,true,default);
        Assert.Contains(r.Status,new[]{PrintJobPermissionStatus.Denied,PrintJobPermissionStatus.StaleIdentity});
        Assert.Equal(0,fake.Writes);
    }

    [Fact]
    public async Task Preparation_timeout_does_not_publish_late_ticket_or_release_native_lease_early()
    {
        var shared=new FakeReservation();var fake=new Fake();
        var c=Contract(fake,timeout:TimeSpan.FromMilliseconds(200),reservations:shared);
        using var entered=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
        fake.BeforeRead=n=>{if(n==1){entered.Set();release.Wait(TimeSpan.FromSeconds(5));}};
        var pending=c.PrepareAsync(Snapshot(),Target,PrinterJobControlAction.Pause,default);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3)));
            var r=await pending.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(PrintJobPermissionStatus.Unavailable,r.Status);Assert.Null(r.Ticket);Assert.True(shared.IsHeld);
            Assert.Equal(PrintJobPermissionStatus.Busy,(await c.PrepareAsync(Snapshot(),Target,PrinterJobControlAction.Pause,default)).Status);
        }
        finally{release.Set();}
        Assert.True(SpinWait.SpinUntil(()=>!shared.IsHeld&&Volatile.Read(ref fake.Disposals)==1,TimeSpan.FromSeconds(3)));
        Assert.Equal(0,fake.Writes);
    }

    [Fact]
    public async Task Shared_reservation_blocks_two_independent_contracts_before_native_open()
    {
        var shared=new FakeReservation();var a=new Fake();var b=new Fake();
        var c1=Contract(a,reservations:shared,timeout:TimeSpan.FromSeconds(3));
        var c2=Contract(b,reservations:shared,timeout:TimeSpan.FromSeconds(3));
        var t1=await Prepare(c1);
        Assert.Equal(PrintJobPermissionStatus.Busy,(await c2.PrepareAsync(Snapshot(),Target,PrinterJobControlAction.Pause,default)).Status);
        Assert.Equal(0,b.Opens);
        using var entered=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
        a.BeforeWrite=()=>{entered.Set();release.Wait(TimeSpan.FromSeconds(5));};
        var running=c1.ExecuteAsync(t1,true,default);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
            Assert.Equal(PrintJobPermissionStatus.Busy,(await c2.PrepareAsync(Snapshot(),Target,PrinterJobControlAction.Pause,default)).Status);
            Assert.Equal(0,b.Opens);Assert.Equal(0,b.Writes);
        }
        finally{release.Set();}
        Assert.Equal(PrintJobPermissionStatus.Verified,(await running).Status);
        var next=await Prepare(c2); Assert.Equal(PrintJobPermissionStatus.ConfirmationRequired,(await c2.ExecuteAsync(next,false,default)).Status);
    }

    [Fact]
    public async Task Inaccessible_reservation_does_not_open_or_write()
    {
        var backend=new Fake();var provider=new FakeReservation{Unavailable=true};var c=Contract(backend,reservations:provider);
        Assert.Equal(PrintJobPermissionStatus.Unavailable,(await c.PrepareAsync(Snapshot(),Target,PrinterJobControlAction.Pause,default)).Status);
        Assert.Equal(0,backend.Opens);Assert.Equal(0,backend.Writes);
    }

    [Fact]
    public void Reservation_name_is_private_namespace_queue_job_key_not_fingerprint_or_raw_name()
    {
        var first=NamedPrinterJobReservation.NameFor(Target);
        Assert.StartsWith("HostAgentPrintJobsV1\\Job_",first);
        Assert.DoesNotContain(Queue,first);
        Assert.Equal(first,NamedPrinterJobReservation.NameFor(Target with {PrinterStableId=Queue.ToUpperInvariant(),JobFingerprint="recycled"}));
        Assert.NotEqual(first,NamedPrinterJobReservation.NameFor(Target with {JobId=JobId+1}));
        Assert.Null(NamedPrinterJobReservation.NameFor(Target with {PrinterStableId="bad, Job 10"}));
    }

    [Fact]
    public void Reservation_descriptor_is_protected_exact_current_user_not_world_other_sid_or_unprotected()
    {
        var sid=new System.Security.Principal.SecurityIdentifier("S-1-5-21-1-2-3-1001");
        var other=new System.Security.Principal.SecurityIdentifier("S-1-5-21-1-2-3-1002");
        var bytes=NamedPrinterJobReservation.DescriptorFor(sid,NamedPrinterJobReservation.MutexRights);
        var namespaceBytes=NamedPrinterJobReservation.DescriptorFor(sid,NamedPrinterJobReservation.NamespaceRights);
        Assert.True(NamedPrinterJobReservation.DescriptorMatches(bytes,sid,NamedPrinterJobReservation.MutexRights));
        Assert.True(NamedPrinterJobReservation.DescriptorMatches(namespaceBytes,sid,NamedPrinterJobReservation.NamespaceRights));
        Assert.False(NamedPrinterJobReservation.DescriptorMatches(namespaceBytes,sid,NamedPrinterJobReservation.MutexRights));
        Assert.False(NamedPrinterJobReservation.DescriptorMatches(bytes,sid,NamedPrinterJobReservation.NamespaceRights));
        Assert.False(NamedPrinterJobReservation.DescriptorMatches(bytes,other,NamedPrinterJobReservation.MutexRights));
        foreach(var sddl in new[]{$"O:{sid}G:{sid}D:(A;;GA;;;{sid})",
            $"O:{sid}G:{sid}D:P(A;;GA;;;{sid})(A;;GA;;;WD)",
            $"O:{other}G:{other}D:P(A;;GA;;;{sid})",$"O:{sid}G:{sid}D:P(A;;GA;;;{other})",$"O:{sid}G:{sid}D:P(A;;0x00020000;;;{sid})",$"O:{sid}G:{sid}D:P(A;;GA;;;{sid})"})
        {
            var raw=new System.Security.AccessControl.RawSecurityDescriptor(sddl);
            var weak=new byte[raw.BinaryLength];raw.GetBinaryForm(weak,0);
            Assert.False(NamedPrinterJobReservation.DescriptorMatches(weak,sid,NamedPrinterJobReservation.MutexRights));
        }
    }

    private sealed class FakeReservation:IPrinterJobReservationProvider
    {
        private int _held;
        internal bool IsHeld=>Volatile.Read(ref _held)!=0;
        internal bool Unavailable;
        public PrinterJobReservation TryAcquire(PrinterJobControlTarget target)
        {
            if(Unavailable)return new(null);
            if(Interlocked.CompareExchange(ref _held,1,0)!=0)return new(null,true);
            return new(new Lease(this));
        }
        private sealed class Lease(FakeReservation owner):IDisposable
        {public void Dispose()=>Interlocked.Exchange(ref owner._held,0);}
    }

    private sealed class AdjustableClock(DateTimeOffset now):TimeProvider
    {
        internal DateTimeOffset Now=now;
        public override DateTimeOffset GetUtcNow()=>Now;
    }

    private sealed class Fake:IPrinterJobPermissionNative
    {
        internal string? Actor="fake-interactive-logon";
        internal string? QueueFingerprint=PrinterJobPermissionContractTests.QueueFingerprint;
        internal PrinterNativeJob? Current=Job();
        internal bool DenyOpen,ApplyWrite=true;
        internal PrintNativeWriteResult WriteResult=PrintNativeWriteResult.Accepted;
        internal int Opens,Writes,Reads,Disposals,WriteHandle,ObjectGeneration;
        internal Action<int>? BeforeRead;
        internal Action? BeforeWrite,AfterWrite;
        public string? InteractiveActor()=>Actor;
        public string? ReadQueueFingerprint(string queue)=>QueueFingerprint;
        public PrinterJobHandleResult OpenJob(string queue,int id)
        {var idNumber=Interlocked.Increment(ref Opens);return DenyOpen?new(null,true):new(new Handle(this,idNumber,ObjectGeneration));}
        private sealed class Handle(Fake f,int handleId,int generation):IPrinterJobPermissionHandle
        {
            public PrinterNativeJob? Read(){var n=Interlocked.Increment(ref f.Reads);f.BeforeRead?.Invoke(n);return generation==f.ObjectGeneration?f.Current:null;}
            public PrintNativeWriteResult Set(PrinterJobControlAction action)
            {
                Interlocked.Increment(ref f.Writes);f.WriteHandle=handleId;f.BeforeWrite?.Invoke();
                if(f.WriteResult==PrintNativeWriteResult.Accepted&&f.ApplyWrite&&f.Current is {} job)
                    f.Current=job with {State=action==PrinterJobControlAction.Pause?PrintJobState.Paused:PrintJobState.Normal};
                f.AfterWrite?.Invoke();return f.WriteResult;
            }
            public void Dispose()=>Interlocked.Increment(ref f.Disposals);
        }
    }
}
