using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Providers.Live;

internal readonly record struct PrinterJobReservation(IDisposable? Lease,bool Busy=false);
internal interface IPrinterJobReservationProvider
{
    PrinterJobReservation TryAcquire(PrinterJobControlTarget target);
}

// OS-visible reservation for HostAgent instances, not a claim to lock
// third-party printing software. Exact queue/job only; use the ID rather
// than the fingerprint in the name so a recycled id cannot overlap. No ACL
// changes, no elevation; inaccessible, abandoned or foreign-object names
// are denied. Mutex is owned and disposed on the single native worker.
internal sealed class NamedPrinterJobReservation:IPrinterJobReservationProvider
{
    internal static string? NameFor(PrinterJobControlTarget target)
    {
        if(target is null||target.JobId<=0||!WinspoolJobPermissionNative.ValidQueueName(target.PrinterStableId))return null;
        var canonical=target.PrinterStableId!.ToUpperInvariant()+"\0"+target.JobId.ToString(CultureInfo.InvariantCulture);
        return "Global\\HostAgent.PrintJobControl."+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    public PrinterJobReservation TryAcquire(PrinterJobControlTarget target)
    {
        var name=NameFor(target);
        if(name is null)return new(null);
        Mutex? mutex=null;
        try
        {
            mutex=new Mutex(initiallyOwned:false,name);
            if(!mutex.WaitOne(0)){mutex.Dispose();return new(null,true);}
            return new(new Lease(mutex));
        }
        catch(AbandonedMutexException)
        {
            // WaitOne has acquired ownership but prior completion is unknown.
            try{mutex?.ReleaseMutex();}catch(ApplicationException){}
            mutex?.Dispose();return new(null);
        }
        catch(Exception){mutex?.Dispose();return new(null);}
    }

    private sealed class Lease(Mutex mutex):IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if(_disposed)return;
            _disposed=true;
            try{mutex.ReleaseMutex();}finally{mutex.Dispose();}
        }
    }
}
