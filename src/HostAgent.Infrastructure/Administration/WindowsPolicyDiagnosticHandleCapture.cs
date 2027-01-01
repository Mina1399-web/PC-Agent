using System.Collections.Immutable;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using HostAgent.Infrastructure.Security;
using HostAgent.Core.Contracts;
using Microsoft.Win32.SafeHandles;

namespace HostAgent.Infrastructure.Administration;

// Source-only fixed path capture. No caller path, no acquisition of the policy mutex,
// no sentinel, no write, no repair. The future caller must provide independently
// established installed identity and quiescence, then compare TWO captures.
internal static class WindowsPolicyDiagnosticHandleCapture
{
    private const uint ReadAttributes = 0x80, ReadControl = 0x20000, GenericRead = 0x80000000;
    private const uint OpenExisting = 3, OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
    private sealed record Held(string Path, SafeFileHandle Handle, bool Directory,
        SecurityIdentifier? Principal, PolicyDiagnosticObjectStamp Stamp) : IDisposable
    {
        public void Dispose() => Handle.Dispose();
    }

    internal static PolicyDiagnosticHandleCapture? TryCapture(SecurityIdentifier serviceSid) =>
        CaptureCore(serviceSid, includeHelperMarker:false,out _)?.Capture;

    // Future installed Helper caller must hold its existing policy mutex; no authority
    // or dispatcher wiring is supplied by the capture itself. Unlike the diagnostic CLI,
    // the Helper must preserve the full legacy V2 journal bound, not a 16 KiB inspection cap.
    internal static HelperProtectedPolicyCapture? TryCaptureForHelper(SecurityIdentifier serviceSid) =>
        CaptureCore(serviceSid, includeHelperMarker:true,out _);

    internal static HelperProtectedPolicyCapture? TryCaptureForHelper(SecurityIdentifier serviceSid,out SecretUpgradeRefusalStage reason) =>
        CaptureCore(serviceSid,includeHelperMarker:true,out reason);

    private static HelperProtectedPolicyCapture? CaptureCore(SecurityIdentifier serviceSid, bool includeHelperMarker,out SecretUpgradeRefusalStage reason)
    {
        reason=SecretUpgradeRefusalStage.CaptureRoot;
        if (!OperatingSystem.IsWindows() || serviceSid is null) return null;
        var held = new List<Held>();
        try
        {
            var root = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
            var drive = Path.GetPathRoot(root);
            if (drive is not { Length: 3 } || drive[1] != ':' || drive[2] != '\\' ||
                new DriveInfo(drive).DriveType != DriveType.Fixed) return null;
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

            // Hold each ancestor from drive root to ProgramData, without delete-sharing.
            // No-follow plus same-handle final path and re-open checks reject substitutions.
            var ancestorPaths = new List<string> { drive };
            var current = drive;
            foreach (var segment in root[drive.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                ancestorPaths.Add(current);
            }
            if (ancestorPaths.Count > 16) return null;
            reason=SecretUpgradeRefusalStage.CaptureAncestors;
            foreach (var path in ancestorPaths) held.Add(Open(path, true, null));
            var ancestorCount = held.Count;

            var serviceDir = Path.Combine(root, "HostAgent");
            var helperDir = Path.Combine(root, "HostAgent.Helper");
            reason=SecretUpgradeRefusalStage.CaptureServiceDirectory;
            held.Add(Open(serviceDir, true, serviceSid));
            reason=SecretUpgradeRefusalStage.CaptureHelperDirectory;
            held.Add(Open(helperDir, true, system));
            reason=SecretUpgradeRefusalStage.CaptureServiceProjection;
            held.Add(Open(Path.Combine(serviceDir, "service.json"), false, serviceSid));
            reason=SecretUpgradeRefusalStage.CaptureHelperProjection;
            held.Add(Open(Path.Combine(helperDir, "helper.json"), false, system));
            reason=SecretUpgradeRefusalStage.CaptureIdentityFile;
            held.Add(Open(Path.Combine(serviceDir, "policy-install-identity.json"), false, serviceSid));
            reason=SecretUpgradeRefusalStage.CaptureJournalFile;
            held.Add(Open(Path.Combine(serviceDir, "policy-generation.journal"), false, serviceSid));
            reason=SecretUpgradeRefusalStage.CaptureMarker;
            var markerPath = Path.Combine(helperDir, "disable-remediation");
            var marker = includeHelperMarker ? OpenOptionalMarker(markerPath, system) : null;
            if (marker is not null) held.Add(marker);

            PolicyDiagnosticHandleSet Set(IReadOnlyList<PolicyDiagnosticObjectStamp> stamps) =>
                new(stamps.Take(ancestorCount).ToImmutableArray(), stamps[ancestorCount], stamps[ancestorCount + 1],
                    stamps[ancestorCount + 2], stamps[ancestorCount + 3], stamps[ancestorCount + 4], stamps[ancestorCount + 5]);

            reason=SecretUpgradeRefusalStage.CaptureObjects;
            var before = Set(held.Select(x => x.Stamp).ToArray());
            if (held.Select(x => (x.Stamp.VolumeSerial, x.Stamp.FileId)).Distinct().Count() != held.Count ||
                held.Any(x => x.Stamp.VolumeSerial != held[0].Stamp.VolumeSerial))
                return null;

            reason=SecretUpgradeRefusalStage.CaptureRead;
            var content = new PolicyDiagnosticCapturedContent(
                ReadBounded(held[ancestorCount + 2], 16_384), ReadBounded(held[ancestorCount + 3], 16_384),
                ReadBounded(held[ancestorCount + 4], 2048), ReadBounded(held[ancestorCount + 5],
                    includeHelperMarker ? PolicyGenerationJournalV2Codec.MaximumJournalBytes : 16_384));

            reason=SecretUpgradeRefusalStage.CaptureReopen;
            var after = new List<PolicyDiagnosticObjectStamp>();
            foreach (var item in held)
            {
                var stamp = Observe(item.Path, item.Handle, item.Directory, item.Principal);
                if (stamp != item.Stamp) return null;
                using var reopened = Open(item.Path, item.Directory, item.Principal);
                if (reopened.Stamp != stamp) return null;
                after.Add(stamp);
            }
            if (includeHelperMarker && marker is null)
            {
                // Missing means exactly ERROR_FILE_NOT_FOUND in the already held and
                // ACL-validated directory. Access denied, path loss and other failures
                // are not absence. Repeat after all other evidence has been captured.
                using var reopenedMarker = OpenOptionalMarker(markerPath, system);
                if (reopenedMarker is not null) return null;
            }
            reason=SecretUpgradeRefusalStage.None;
            return new(new(before, Set(after), content), marker?.Stamp);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception or
            ArgumentException or InvalidOperationException or System.Security.SecurityException or NotSupportedException)
        {
            // Fixed typed refusal; never propagate file names, raw ACL or receipt contents.
            return null;
        }
        finally
        {
            for (var index = held.Count - 1; index >= 0; index--) held[index].Dispose();
        }
    }

    // Service-only fixed-path capture. The service cannot read the Helper's
    // protected directory; its own V2 journal binds the full validated pair.
    // The witness is distinct from a normal service-writable protected file.
    internal static ServiceWriterWitnessCapture? TryCaptureServiceWriterWitness(SecurityIdentifier serviceSid)
    {
        if (!SecretWriterCommitWitness.IsInstalledServiceActor(serviceSid)) return null;
        var held=new List<Held>();
        try
        {
            var root=Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
            var drive=Path.GetPathRoot(root);
            if(drive is not {Length:3}||drive[1]!=':'||drive[2]!='\\'||new DriveInfo(drive).DriveType!=DriveType.Fixed)return null;
            var current=drive;held.Add(Open(current,true,null));
            foreach(var segment in root[drive.Length..].Split('\\',StringSplitOptions.RemoveEmptyEntries))
            {
                current=Path.Combine(current,segment);held.Add(Open(current,true,null));
            }
            if(held.Count>16)return null;
            var directory=Path.Combine(root,"HostAgent");
            held.Add(Open(directory,true,serviceSid));
            var service=Open(Path.Combine(directory,"service.json"),false,serviceSid);held.Add(service);
            var identity=Open(Path.Combine(directory,"policy-install-identity.json"),false,serviceSid);held.Add(identity);
            var journal=Open(Path.Combine(directory,"policy-generation.journal"),false,serviceSid);held.Add(journal);
            var serviceBytes=ReadBounded(service,16_384).ToArray();
            var identityBytes=ReadBounded(identity,2048).ToArray();
            var journalBytes=ReadBounded(journal,PolicyGenerationJournalV2Codec.MaximumJournalBytes).ToArray();
            var observation=SecretWriterCommitWitness.ObserveServiceState(serviceBytes,identityBytes,journalBytes,
                PolicyDiagnosticInspection.ReadRegisteredInstalledVersion,out var prior,out var purpose);
            if(observation is null)return null;
            // No caller-supplied path or operation ID: only the current validated
            // committed installer operation determines the exact filename.
            var witnessPath=Path.Combine(directory,"secret-install-commit-"+observation.InstallOperationId.ToString("N")+".json");
            var witness=Open(witnessPath,false,null);held.Add(witness);
            PolicyDiagnosticObjectStamp ObserveWitness(Held file)
            {
                var stamp=Observe(file.Path,file.Handle,false,null);
                var descriptor=ReadDescriptor(file.Handle);
                if(!ValidateCommitWitnessDescriptor(descriptor,serviceSid))
                    throw new UnauthorizedAccessException("secret_witness_acl_invalid");
                return stamp with {SecurityDescriptorSha256=Convert.ToHexString(SHA256.HashData(descriptor))};
            }
            var witnessStamp=ObserveWitness(witness);
            if(witnessStamp with {SecurityDescriptorSha256=null} != witness.Stamp)return null;
            var witnessBytes=ReadBounded(witness,2048).ToArray();
            var installation=SecretWriterCommitWitness.Parse(witnessBytes,observation,DateTimeOffset.UtcNow);
            if(installation is null)return null;
            // A prior pre-audit migration needs a second, independently written
            // pre-install witness (not merely the prior product/image identity).
            Held? baselineFile=null;string? baselinePath=null;byte[]? baselineBytes=null;
            PreAuditBaselineEvidence? baseline=null;PolicyDiagnosticObjectStamp? baselineStamp=null;
            if(prior is not null&&prior.Identity==PreAuditWriterBaseline.InternalPrebeta121)
            {
                baselinePath=Path.Combine(directory,"secret-preaudit-baseline-"+prior.OperationId.ToString("N")+".json");
                baselineFile=OpenOptionalMarker(baselinePath,serviceSid);
                if(baselineFile is not null)
                {
                    held.Add(baselineFile);
                    baselineStamp=ObserveWitness(baselineFile);
                    if(baselineStamp!=baselineFile.Stamp)return null;
                    baselineBytes=ReadBounded(baselineFile,2048).ToArray();
                    baseline=PreAuditWriterBaseline.Parse(baselineBytes,prior);
                    if(baseline is null||baseline.ObservedAtUtc>installation.CommittedAtUtc)return null;
                }
            }
            if(held.Any(x=>x.Stamp.VolumeSerial!=held[0].Stamp.VolumeSerial||x.Stamp.FileId==0)||
                held.Select(x=>(x.Stamp.VolumeSerial,x.Stamp.FileId)).Distinct().Count()!=held.Count)return null;
            var stable=ImmutableArray.CreateBuilder<PolicyDiagnosticObjectStamp>(held.Count);
            foreach(var item in held)
            {
                bool isWitness=ReferenceEquals(item,witness)||ReferenceEquals(item,baselineFile);
                var before=ReferenceEquals(item,witness)?witnessStamp:ReferenceEquals(item,baselineFile)?baselineStamp!:item.Stamp;
                var after=isWitness?ObserveWitness(item):Observe(item.Path,item.Handle,item.Directory,item.Principal);
                if(after!=before)return null;
                using var reopened=Open(item.Path,item.Directory,item.Principal);
                if((isWitness?ObserveWitness(reopened):reopened.Stamp)!=after)return null;
                stable.Add(after);
            }
            if(baselinePath is not null&&baselineFile is null)
            {
                using var reopenedBaseline=OpenOptionalMarker(baselinePath,serviceSid);
                if(reopenedBaseline is not null)return null;
            }
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach(var content in new[]{serviceBytes,identityBytes,journalBytes,witnessBytes})
                hash.AppendData(SHA256.HashData(content));
            if(baselineBytes is not null)hash.AppendData(SHA256.HashData(baselineBytes));
            return new(installation,stable.MoveToImmutable(),Convert.ToHexString(hash.GetHashAndReset()),prior,purpose,baseline);
        }
        catch(Exception){return null;}
        finally{for(var index=held.Count-1;index>=0;index--)held[index].Dispose();}
    }

    internal static bool ValidateCommitWitnessDescriptor(byte[] bytes,SecurityIdentifier serviceSid)
    {
        try
        {
            var raw=new RawSecurityDescriptor(bytes,0);
            var admins=new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null);
            var system=new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null);
            var required=ControlFlags.DiscretionaryAclPresent|ControlFlags.DiscretionaryAclProtected;
            if(serviceSid.Equals(admins)||serviceSid.Equals(system)||raw.Owner is null||!admins.Equals(raw.Owner)||
                (raw.ControlFlags&required)!=required||raw.DiscretionaryAcl is not {Count:3} acl)return false;
            var seen=new HashSet<SecurityIdentifier>();
            foreach(var entry in acl)
            {
                if(entry is not CommonAce {IsCallback:false,AceQualifier:AceQualifier.AccessAllowed,AceFlags:AceFlags.None} ace||
                    !seen.Add(ace.SecurityIdentifier))return false;
                var requiredRights=ace.SecurityIdentifier.Equals(admins)||ace.SecurityIdentifier.Equals(system)
                    ?FileSystemRights.FullControl:ace.SecurityIdentifier.Equals(serviceSid)
                    ?FileSystemRights.ReadAndExecute|FileSystemRights.Synchronize:(FileSystemRights)0;
                if(requiredRights==0||ace.AccessMask!=(int)requiredRights)return false;
            }
            return seen.SetEquals(new[]{admins,system,serviceSid});
        }
        catch(Exception){return false;}
    }

    // Verify both installed binaries through the same no-follow handle primitive.
    // The paths are fixed by the x64 per-machine package, never supplied by the caller.
    internal static bool VerifyFixedInstalledBinaries(InstallerBinaryIdentity expected)
    {
        var held = new List<Held>();
        try
        {
            var root = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
            var drive = Path.GetPathRoot(root);
            if (drive is not { Length: 3 } || drive[1] != ':' || drive[2] != '\\' ||
                new DriveInfo(drive).DriveType != DriveType.Fixed) return false;
            var current = drive;
            held.Add(Open(current, true, null));
            foreach (var segment in root[drive.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                held.Add(Open(current, true, null));
            }
            if (held.Count > 16) return false;
            var install = Path.Combine(root, "HostAgent");
            var serviceDirectory = Path.Combine(install, "Service");
            var helperDirectory = Path.Combine(install, "Helper");
            held.Add(Open(install, true, null));
            held.Add(Open(serviceDirectory, true, null));
            held.Add(Open(helperDirectory, true, null));
            var servicePath = Path.Combine(serviceDirectory, "HostAgent.Service.exe");
            var helperPath = Path.Combine(helperDirectory, "HostAgent.Helper.exe");
            bool ConfiguredPathsMatch() =>
                string.Equals(InstalledPolicyIdentityFile.ReadServiceBinaryPath("HostAgent"), servicePath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(InstalledPolicyIdentityFile.ReadServiceBinaryPath("HostAgent.Helper"), helperPath, StringComparison.OrdinalIgnoreCase);
            if (!ConfiguredPathsMatch()) return false;
            var service = Open(servicePath, false, null);
            held.Add(service);
            var helper = Open(helperPath, false, null);
            held.Add(helper);
            if (held.Any(x => x.Stamp.VolumeSerial != held[0].Stamp.VolumeSerial || x.Stamp.FileId == 0) ||
                held.Select(x => (x.Stamp.VolumeSerial, x.Stamp.FileId)).Distinct().Count() != held.Count ||
                !string.Equals(HashBoundedBinary(service), expected.ServiceBinarySha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(HashBoundedBinary(helper), expected.HelperBinarySha256, StringComparison.OrdinalIgnoreCase))
                return false;
            foreach (var item in held)
            {
                var stamp = Observe(item.Path, item.Handle, item.Directory, item.Principal);
                if (stamp != item.Stamp) return false;
                using var reopened = Open(item.Path, item.Directory, item.Principal);
                if (reopened.Stamp != stamp) return false;
            }
            return ConfiguredPathsMatch();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            Win32Exception or ArgumentException or InvalidOperationException or System.Security.SecurityException or NotSupportedException)
        { return false; }
        finally { for (var index = held.Count - 1; index >= 0; index--) held[index].Dispose(); }
    }

    // Closed secret-store readback only: a service-owned directory + known enum, no caller file path.
    // Read ciphertext on the same validated no-follow handle; no provisioning or DPAPI here.
    internal static byte[] ReadProtectedSecretCiphertext(string directoryPath, SecretName name, SecurityIdentifier principal)
    {
        if (!OperatingSystem.IsWindows() || !Enum.IsDefined(name)) throw new InvalidDataException("secret_readback_invalid");
        var held = new List<Held>();
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is null || !principal.Equals(identity.User)) throw new UnauthorizedAccessException("secret_identity_mismatch");
            var directory = Path.GetFullPath(directoryPath).TrimEnd('\\');
            var drive = Path.GetPathRoot(directory);
            if (drive is not { Length: 3 } || drive[1] != ':' || drive[2] != '\\' ||
                new DriveInfo(drive).DriveType != DriveType.Fixed || directory.Length <= drive.Length)
                throw new InvalidDataException("secret_readback_invalid");
            var segments = directory[drive.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length is < 1 or > 16) throw new InvalidDataException("secret_readback_invalid");
            var current = drive;
            held.Add(Open(current, true, null));
            for (var index = 0; index < segments.Length; index++)
            {
                current = Path.Combine(current, segments[index]);
                held.Add(Open(current, true, index == segments.Length - 1 ? principal : null));
            }
            var target = Open(Path.Combine(directory, name + ".dpapi"), false, principal);
            held.Add(target);
            if (held.Any(x => x.Stamp.VolumeSerial != held[0].Stamp.VolumeSerial || x.Stamp.FileId == 0) ||
                held.Select(x => (x.Stamp.VolumeSerial, x.Stamp.FileId)).Distinct().Count() != held.Count)
                throw new InvalidDataException("secret_readback_invalid");
            var bytes = ReadBounded(target, 16_384);
            foreach (var item in held)
            {
                var stamp = Observe(item.Path, item.Handle, item.Directory, item.Principal);
                if (stamp != item.Stamp) throw new InvalidDataException("secret_readback_changed");
                using var reopened = Open(item.Path, item.Directory, item.Principal);
                if (reopened.Stamp != stamp) throw new InvalidDataException("secret_readback_changed");
            }
            return bytes.ToArray();
        }
        finally { for (var index = held.Count - 1; index >= 0; index--) held[index].Dispose(); }
    }
    private static string HashBoundedBinary(Held file)
    {
        // These are the package's .exe entry points, not arbitrary DLLs or user files.
        const ulong maximum = 64UL * 1024 * 1024;
        if (file.Directory || file.Stamp.Length < 1 || file.Stamp.Length > maximum)
            throw new InvalidDataException("policy_diagnostic_binary_size_invalid");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long position = 0;
        var length = checked((long)file.Stamp.Length);
        while (position < length)
        {
            var count = RandomAccess.Read(file.Handle, buffer.AsSpan(0, (int)Math.Min(buffer.Length, length - position)), position);
            if (count == 0) throw new InvalidDataException("policy_diagnostic_binary_read_incomplete");
            hash.AppendData(buffer.AsSpan(0, count));
            position += count;
        }
        if (RandomAccess.Read(file.Handle, buffer.AsSpan(0, 1), position) != 0)
            throw new InvalidDataException("policy_diagnostic_binary_length_changed");
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static Held? OpenOptionalMarker(string path, SecurityIdentifier principal) =>
        OpenOptionalActivationFile(path,principal,allowConcurrentFileWrites:false);

    private static Held? OpenOptionalActivationFile(string path, SecurityIdentifier principal,bool allowConcurrentFileWrites)
    {
        // Optional protected files require a no-follow open and validated identity.
        // An empty marker is valid; never infer absence from File.Exists.
        var handle = CreateFileW(path, GenericRead | ReadControl, allowConcurrentFileWrites ? FileShare.ReadWrite : FileShare.Read, IntPtr.Zero,
            OpenExisting, OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error == 2) return null; // ERROR_FILE_NOT_FOUND only.
            throw new Win32Exception(error, "helper_marker_open_failed");
        }
        try { return new(path, handle, false, principal, Observe(path, handle, false, principal)); }
        catch { handle.Dispose(); throw; }
    }

    // Used only by the admin upgrade preflight while holding the existing policy
    // mutex. Retain all fixed-path handles (no delete sharing), validate owner,
    // DACL, reparse/hardlink/path identity, then recheck after the read transaction.
    // Both existing WAL/SHM are required for normal SQLite read-only access.
    // A clean checkpointed DB without BOTH sidecars is supported only while a
    // second DB handle denies all concurrent write/delete access, from before
    // the absence recheck until after the final identity/absence recheck.
    internal static SecretUpgradeActivationState ReadProtectedUpgradeActivation(SecurityIdentifier serviceSid,
        Func<string,bool,SecretUpgradeActivationState> read,out SecretUpgradeRefusalStage reason) =>
        ReadProtectedUpgradeActivationCore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "HostAgent"),serviceSid,read,out reason);

    // Internal seam for isolated synthetic fixtures; the production entry point
    // fixes the directory and filename above, never accepts a caller's path.
    internal static SecretUpgradeActivationState ReadProtectedUpgradeActivationCore(string directory,SecurityIdentifier serviceSid,
        Func<string,bool,SecretUpgradeActivationState> read,out SecretUpgradeRefusalStage reason)
    {
        reason=SecretUpgradeRefusalStage.ActivationRoot;
        var held=new List<Held>();
        Held? writeExclusion=null;
        try
        {
            directory=Path.GetFullPath(directory);
            var root=Path.GetDirectoryName(directory);
            if(root is null)return SecretUpgradeActivationState.Unverified;
            var drive=Path.GetPathRoot(root);
            if(drive is not {Length:3}||drive[1]!=':'||drive[2]!='\\'||new DriveInfo(drive).DriveType!=DriveType.Fixed)return SecretUpgradeActivationState.Unverified;
            var current=drive;held.Add(Open(current,true,null));
            foreach(var segment in root[drive.Length..].Split('\\',StringSplitOptions.RemoveEmptyEntries))
            {current=Path.Combine(current,segment);held.Add(Open(current,true,null));}
            if(held.Count>16)return SecretUpgradeActivationState.Unverified;
            reason=SecretUpgradeRefusalStage.ActivationDirectory;
            held.Add(Open(directory,true,serviceSid));
            var path=Path.Combine(directory,"host-agent.db");
            reason=SecretUpgradeRefusalStage.ActivationDatabase;
            var database=Open(path,false,serviceSid,allowConcurrentFileWrites:true);
            held.Add(database);
            reason=SecretUpgradeRefusalStage.ActivationWal;
            var wal=OpenOptionalActivationFile(path+"-wal",serviceSid,allowConcurrentFileWrites:true);
            if(wal is not null)held.Add(wal);
            reason=SecretUpgradeRefusalStage.ActivationShm;
            var shm=OpenOptionalActivationFile(path+"-shm",serviceSid,allowConcurrentFileWrites:true);
            if(shm is not null)held.Add(shm);
            reason=SecretUpgradeRefusalStage.ActivationSidecarMismatch;
            if((wal is null)!=(shm is null))return SecretUpgradeActivationState.Unverified;
            var immutable=wal is null;
            if(immutable)
            {
                reason=SecretUpgradeRefusalStage.ActivationWriteExclusion;
                // The original DB handle pins identity. The second handle will
                // fail if ANY existing file handle has write/delete access.
                writeExclusion=Open(path,false,serviceSid);
                if(!SameIdentity(database.Stamp,writeExclusion.Stamp))return SecretUpgradeActivationState.Unverified;
                reason=SecretUpgradeRefusalStage.ActivationWal;
                using(var check=OpenOptionalActivationFile(path+"-wal",serviceSid,true))if(check is not null)return SecretUpgradeActivationState.Unverified;
                reason=SecretUpgradeRefusalStage.ActivationShm;
                using(var check=OpenOptionalActivationFile(path+"-shm",serviceSid,true))if(check is not null)return SecretUpgradeActivationState.Unverified;
            }
            reason=SecretUpgradeRefusalStage.ActivationJournal;
            using(var journal=OpenOptionalMarker(path+"-journal",serviceSid))if(journal is not null)return SecretUpgradeActivationState.Unverified;
            reason=SecretUpgradeRefusalStage.ActivationObjects;
            if(held.Any(x=>x.Stamp.VolumeSerial!=held[0].Stamp.VolumeSerial||x.Stamp.FileId==0)||
                held.Select(x=>(x.Stamp.VolumeSerial,x.Stamp.FileId)).Distinct().Count()!=held.Count)return SecretUpgradeActivationState.Unverified;
            reason=SecretUpgradeRefusalStage.ActivationRead;
            var result=read(path,immutable);
            reason=SecretUpgradeRefusalStage.ActivationReopen;
            foreach(var item in held)
            {
                // In the normal WAL route telemetry may append concurrently;
                // SQLite owns the snapshot. The immutable route additionally
                // requires the DB's complete stamp to match under write exclusion.
                var stamp=Observe(item.Path,item.Handle,item.Directory,item.Principal);
                using var reopened=Open(item.Path,item.Directory,item.Principal,allowConcurrentFileWrites:!item.Directory&&!immutable);
                if(!SameIdentity(item.Stamp,stamp)||!SameIdentity(stamp,reopened.Stamp))return SecretUpgradeActivationState.Unverified;
                if(immutable&&item==database&&(writeExclusion!.Stamp!=stamp||stamp!=reopened.Stamp))return SecretUpgradeActivationState.Unverified;
            }
            if(immutable)
            {
                if(writeExclusion!.Stamp!=Observe(path,writeExclusion.Handle,false,serviceSid))return SecretUpgradeActivationState.Unverified;
                reason=SecretUpgradeRefusalStage.ActivationWal;
                using(var check=OpenOptionalActivationFile(path+"-wal",serviceSid,true))if(check is not null)return SecretUpgradeActivationState.Unverified;
                reason=SecretUpgradeRefusalStage.ActivationShm;
                using(var check=OpenOptionalActivationFile(path+"-shm",serviceSid,true))if(check is not null)return SecretUpgradeActivationState.Unverified;
            }
            reason=SecretUpgradeRefusalStage.ActivationJournal;
            using(var journal=OpenOptionalMarker(path+"-journal",serviceSid))if(journal is not null)return SecretUpgradeActivationState.Unverified;
            reason=result==SecretUpgradeActivationState.Unverified?SecretUpgradeRefusalStage.ActivationRead:SecretUpgradeRefusalStage.None;
            return result;
        }
        catch(Exception){return SecretUpgradeActivationState.Unverified;}
        finally{writeExclusion?.Dispose();foreach(var item in held)item.Dispose();}
    }

    private static bool SameIdentity(PolicyDiagnosticObjectStamp first,PolicyDiagnosticObjectStamp second)=>
        first.VolumeSerial==second.VolumeSerial&&first.FileId==second.FileId&&first.Attributes==second.Attributes&&
        first.SecurityDescriptorSha256==second.SecurityDescriptorSha256;
    private static Held Open(string path, bool directory, SecurityIdentifier? principal, bool allowConcurrentFileWrites = false)
    {
        var handle = CreateFileW(path, directory ? ReadAttributes | (principal is null ? 0u : ReadControl) : GenericRead | ReadControl,
            directory || allowConcurrentFileWrites ? FileShare.ReadWrite : FileShare.Read, IntPtr.Zero,
            OpenExisting, OpenReparsePoint | (directory ? BackupSemantics : 0u), IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new IOException("policy_diagnostic_open_failed");
        }
        try { return new(path, handle, directory, principal, Observe(path, handle, directory, principal)); }
        catch { handle.Dispose(); throw; }
    }

    private static PolicyDiagnosticObjectStamp Observe(string path, SafeFileHandle handle, bool directory,
        SecurityIdentifier? principal)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw new IOException("policy_diagnostic_metadata_failed");
        var attributes = (FileAttributes)info.Attributes;
        if ((attributes & FileAttributes.ReparsePoint) != 0 ||
            ((attributes & FileAttributes.Directory) != 0) != directory ||
            (!directory && info.NumberOfLinks != 1))
            throw new UnauthorizedAccessException("policy_diagnostic_object_invalid");

        if (directory && (!GetFileInformationByHandleEx(handle, 23, out var caseFlags, sizeof(uint)) || caseFlags != 0))
            throw new UnauthorizedAccessException("policy_diagnostic_directory_case_unproven");

        var buffer = new StringBuilder(1024);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        const string prefix = @"\\?\";
        var nativePath = buffer.ToString();
        if (length == 0 || length >= buffer.Capacity || !nativePath.StartsWith(prefix, StringComparison.Ordinal) ||
            !string.Equals(nativePath[prefix.Length..].TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("policy_diagnostic_path_mismatch");

        string? aclHash = null;
        if (principal is not null)
        {
            var descriptor = ReadDescriptor(handle);
            if (!ValidateHandleSecurityDescriptor(descriptor, principal, directory))
                throw new UnauthorizedAccessException("policy_diagnostic_acl_invalid");
            aclHash = Convert.ToHexString(SHA256.HashData(descriptor));
        }
        return new(info.VolumeSerial, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow, attributes,
            ((ulong)info.FileSizeHigh << 32) | info.FileSizeLow,
            ((long)info.LastWriteHigh << 32) | info.LastWriteLow, aclHash);
    }

    private static ImmutableArray<byte> ReadBounded(Held file, int maximum)
    {
        if (file.Directory || file.Stamp.Length < 1 || file.Stamp.Length > (ulong)maximum)
            throw new InvalidDataException("policy_diagnostic_size_invalid");
        var bytes = new byte[checked((int)file.Stamp.Length)];
        var total = 0;
        while (total < bytes.Length)
        {
            var count = RandomAccess.Read(file.Handle, bytes.AsSpan(total), total);
            if (count == 0) throw new InvalidDataException("policy_diagnostic_read_incomplete");
            total += count;
        }
        Span<byte> extra = stackalloc byte[1];
        if (RandomAccess.Read(file.Handle, extra, total) != 0)
            throw new InvalidDataException("policy_diagnostic_length_changed");
        return bytes.ToImmutableArray();
    }

    // Same-handle owner+DACL only. Reject null/missing DACL and unrecognized/callback
    // ACEs before reusing the existing production policy ACL rules.
    internal static bool ValidateHandleSecurityDescriptor(byte[] bytes, SecurityIdentifier principal, bool directory)
    {
        try
        {
            var raw = new RawSecurityDescriptor(bytes, 0);
            if ((raw.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0 ||
                raw.DiscretionaryAcl is null || raw.DiscretionaryAcl.Count == 0 || raw.Owner is null ||
                raw.DiscretionaryAcl.Cast<GenericAce>().Any(ace => ace is not CommonAce common ||
                    common.IsCallback || common.AceQualifier is not (AceQualifier.AccessAllowed or AceQualifier.AccessDenied)))
                return false;
            if (directory)
            {
                var security = new DirectorySecurity();
                security.SetSecurityDescriptorBinaryForm(bytes, AccessControlSections.Owner | AccessControlSections.Access);
                _ = HostAgentDataDirectory.ValidateSecurity(security, principal);
            }
            else
            {
                var security = new FileSecurity();
                security.SetSecurityDescriptorBinaryForm(bytes, AccessControlSections.Owner | AccessControlSections.Access);
                HelperProtectedFiles.ValidateSecurity(security, principal);
            }
            return true;
        }
        catch (Exception error) when (error is ArgumentException or UnauthorizedAccessException or
            InvalidOperationException or System.Security.SecurityException or OverflowException)
        { return false; }
    }

    private static byte[] ReadDescriptor(SafeFileHandle handle)
    {
        var error = GetSecurityInfo(handle, 1, 0x1 | 0x4, out _, out _, out _, out _, out var descriptor);
        try
        {
            if (error != 0 || descriptor == IntPtr.Zero) throw new IOException("policy_diagnostic_security_read_failed");
            var length = GetSecurityDescriptorLength(descriptor);
            if (length is 0 or > 65_536) throw new IOException("policy_diagnostic_security_size_invalid");
            var bytes = new byte[checked((int)length)];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            return bytes;
        }
        finally { if (descriptor != IntPtr.Zero) _ = LocalFree(descriptor); }
    }

    // Win32 BY_HANDLE_FILE_INFORMATION uses DWORD pairs for FILETIME and includes
    // dwVolumeSerialNumber. All fields are 32-bit; no native pointer or alignment gap.
    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint Attributes, CreationLow, CreationHigh, LastAccessLow, LastAccessHigh,
            LastWriteLow, LastWriteHigh, VolumeSerial, FileSizeHigh, FileSizeLow,
            NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation information);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out uint value, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint size, uint flags);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int GetSecurityInfo(SafeFileHandle handle, int objectType, int securityInformation,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr securityDescriptor);
    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
