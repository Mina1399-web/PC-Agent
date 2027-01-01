using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using HostAgent.DeviceControlCenter.Models;
using Microsoft.Win32.SafeHandles;

namespace HostAgent.DeviceControlCenter.Providers.Live;

internal readonly record struct PrinterJobReservation(IDisposable? Lease,bool Busy=false);
internal interface IPrinterJobReservationProvider
{
    PrinterJobReservation TryAcquire(PrinterJobControlTarget target);
}

// Same-user cross-process reservation. The Windows private namespace boundary
// requires the actual current user SID; its namespace and mutex DACL are
// explicit owner-only and independently validated. Different users' aliases
// do not identify the same namespace. No public Global mutex fallback.
// Other OS-authorized users/apps may independently use the spooler; retained
// object identity + fresh permission + readback, not this lease, bound those
// races. No elevation, ACL change to an existing object or persistent file.
internal sealed class NamedPrinterJobReservation:IPrinterJobReservationProvider
{
    private const string Alias="HostAgentPrintJobsV1";
    private const string BoundaryName="HostAgent.PrintJobControl.UserBoundary.V1";
    private const int ErrorAlreadyExists=183;
    private const uint WaitObject0=0,WaitAbandoned=0x80,WaitTimeout=0x102;
    internal const uint MutexRights=0x00100000|0x00020000|0x1; // synchronize/read-control/modify
    internal const uint NamespaceRights=0x000F0000|0x000F; // directory standard-required/query/traverse/create object/subdirectory
    // DescriptorMatches verifies owner AND group as well as the protected DACL.
    private const uint OwnerGroupAndDacl=0x1|0x2|0x4;
    private const int KernelObject=6;
    private const uint MaximumDescriptor=64*1024;

    internal static string? NameFor(PrinterJobControlTarget target)
    {
        if(target is null||target.JobId<=0||!WinspoolJobPermissionNative.ValidQueueName(target.PrinterStableId))return null;
        var canonical=target.PrinterStableId!.ToUpperInvariant()+"\0"+target.JobId.ToString(CultureInfo.InvariantCulture);
        return Alias+"\\Job_"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    internal static byte[] DescriptorFor(SecurityIdentifier sid,uint rights)
    {
        var descriptor=new RawSecurityDescriptor($"O:{sid.Value}G:{sid.Value}D:P(A;;0x{rights:X8};;;{sid.Value})");
        var data=new byte[descriptor.BinaryLength];descriptor.GetBinaryForm(data,0);return data;
    }

    internal static bool DescriptorMatches(byte[] data,SecurityIdentifier owner,uint rights)
    {
        try
        {
            var descriptor=new RawSecurityDescriptor(data,0);
            if(!Equals(descriptor.Owner,owner)||!Equals(descriptor.Group,owner)||
                (descriptor.ControlFlags&ControlFlags.DiscretionaryAclPresent)==0||
                (descriptor.ControlFlags&ControlFlags.DiscretionaryAclProtected)==0||
                descriptor.DiscretionaryAcl is not {Count:1} acl||
                acl[0] is not CommonAce ace||ace.AceQualifier!=AceQualifier.AccessAllowed||
                ace.AceFlags!=AceFlags.None||!Equals(ace.SecurityIdentifier,owner))return false;
            // Descriptor construction uses object-specific numeric rights, not generic mapping.
            return rights is MutexRights or NamespaceRights && unchecked((uint)ace.AccessMask)==rights;
        }
        catch(Exception){return false;}
    }

    public PrinterJobReservation TryAcquire(PrinterJobControlTarget target)
    {
        var name=NameFor(target);
        if(name is null)return new(null);
        IntPtr boundary=IntPtr.Zero,space=IntPtr.Zero,sidMemory=IntPtr.Zero,descriptorMemory=IntPtr.Zero;
        SafeWaitHandle? mutex=null;
        var acquired=false;
        try
        {
            var actual=new WinspoolJobPermissionNative().InteractiveActor();
            if(actual is null)return new(null);
            using var identity=WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            if(identity.User is not {} sid||!actual.StartsWith(sid.Value+"|",StringComparison.Ordinal))return new(null);
            var sidData=new byte[sid.BinaryLength];sid.GetBinaryForm(sidData,0);
            sidMemory=Marshal.AllocHGlobal(sidData.Length);
            Marshal.Copy(sidData,0,sidMemory,sidData.Length);
            boundary=CreateBoundaryDescriptorW(BoundaryName,0);
            if(boundary==IntPtr.Zero||!AddSIDToBoundaryDescriptor(ref boundary,sidMemory))return new(null);
            var descriptor=DescriptorFor(sid,NamespaceRights);
            descriptorMemory=Marshal.AllocHGlobal(descriptor.Length);
            Marshal.Copy(descriptor,0,descriptorMemory,descriptor.Length);
            var attributes=new SecurityAttributes{Length=Marshal.SizeOf<SecurityAttributes>(),Descriptor=descriptorMemory};
            space=CreatePrivateNamespaceW(ref attributes,boundary,Alias);
            if(space==IntPtr.Zero)
            {
                if(Marshal.GetLastWin32Error()!=ErrorAlreadyExists)return new(null);
                space=OpenPrivateNamespaceW(boundary,Alias);
            }
            if(space==IntPtr.Zero||!ValidateKernelObject(space,sid,NamespaceRights))return new(null);
            var mutexDescriptor=DescriptorFor(sid,MutexRights);
            if(mutexDescriptor.Length!=descriptor.Length)return new(null);
            Marshal.Copy(mutexDescriptor,0,descriptorMemory,mutexDescriptor.Length);
            mutex=CreateMutexExW(ref attributes,name,0,MutexRights);
            if(mutex is null||mutex.IsInvalid||!ValidateKernelObject(mutex.DangerousGetHandle(),sid,MutexRights))return new(null);
            // Same actual process token/logon through both protected opens.
            if(!string.Equals(actual,new WinspoolJobPermissionNative().InteractiveActor(),StringComparison.Ordinal))return new(null);
            switch(WaitForSingleObject(mutex,0))
            {
                case WaitObject0:acquired=true;break;
                case WaitAbandoned:
                    acquired=true;return new(null); // previous completion is unknown
                case WaitTimeout:return new(null,true);
                default:return new(null);
            }
            var lease=new Lease(mutex,space);
            mutex=null;space=IntPtr.Zero;acquired=false; // transfer both owned handles
            return new(lease);
        }
        catch(Exception){return new(null);}
        finally
        {
            if(mutex is not null)
            {
                try{if(acquired&&!mutex.IsInvalid)_=ReleaseMutex(mutex);}finally{mutex.Dispose();}
            }
            if(space!=IntPtr.Zero)_=ClosePrivateNamespace(space,0);
            if(boundary!=IntPtr.Zero)DeleteBoundaryDescriptor(boundary);
            if(sidMemory!=IntPtr.Zero)Marshal.FreeHGlobal(sidMemory);
            if(descriptorMemory!=IntPtr.Zero)Marshal.FreeHGlobal(descriptorMemory);
        }
    }

    private static bool ValidateKernelObject(IntPtr handle,SecurityIdentifier sid,uint rights)
    {
        IntPtr descriptor=IntPtr.Zero;
        try
        {
            if(GetSecurityInfo(handle,KernelObject,OwnerGroupAndDacl,out _,out _,out _,out _,out descriptor)!=0||
                descriptor==IntPtr.Zero)return false;
            var bytes=GetSecurityDescriptorLength(descriptor);
            if(bytes==0||bytes>MaximumDescriptor)return false;
            var data=new byte[(int)bytes];Marshal.Copy(descriptor,data,0,data.Length);
            return DescriptorMatches(data,sid,rights);
        }
        finally{if(descriptor!=IntPtr.Zero)_=LocalFree(descriptor);}
    }

    private sealed class Lease(SafeWaitHandle mutex,IntPtr space):IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if(_disposed)return;_disposed=true;
            try
            {
                if(!ReleaseMutex(mutex))throw new InvalidOperationException("printer_reservation_release_failed");
            }
            finally
            {
                try{mutex.Dispose();}finally{_=ClosePrivateNamespace(space,0);}
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length; public IntPtr Descriptor;
        [MarshalAs(UnmanagedType.Bool)]public bool InheritHandle;
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern IntPtr CreateBoundaryDescriptorW(string name,uint flags);
    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddSIDToBoundaryDescriptor(ref IntPtr boundary,IntPtr sid);
    [DllImport("kernel32.dll",ExactSpelling=true)]
    private static extern void DeleteBoundaryDescriptor(IntPtr boundary);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern IntPtr CreatePrivateNamespaceW(ref SecurityAttributes attributes,IntPtr boundary,string alias);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern IntPtr OpenPrivateNamespaceW(IntPtr boundary,string alias);
    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.U1)]
    private static extern bool ClosePrivateNamespace(IntPtr handle,uint flags);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern SafeWaitHandle CreateMutexExW(ref SecurityAttributes attributes,string name,uint flags,uint access);
    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    private static extern uint WaitForSingleObject(SafeWaitHandle handle,uint milliseconds);
    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseMutex(SafeWaitHandle mutex);
    [DllImport("advapi32.dll",ExactSpelling=true)]
    private static extern uint GetSecurityInfo(IntPtr handle,int objectType,uint securityInfo,
        out IntPtr owner,out IntPtr group,out IntPtr dacl,out IntPtr sacl,out IntPtr descriptor);
    [DllImport("advapi32.dll",ExactSpelling=true)]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll",ExactSpelling=true)]
    private static extern IntPtr LocalFree(IntPtr memory);
}
