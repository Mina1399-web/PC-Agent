#requires -Version 7.0
# Build-time only, on a fresh unsigned non-bundled win-x64 Service publish.
param([Parameter(Mandatory)][string]$ServicePublishDirectory,[switch]$VerifyOnly)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest

# ID 0 is used by other service/framework loggers. The other IDs are the fixed
# ServiceWarningEvents IDs. EventLogLogger supplies one already formatted string.
[uint32[]]$ids=0,2101,2102,2103,2104,2201,2202,2203,2301,2302,2303,2304,2305
function New-MessageTable([uint32[]]$MessageIds) {
    $stream=[IO.MemoryStream]::new()
    $writer=[IO.BinaryWriter]::new($stream)
    try {
        # One block per ID, with a single UTF-16 message entry: "%1\0".
        # MESSAGE_RESOURCE_ENTRY is DWORD-aligned (4-byte header + 6-byte text + 2 padding).
        $writer.Write([uint32]$MessageIds.Count)
        $offset=4+12*$MessageIds.Count
        foreach($id in $MessageIds){
            $writer.Write($id);$writer.Write($id);$writer.Write([uint32]$offset);$offset+=12
        }
        foreach($id in $MessageIds){
            $writer.Write([uint16]12);$writer.Write([uint16]1)
            $writer.Write([Text.Encoding]::Unicode.GetBytes("%1`0"));$writer.Write([uint16]0)
        }
        return ,$stream.ToArray()
    } finally {$writer.Dispose();$stream.Dispose()}
}
function Read-NonResourcePe([string]$Path) {
    $bytes=[IO.File]::ReadAllBytes($Path)
    $stream=[IO.MemoryStream]::new($bytes,$false)
    $pe=[System.Reflection.PortableExecutable.PEReader]::new($stream)
    try {
        $headers=$pe.PEHeaders;$header=$headers.PEHeader
        if($null -eq $header -or $headers.CoffHeader.Machine -ne [System.Reflection.PortableExecutable.Machine]::Amd64 -or
            $header.CertificateTableDirectory.Size -ne 0 -or $headers.CorHeader){throw 'event_resource_not_unsigned_native_x64'}
        $end=$header.SizeOfHeaders
        $sections=@();$relocOffset=$null
        foreach($section in $headers.SectionHeaders){
            $end=[Math]::Max($end,$section.PointerToRawData+$section.SizeOfRawData)
            if($section.Name -ceq '.rsrc'){continue}
            $raw=[byte[]]::new($section.SizeOfRawData)
            [Array]::Copy($bytes,$section.PointerToRawData,$raw,0,$raw.Length)
            $hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($raw))
            $virtualAddress=$section.VirtualAddress
            if($section.Name -ceq '.reloc'){
                # UpdateResource may grow .rsrc and shift the following relocation
                # section. The loader finds its unchanged table through this directory.
                $relocOffset=$header.BaseRelocationTableDirectory.RelativeVirtualAddress-$section.VirtualAddress
                if($relocOffset -lt 0 -or $header.BaseRelocationTableDirectory.Size -le 0 -or
                    $relocOffset+$header.BaseRelocationTableDirectory.Size -gt $section.SizeOfRawData){throw 'event_resource_relocation_directory_invalid'}
                $virtualAddress='relocation-directory-relative:'+ $relocOffset
            }
            $sections+=($section.Name+':'+$virtualAddress+':'+$section.VirtualSize+':'+$section.SizeOfRawData+':'+$section.SectionCharacteristics+':'+$hash)
        }
        # Updating resources in an executable with a bundle/SFX overlay is unsafe.
        if($end -ne $bytes.Length){throw 'event_resource_pe_overlay_not_supported'}
        if($null -eq $relocOffset){throw 'event_resource_relocation_directory_invalid'}
        $directories=@(foreach($property in $header.PSObject.Properties | Where-Object {$_.Name -like '*Directory'} | Sort-Object Name){
            if($property.Name -in @('ResourceTableDirectory','CertificateTableDirectory')){continue}
            $value=$property.Value
            $rva=if($property.Name -ceq 'BaseRelocationTableDirectory'){$relocOffset}else{$value.RelativeVirtualAddress}
            $property.Name+':'+$rva+':'+$value.Size
        })
        return [pscustomobject]@{Entry=$header.AddressOfEntryPoint;ImageBase=$header.ImageBase;Subsystem=$header.Subsystem;Characteristics=$headers.CoffHeader.Characteristics;DllCharacteristics=$header.DllCharacteristics;Sections=($sections -join '|');Directories=($directories -join '|')}
    } finally {$pe.Dispose();$stream.Dispose()}
}
if(-not $IsWindows){throw 'event_resource_windows_required'}
$root=[IO.Path]::GetFullPath($ServicePublishDirectory)
foreach($name in @('HostAgent.Service.exe','HostAgent.Service.dll','HostAgent.Service.deps.json','HostAgent.Service.runtimeconfig.json')){
    $item=Get-Item -LiteralPath (Join-Path $root $name) -Force
    if($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'event_resource_publish_path_invalid'}
    for($cursor=$item.Directory;$null -ne $cursor;$cursor=$cursor.Parent){if($cursor.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'event_resource_publish_path_invalid'}}
}
$exe=Join-Path $root 'HostAgent.Service.exe'
$version=[Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
if($version.ProductName -cne 'Host Agent V1'){throw 'event_resource_product_identity_invalid'}
if(-not ('HostAgentBuild.EventResources' -as [type])){
    Add-Type -TypeDefinition @"
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
namespace HostAgentBuild {
  public static class EventResources {
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true, ExactSpelling=true)] static extern IntPtr BeginUpdateResourceW(string file, bool deleteExisting);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true, ExactSpelling=true)] static extern bool UpdateResourceW(IntPtr handle, IntPtr type, IntPtr name, ushort language, byte[] data, uint length);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true, ExactSpelling=true)] static extern bool EndUpdateResourceW(IntPtr handle, bool discard);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true, ExactSpelling=true)] static extern IntPtr LoadLibraryExW(string file, IntPtr reserved, uint flags);
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool FreeLibrary(IntPtr module);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true, ExactSpelling=true)] static extern int FormatMessageW(uint flags, IntPtr source, uint id, uint language, StringBuilder buffer, int size, IntPtr[] args);
    static void Check(bool success) { if(!success) throw new Win32Exception(Marshal.GetLastWin32Error()); }
    public static void Write(string path, byte[] data) {
      var handle=BeginUpdateResourceW(path,false);Check(handle!=IntPtr.Zero);
      try {
        Check(UpdateResourceW(handle,(IntPtr)11,(IntPtr)1,0,data,(uint)data.Length));
        Check(UpdateResourceW(handle,(IntPtr)11,(IntPtr)1,0x409,data,(uint)data.Length));
      } catch { EndUpdateResourceW(handle,true);throw; }
      Check(EndUpdateResourceW(handle,false));
    }
    public static void Verify(string path, uint[] ids) {
      // Load as data/image resource only; never execute the apphost.
      var module=LoadLibraryExW(path,IntPtr.Zero,0x22);Check(module!=IntPtr.Zero);
      const string insertion="HostAgent synthetic event: 100% complete";
      var arg=Marshal.StringToHGlobalUni(insertion);
      try {
        foreach(var id in ids) foreach(uint language in new uint[]{0,0x409}) {
          var buffer=new StringBuilder(256);
          var length=FormatMessageW(0x00000800|0x00002000, module,id,language,buffer,buffer.Capacity,new IntPtr[]{arg});
          Check(length>0);
          if(buffer.ToString()!=insertion) throw new InvalidOperationException("event_resource_template_mismatch");
        }
      } finally { Marshal.FreeHGlobal(arg);FreeLibrary(module); }
    }
  }
}
"@
}
if($VerifyOnly){[HostAgentBuild.EventResources]::Verify($exe,$ids);return}
$before=Read-NonResourcePe $exe
# Work on a private new copy; any failed verification leaves the publish original intact.
$temp=Join-Path $root ('.HostAgent.Service.event-'+[guid]::NewGuid().ToString('N')+'.exe')
try {
    [IO.File]::Copy($exe,$temp,$false)
    [HostAgentBuild.EventResources]::Write($temp,(New-MessageTable $ids))
    $after=Read-NonResourcePe $temp
    foreach($property in @('Entry','ImageBase','Subsystem','Characteristics','DllCharacteristics','Sections','Directories')){
        if($after.$property -cne $before.$property){throw 'event_resource_non_resource_pe_changed'}
    }
    $afterVersion=[Diagnostics.FileVersionInfo]::GetVersionInfo($temp)
    if($afterVersion.ProductName -cne $version.ProductName -or $afterVersion.ProductVersion -cne $version.ProductVersion -or $afterVersion.FileVersion -cne $version.FileVersion){throw 'event_resource_product_metadata_changed'}
    [HostAgentBuild.EventResources]::Verify($temp,$ids)
    [IO.File]::Move($temp,$exe,$true)
} finally {if([IO.File]::Exists($temp)){[IO.File]::Delete($temp)}}
