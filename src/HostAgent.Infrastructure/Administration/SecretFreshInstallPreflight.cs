using Microsoft.Win32;
using System.Security.Principal;

namespace HostAgent.Infrastructure.Administration;

// A fresh install is supported only with positive absence of the machine's
// prior registration, fixed installed tree, services and both protected roots.
public static class SecretFreshInstallPreflight
{
    public static bool ProvesFreshInstall()
    {
        try
        {
            if(!OperatingSystem.IsWindows()||!Environment.Is64BitProcess)return false;
            using var user=WindowsIdentity.GetCurrent();
            if(!new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))return false;
            var programData=Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            var programFiles=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            return ProvesAbsence(PolicyDiagnosticInspection.ProvesNoRelatedProduct,
                ()=>FixedChildAbsent(programData,"HostAgent"),()=>FixedChildAbsent(programData,"HostAgent.Helper"),
                ()=>FixedChildAbsent(programFiles,"HostAgent"),()=>ServicesAbsent());
        }
        catch(Exception){return false;}
    }

    internal static bool ProvesAbsence(Func<bool> noProduct,Func<bool> serviceDataAbsent,
        Func<bool> helperDataAbsent,Func<bool> installationAbsent,Func<bool> servicesAbsent)
    {
        try
        {
            // Recheck the fixed paths and MSI registration to refuse unstable captures.
            bool Capture()=>noProduct()&&serviceDataAbsent()&&helperDataAbsent()&&installationAbsent()&&servicesAbsent();
            return Capture()&&Capture();
        }
        catch(Exception){return false;}
    }

    private static bool ServicesAbsent()
    {
        using var machine=RegistryKey.OpenBaseKey(RegistryHive.LocalMachine,RegistryView.Registry64);
        using var services=machine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services",writable:false);
        if(services is null)return false;
        using var service=services.OpenSubKey("HostAgent",writable:false);
        using var helper=services.OpenSubKey("HostAgent.Helper",writable:false);
        return service is null&&helper is null;
    }

    private static bool FixedChildAbsent(string parent,string name)
    {
        if(!Path.IsPathFullyQualified(parent))return false;
        var root=Path.GetFullPath(parent);
        var drive=Path.GetPathRoot(root);
        if(drive is not {Length:3}||drive[1]!=':'||drive[2]!='\\'||new DriveInfo(drive).DriveType!=DriveType.Fixed)return false;
        // Do not infer absence on a missing/reparse parent. Only the exact fixed
        // child may be missing; any other exception (including denied) is unknown.
        for(DirectoryInfo? directory=new DirectoryInfo(root);directory is not null;directory=directory.Parent)
        {
            var attrs=File.GetAttributes(directory.FullName);
            if((attrs&FileAttributes.Directory)==0||(attrs&FileAttributes.ReparsePoint)!=0)return false;
        }
        try{_ = File.GetAttributes(Path.Combine(root,name));return false;}
        catch(FileNotFoundException){return true;}
    }
}
