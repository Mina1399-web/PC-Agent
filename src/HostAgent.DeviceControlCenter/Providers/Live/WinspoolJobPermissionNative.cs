using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using HostAgent.DeviceControlCenter.Models;
using Microsoft.Win32.SafeHandles;

namespace HostAgent.DeviceControlCenter.Providers.Live;

// Native adapter supplies read-only snapshot evidence and retained-job permission proof.
// MS-RPRN job-object handle name: "<printer>, Job <id>"; GetJob/SetJob
// accept a job-object handle with matching JobId. Win32 wrapper support
// and actual Windows permission/readback remain a separate practical gate.
// No job content read/write, no elevation, no queue-wide action or fallback.
internal sealed class WinspoolJobPermissionNative:IPrinterJobPermissionNative
{
    internal const uint JobAccessAdminister=0x10,JobAccessRead=0x20,PrinterAccessUse=0x8;
    private const uint PrinterOptionNoCache=1;
    private const int ErrorAccessDenied=5,ErrorInsufficientBuffer=122;
    internal const uint MaximumBuffer=128*1024;
    private const int MaximumString=512;

    internal static bool ValidQueueName(string? name)
    {
        if(string.IsNullOrWhiteSpace(name)||name.Length>260||name!=name.Trim()||
            name.Any(c=>char.IsControl(c)||c==','||c=='/'))return false;
        if(!name.Contains('\\'))return name is not ("." or "..");
        if(!name.StartsWith("\\\\",StringComparison.Ordinal))return false;
        var parts=name[2..].Split('\\');
        return parts.Length==2&&parts.All(p=>p.Length>0&&p==p.Trim()&&p is not ("." or ".."));
    }

    public string? InteractiveActor()
    {
        try
        {
            if(!OperatingSystem.IsWindows()||!Environment.UserInteractive)return null;
            using var currentThread=WindowsIdentity.GetCurrent(ifImpersonating:true);
            if(currentThread is not null)return null; // never use borrowed/system impersonation
            using var process=Process.GetCurrentProcess();
            if(process.SessionId<=0||!IsActiveSession(process.SessionId))return null;
            // WindowsPrincipal membership checks require duplicating a primary token for the check.
            // Request only Query and Duplicate on our own token; never impersonate or elevate.
            using var identity=WindowsIdentity.GetCurrent(TokenAccessLevels.Query|TokenAccessLevels.Duplicate);
            if(identity.User is not {} sid||!identity.IsAuthenticated||identity.IsSystem)return null;
            var principal=new WindowsPrincipal(identity);
            if(!principal.IsInRole(new SecurityIdentifier(WellKnownSidType.InteractiveSid,null))||
                principal.IsInRole(new SecurityIdentifier(WellKnownSidType.ServiceSid,null)))return null;
            if(!GetTokenElevation(identity.AccessToken,20,out var elevation,sizeof(int),out var elevationBytes)||
                elevationBytes!=sizeof(int)||elevation!=0)return null;
            var size=Marshal.SizeOf<TokenStatistics>();
            if(!GetTokenStatistics(identity.AccessToken,10,out var statistics,size,out var statsBytes)||statsBytes!=size)return null;
            // SID + logon session ID, retained internally only; no wire/user output.
            return $"{sid.Value}|{process.SessionId}|{statistics.AuthenticationId.HighPart:X8}:{statistics.AuthenticationId.LowPart:X8}";
        }
        catch(Exception){return null;}
    }

    // WTSConnectState (8) returns WTS_CONNECTSTATE_CLASS; only WTSActive (0)
    // is an actively connected logged-in session. Disconnected/unknown fails closed.
    private static bool IsActiveSession(int sessionId)
    {
        IntPtr buffer = IntPtr.Zero;
        try
        {
            return WTSQuerySessionInformationW(IntPtr.Zero, (uint)sessionId, 8, out buffer, out var bytes) &&
                buffer != IntPtr.Zero && bytes == sizeof(int) && IsActiveSessionState(Marshal.ReadInt32(buffer), bytes);
        }
        finally { if (buffer != IntPtr.Zero) WTSFreeMemory(buffer); }
    }

    internal static bool IsActiveSessionState(int state, uint bytes) => bytes == sizeof(int) && state == 0;

    public string? ReadQueueFingerprint(string queue)
    {
        var actor=InteractiveActor();
        if(!ValidQueueName(queue)||actor is null)return null;
        using var handle=Open(queue,PrinterAccessUse,out _);
        if(handle is null)return null;
        return ReadQueueFingerprint(handle,queue,actor);
    }

    private string? ReadQueueFingerprint(SafePrinterHandle handle,string queue,string actor,int? expectedCount=null) =>
        WithBuffer((IntPtr buffer,uint bytes,out uint needed)=>GetPrinterW(handle,2,buffer,bytes,out needed),
            (buffer,bytes)=>
            {
                if(bytes<Marshal.SizeOf<PrinterInfo2>())return null;
                var info=Marshal.PtrToStructure<PrinterInfo2>(buffer);
                if(expectedCount is int count&&info.Jobs!=(uint)count)return null;
                var name=ReadString(buffer,bytes,info.PrinterName,Marshal.SizeOf<PrinterInfo2>());
                var port=ReadString(buffer,bytes,info.PortName,Marshal.SizeOf<PrinterInfo2>());
                if(name is null||port is null||!string.Equals(name,queue,StringComparison.Ordinal)||
                    !string.Equals(actor,InteractiveActor(),StringComparison.Ordinal))return null;
                return $"{name}|{port}";
            });

    // The WPF enumeration supplies only a bounded set of job IDs. The displayed
    // control rows themselves are built exclusively from the native snapshot,
    // not from WPF timestamps, submitter strings or job state.
    internal IReadOnlyList<PrintJobRecord>? ReadControlJobs(string queue,string queueFingerprint,
        IReadOnlyList<int> jobIds,DateTimeOffset measuredAt,CancellationToken token)
    {
        if(!ValidQueueName(queue)||jobIds.Count>PrinterJobControlPreview.MaxJobsPerPrinter||
            jobIds.Any(id=>id<=0)||jobIds.Distinct().Count()!=jobIds.Count)return null;
        var actor=InteractiveActor();
        if(actor is null)return null;
        using var handle=Open(queue,PrinterAccessUse,out _);
        if(handle is null||!string.Equals(ReadQueueFingerprint(handle,queue,actor,jobIds.Count),queueFingerprint,StringComparison.Ordinal))return null;
        var result=new List<PrintJobRecord>();
        foreach(var id in jobIds)
        {
            token.ThrowIfCancellationRequested();
            var job=WithBuffer((IntPtr buffer,uint bytes,out uint needed)=>GetJobW(handle,(uint)id,1,buffer,bytes,out needed),
                (buffer,bytes)=>ParseJob(buffer,bytes,queue,id));
            if(job is null||job.SubmittedAt>measuredAt)return null;
            result.Add(new PrintJobRecord{JobId=job.JobId,IdentityFingerprint=job.Fingerprint,
                SubmittedAt=job.SubmittedAt,State=job.State});
        }
        token.ThrowIfCancellationRequested();
        return string.Equals(ReadQueueFingerprint(handle,queue,actor,jobIds.Count),queueFingerprint,StringComparison.Ordinal)
            ?result.AsReadOnly():null;
    }

    public PrinterJobHandleResult OpenJob(string queue,int jobId)
    {
        var actor=InteractiveActor();
        if(!ValidQueueName(queue)||jobId<=0||actor is null)return new(null);
        var name=FormattableString.Invariant($"{queue}, Job {jobId}");
        var handle=Open(name,JobAccessAdminister|JobAccessRead,out var denied);
        if(handle is not null&&!string.Equals(actor,InteractiveActor(),StringComparison.Ordinal)){handle.Dispose();return new(null,true);}
        return new(handle is null?null:new JobHandle(this,handle,queue,jobId,actor),denied);
    }

    private static SafePrinterHandle? Open(string name,uint access,out bool denied)
    {
        var defaults=new PrinterDefaults{DesiredAccess=access};
        var options=new PrinterOptions{Size=(uint)Marshal.SizeOf<PrinterOptions>(),Flags=PrinterOptionNoCache};
        var ok=OpenPrinter2W(name,out var handle,ref defaults,ref options);
        var error=Marshal.GetLastWin32Error();
        denied=!ok&&error==ErrorAccessDenied;
        if(!ok||handle is null||handle.IsInvalid){handle?.Dispose();return null;}
        return handle;
    }

    private sealed class JobHandle(WinspoolJobPermissionNative native,SafePrinterHandle handle,string queue,int jobId,string actor):IPrinterJobPermissionHandle
    {
        public PrinterNativeJob? Read()
        {
            if(handle.IsClosed||!string.Equals(actor,native.InteractiveActor(),StringComparison.Ordinal))return null;
            return WithBuffer((IntPtr buffer,uint bytes,out uint needed)=>GetJobW(handle,(uint)jobId,1,buffer,bytes,out needed),
                (buffer,bytes)=>ParseJob(buffer,bytes,queue,jobId));
        }

        public PrintNativeWriteResult Set(PrinterJobControlAction action)
        {
            if(handle.IsClosed||!string.Equals(actor,native.InteractiveActor(),StringComparison.Ordinal))return PrintNativeWriteResult.Denied;
            uint command=action switch{PrinterJobControlAction.Pause=>1,PrinterJobControlAction.Resume=>2,_=>0};
            if(command==0)return PrintNativeWriteResult.Denied;
            var ok=SetJobW(handle,(uint)jobId,0,IntPtr.Zero,command);
            var error=Marshal.GetLastWin32Error();
            return ok?PrintNativeWriteResult.Accepted:error==ErrorAccessDenied?
                PrintNativeWriteResult.Denied:PrintNativeWriteResult.Uncertain;
        }
        public void Dispose()=>handle.Dispose();
    }

    internal static PrinterNativeJob? ParseJob(IntPtr buffer,uint bytes,string queue,int jobId)
    {
        var header=Marshal.SizeOf<JobInfo1>();
        if(buffer==IntPtr.Zero||bytes<header||bytes>MaximumBuffer||jobId<=0||!ValidQueueName(queue))return null;
        var info=Marshal.PtrToStructure<JobInfo1>(buffer);
        if(info.JobId!=(uint)jobId)return null;
        var name=ReadString(buffer,bytes,info.PrinterName,header);
        var submitter=ReadString(buffer,bytes,info.UserName,header);
        if(name is null||submitter is null||!string.Equals(name,queue,StringComparison.Ordinal))return null;
        // An unfamiliar driver-specific status string cannot safely be reduced
        // to paused/printing; never parse localized text as authorization.
        if(info.StatusText!=IntPtr.Zero&&ReadString(buffer,bytes,info.StatusText,header,allowEmpty:true)!="")
            return null;
        var submitted=ReadSubmitted(info.Submitted);
        if(submitted is null)return null;
        var fingerprint=PrintJobIdentity.ComputeFingerprint(queue,jobId,submitted,submitter);
        var state=ReadState(info.Status);
        return fingerprint is null||state==PrintJobState.Unknown?null:
            new(queue,jobId,fingerprint,submitted.Value,state);
    }

    internal static PrintJobState ReadState(uint status)
    {
        const uint paused=1,error=2,deleting=4,spooling=8,printing=16,offline=32,
            paperOut=64,printed=128,deleted=256,blocked=512,intervention=1024,restart=2048,
            complete=4096,retained=8192,rendering=16384;
        const uint known=paused|error|deleting|spooling|printing|offline|paperOut|printed|
            deleted|blocked|intervention|restart|complete|retained|rendering;
        if((status&~known)!=0)return PrintJobState.Unknown;
        if((status&(deleting|deleted))!=0)return PrintJobState.Deleting;
        if((status&(printed|complete))!=0)return PrintJobState.Completed;
        if((status&(error|offline|paperOut|blocked|intervention))!=0)return PrintJobState.Error;
        if((status&(restart|retained|rendering))!=0)return PrintJobState.Unknown;
        if((status&paused)!=0)return PrintJobState.Paused;
        if((status&printing)!=0)return PrintJobState.Printing;
        if((status&spooling)!=0)return PrintJobState.Spooling;
        return PrintJobState.Normal;
    }

    private static DateTimeOffset? ReadSubmitted(SystemTime t)
    {
        try
        {
            // JOB_INFO_1.Submitted is UTC according to Win32.
            var date=new DateTimeOffset(t.Year,t.Month,t.Day,t.Hour,t.Minute,t.Second,t.Milliseconds,TimeSpan.Zero);
            return date<=DateTimeOffset.UnixEpoch?null:date;
        }
        catch(ArgumentOutOfRangeException){return null;}
    }

    private delegate bool BufferQuery(IntPtr buffer,uint bytes,out uint needed);
    private static T? WithBuffer<T>(BufferQuery query,Func<IntPtr,uint,T?> parse) where T:class
    {
        if(query(IntPtr.Zero,0,out var needed)||Marshal.GetLastWin32Error()!=ErrorInsufficientBuffer||
            needed==0||needed>MaximumBuffer)return null;
        var buffer=Marshal.AllocHGlobal((int)needed);
        try
        {
            // Single bounded allocation and one native read, no retry.
            Marshal.Copy(new byte[(int)needed],0,buffer,(int)needed);
            if(!query(buffer,needed,out var written)||written==0||written>needed)return null;
            return parse(buffer,written);
        }
        finally
        {
            // Raw native structures may contain a document title or submitter;
            // do not read/log those titles and zero the ephemeral buffer.
            Marshal.Copy(new byte[(int)needed],0,buffer,(int)needed);
            Marshal.FreeHGlobal(buffer);
        }
    }

    internal static string? ReadString(IntPtr buffer,uint bytes,IntPtr pointer,int header,bool allowEmpty=false)
    {
        if(pointer==IntPtr.Zero||buffer==IntPtr.Zero||bytes>MaximumBuffer||bytes<2||header<0||bytes<header)return null;
        long offset;
        try{offset=checked(pointer.ToInt64()-buffer.ToInt64());}catch(OverflowException){return null;}
        if(offset<header||offset>bytes-2||offset%2!=0)return null;
        var limit=(int)Math.Min(MaximumString+1,(bytes-offset)/2);
        for(var i=0;i<limit;i++)
        {
            var c=Marshal.ReadInt16(pointer,i*2);
            if(c==0)return i==0?(allowEmpty?"":null):Marshal.PtrToStringUni(pointer,i);
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SystemTime{public ushort Year,Month,DayOfWeek,Day,Hour,Minute,Second,Milliseconds;}
    [StructLayout(LayoutKind.Sequential)]
    internal struct JobInfo1
    {
        public uint JobId;
        public IntPtr PrinterName,MachineName,UserName,Document,Datatype,StatusText;
        public uint Status,Priority,Position,TotalPages,PagesPrinted;
        public SystemTime Submitted;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct PrinterInfo2
    {
        public IntPtr ServerName,PrinterName,ShareName,PortName,DriverName,Comment,Location,DevMode,
            SepFile,PrintProcessor,Datatype,Parameters,SecurityDescriptor;
        public uint Attributes,Priority,DefaultPriority,StartTime,UntilTime,Status,Jobs,AveragePpm;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct PrinterDefaults{public IntPtr Datatype,DevMode;public uint DesiredAccess;}
    [StructLayout(LayoutKind.Sequential)]
    private struct PrinterOptions{public uint Size,Flags;}
    [StructLayout(LayoutKind.Sequential)]
    private struct Luid{public uint LowPart;public int HighPart;}
    [StructLayout(LayoutKind.Sequential)]
    private struct TokenStatistics
    {
        public Luid TokenId,AuthenticationId;
        public long ExpirationTime;
        public int TokenType,ImpersonationLevel;
        public uint DynamicCharged,DynamicAvailable,GroupCount,PrivilegeCount;
        public Luid ModifiedId;
    }

    private sealed class SafePrinterHandle:SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafePrinterHandle():base(true){}
        protected override bool ReleaseHandle()=>ClosePrinter(handle);
    }

    [DllImport("winspool.drv",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenPrinter2W(string printer,out SafePrinterHandle handle,
        ref PrinterDefaults defaults,ref PrinterOptions options);
    [DllImport("winspool.drv",ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClosePrinter(IntPtr handle);
    [DllImport("winspool.drv",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPrinterW(SafePrinterHandle handle,uint level,IntPtr buffer,uint bytes,out uint needed);
    [DllImport("winspool.drv",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetJobW(SafePrinterHandle handle,uint jobId,uint level,IntPtr buffer,uint bytes,out uint needed);
    [DllImport("winspool.drv",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetJobW(SafePrinterHandle handle,uint jobId,uint level,IntPtr buffer,uint command);
    [DllImport("wtsapi32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server,uint sessionId,int informationClass,out IntPtr buffer,out uint bytesReturned);
    [DllImport("wtsapi32.dll",ExactSpelling=true)]
    private static extern void WTSFreeMemory(IntPtr buffer);
    [DllImport("advapi32.dll",EntryPoint="GetTokenInformation",ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenElevation(SafeAccessTokenHandle token,int informationClass,out int value,int bytes,out int needed);
    [DllImport("advapi32.dll",EntryPoint="GetTokenInformation",ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenStatistics(SafeAccessTokenHandle token,int informationClass,out TokenStatistics value,int bytes,out int needed);
}
