using System.ComponentModel;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;
using HostAgent.NotificationCenter.Models;

namespace HostAgent.NotificationCenter.Persistence;

public sealed record LocalNotificationPreferenceStoreInitializationResult(
    bool Succeeded,
    LocalNotificationPreferenceFileStore? Store,
    NotificationPreferenceRecord? Record,
    string Code);

[SupportedOSPlatform("windows")]
public sealed class LocalNotificationPreferenceStoreInitializer
{
    public const string CurrentUserFileName = "notification-preferences.store";
    public static NotificationPreferenceTarget CurrentUserTarget { get; } = new("hostagent.desktop/current-user");

    private static readonly FileSystemRights WriteRights =
        FileSystemRights.WriteData | FileSystemRights.AppendData |
        FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories |
        FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes |
        FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
    private static readonly SecurityIdentifier LocalSystemSid =
        new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdministratorsSid =
        new(WellKnownSidType.BuiltinAdministratorsSid, null);

    private readonly NotificationPreferenceTarget _target;
    private readonly string _filePath;
    private readonly TimeSpan _lockTimeout;

    public LocalNotificationPreferenceStoreInitializer(
        NotificationPreferenceTarget? target,
        string directoryPath,
        string fileName,
        TimeSpan lockTimeout)
    {
        if (target is null || !NotificationPreferenceTarget.IsValid(target.TargetId))
            throw new ArgumentException("A valid target is required.", nameof(target));
        if (string.IsNullOrWhiteSpace(directoryPath))
            throw new ArgumentException("A local directory path is required.", nameof(directoryPath));
        if (!IsSimpleLocalFileName(fileName))
            throw new ArgumentException("A simple local file name is required.", nameof(fileName));
        if (lockTimeout <= TimeSpan.Zero || lockTimeout > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(lockTimeout));

        _target = target;
        _filePath = Path.Combine(
            LocalNotificationPreferenceFileStore.ValidateDirectoryPath(directoryPath), fileName);
        _lockTimeout = lockTimeout;
    }

    private static bool HasSingleLink(string path)
    {
        using var handle = OpenFileForMetadata(path, 0, 7, IntPtr.Zero, 3, 128, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException();
        if (!GetFileInformationByHandle(handle, out var information)) throw new IOException();
        return information.NumberOfLinks == 1;
    }

    public static LocalNotificationPreferenceStoreInitializer ForCurrentUser(TimeSpan lockTimeout) => new(
        CurrentUserTarget,
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HostAgent.NotificationCenter"),
        CurrentUserFileName,
        lockTimeout);

    public Task<LocalNotificationPreferenceStoreInitializationResult> InitializeAsync(
        CancellationToken cancellationToken = default) =>
        Task.Run(() => InitializeCore(cancellationToken));

    private LocalNotificationPreferenceStoreInitializationResult InitializeCore(
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return Failed(PersistenceCodes.Canceled);

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var directoryPath = Path.GetDirectoryName(_filePath)!;
            using var initializationLock = AcquireInitializationLock(cancellationToken);
            if (!TryPrepareTrustedDirectory(directoryPath, identity, out var directoryCode))
                return Failed(directoryCode);
            if (cancellationToken.IsCancellationRequested) return Failed(PersistenceCodes.Canceled);
            if (File.Exists(_filePath)) return OpenExisting(cancellationToken);

            var encoded = NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff);
            if (!encoded.Succeeded) return Failed(encoded.Code);
            var record = CreateProtectedFile(encoded.Bytes, identity);
            var store = CreateTrustedStore();
            var read = store.ReadAsync(_target, cancellationToken).GetAwaiter().GetResult();
            if (read.Status != NotificationPreferenceStoreReadStatus.Available ||
                read.Record is null ||
                !Equals(read.Record.Target, _target) ||
                read.Record.Revision != record.Revision ||
                !read.Record.Bytes.Span.SequenceEqual(record.Bytes.Span))
                return Failed(read.Status == NotificationPreferenceStoreReadStatus.Available
                    ? PersistenceCodes.Uncertain : CodeForReadStatus(read.Status));

            return new(true, store, read.Record, PersistenceCodes.Success);
        }
        catch (OperationCanceledException) { return Failed(PersistenceCodes.Canceled); }
        catch (UnauthorizedAccessException) { return Failed(PersistenceCodes.Denied); }
        catch (IOException) { return Failed(PersistenceCodes.Unavailable); }
        catch (NotSupportedException) { return Failed(PersistenceCodes.Denied); }
        catch (TimeoutException) { return Failed(PersistenceCodes.Unavailable); }
    }

    private LocalNotificationPreferenceStoreInitializationResult OpenExisting(
        CancellationToken cancellationToken)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!IsTrustedFile(_filePath, identity)) return Failed(PersistenceCodes.Denied);

        var store = CreateTrustedStore();
        var read = store.ReadAsync(_target, cancellationToken).GetAwaiter().GetResult();
        if (read.Status != NotificationPreferenceStoreReadStatus.Available ||
            read.Record is null ||
            !Equals(read.Record.Target, _target) ||
            read.Record.Revision <= 0)
            return Failed(read.Status == NotificationPreferenceStoreReadStatus.Available
                ? PersistenceCodes.Uncertain : read.Code);

        return new(true, store, read.Record, PersistenceCodes.Success);
    }

    private bool TryPrepareTrustedDirectory(
        string directoryPath,
        WindowsIdentity identity,
        out string code)
    {
        LocalNotificationPreferenceFileStore.ValidateDirectoryPath(directoryPath);
        var parent = Path.GetDirectoryName(directoryPath)!;
        if (!Directory.Exists(parent) || !IsTrustedDirectory(parent, identity))
        {
            code = PersistenceCodes.Denied;
            return false;
        }

        if (Directory.Exists(directoryPath))
        {
            if (!IsTrustedDirectory(directoryPath, identity))
            {
                code = PersistenceCodes.Denied;
                return false;
            }

            code = PersistenceCodes.Success;
            return true;
        }

        try
        {
            new DirectoryInfo(directoryPath).Create(CreateProtectedDirectorySecurity(identity));
            if (!IsTrustedDirectory(directoryPath, identity))
            {
                code = PersistenceCodes.Denied;
                return false;
            }

            code = PersistenceCodes.Success;
            return true;
        }
        catch (UnauthorizedAccessException) { code = PersistenceCodes.Denied; }
        catch (IOException) { code = PersistenceCodes.Unavailable; }
        return false;
    }

    private NotificationPreferenceRecord CreateProtectedFile(
        ReadOnlyMemory<byte> encoded,
        WindowsIdentity identity)
    {
        var security = new FileSecurity();
        security.SetOwner(identity.User!);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new(
            identity.User!,
            FileSystemRights.FullControl,
            AccessControlType.Allow));

        using var stream = CreateProtectedFileStream(security);
        var envelope = LocalNotificationPreferenceFileStore.EncodeEnvelopeForInitialization(
            _target, 1, encoded);
        stream.Write(envelope);
        stream.Flush(flushToDisk: true);
        return new NotificationPreferenceRecord(_target, 1, encoded);
    }

    private FileStream CreateProtectedFileStream(FileSecurity security) =>
        CreateProtectedFileStream(_filePath, security);

    internal static FileStream CreateProtectedFileStream(string filePath, FileSecurity security)
    {
        var descriptor = security.GetSecurityDescriptorBinaryForm();
        var securityDescriptor = Marshal.AllocHGlobal(descriptor.Length);
        try
        {
            Marshal.Copy(descriptor, 0, securityDescriptor, descriptor.Length);
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = securityDescriptor
            };
            var handle = CreateFile(
                filePath,
                0x80000000u | 0x40000000u,
                1,
                ref attributes,
                1,
                0x80000080u,
                IntPtr.Zero);
            if (handle.IsInvalid) throw new IOException("The protected file could not be created.", new Win32Exception());
            FileStream? stream = null;
            try
            {
                stream = new FileStream(handle, FileAccess.ReadWrite, 512);
                if (!HasExpectedFileSecurity(stream.SafeFileHandle, security, out var securityDiagnostic))
                    throw new UnauthorizedAccessException(securityDiagnostic);
                return stream;
            }
            catch
            {
                if (stream is null) handle.Dispose();
                else stream.Dispose();
                try { File.Delete(filePath); }
                catch { }
                throw;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(securityDescriptor);
        }
    }

    private static bool HasExpectedFileSecurity(
        SafeFileHandle fileHandle,
        FileSecurity expected,
        out string diagnostic)
    {
        var expectedDescriptorBytes = expected.GetSecurityDescriptorBinaryForm();
        var actualDescriptorBytes = GetFileSecurityDescriptor(fileHandle);
        var expectedDescriptor = new RawSecurityDescriptor(expectedDescriptorBytes, 0);
        var actualDescriptor = new RawSecurityDescriptor(actualDescriptorBytes, 0);
        var expectedGroup = expectedDescriptor.Group;
        if (!Equals(expectedDescriptor.Owner, actualDescriptor.Owner) ||
            (expectedGroup is not null && !Equals(expectedGroup, actualDescriptor.Group)))
        {
            diagnostic = $"Created file owner/group differs: expected {expectedDescriptor.Owner}/{expectedGroup}, actual {actualDescriptor.Owner}/{actualDescriptor.Group}.";
            return false;
        }
        var expectedProtected = (expectedDescriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0;
        var actualProtected = (actualDescriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0;
        if (expectedProtected != actualProtected)
        {
            diagnostic = $"Created file DACL protection differs: expected {expectedProtected}, actual {actualProtected}.";
            return false;
        }

        if (!AreDaclBinaryFormsEqual(expectedDescriptorBytes, actualDescriptorBytes))
        {
            diagnostic = "The created file DACL does not match the requested binary ACL.";
            return false;
        }

        diagnostic = string.Empty;
        return true;
    }

    internal static bool AreDaclBinaryFormsEqual(byte[] expectedDescriptor, byte[] actualDescriptor)
    {
        static byte[]? GetDacl(byte[] descriptorBytes)
        {
            var descriptor = new RawSecurityDescriptor(descriptorBytes, 0);
            if ((descriptor.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0 ||
                descriptor.DiscretionaryAcl is null)
                return null;
            var daclBytes = new byte[descriptor.DiscretionaryAcl.BinaryLength];
            descriptor.DiscretionaryAcl.GetBinaryForm(daclBytes, 0);
            return daclBytes;
        }

        var expectedDacl = GetDacl(expectedDescriptor);
        var actualDacl = GetDacl(actualDescriptor);
        return expectedDacl is not null && actualDacl is not null &&
            expectedDacl.AsSpan().SequenceEqual(actualDacl);
    }

    private static byte[] GetFileSecurityDescriptor(SafeFileHandle fileHandle)
    {
        const int fileObject = 1;
        const int ownerGroupDacl = 0x1 | 0x2 | 0x4;
        var status = GetSecurityInfo(
            fileHandle, fileObject, ownerGroupDacl,
            out _, out _, out _, out _, out var descriptor);
        if (status != 0) throw MapSecurityReadError(status);
        try
        {
            var descriptorLength = GetSecurityDescriptorLength(descriptor);
            if (descriptorLength is 0 or > 1_048_576)
                throw new IOException("The created file security descriptor has an invalid length.");
            var descriptorBytes = new byte[checked((int)descriptorLength)];
            Marshal.Copy(descriptor, descriptorBytes, 0, descriptorBytes.Length);
            return descriptorBytes;
        }
        finally
        {
            if (descriptor != IntPtr.Zero) LocalFree(descriptor);
        }
    }

    internal static Exception MapSecurityReadError(int status)
    {
        var error = new Win32Exception(status);
        return status == 5
            ? new UnauthorizedAccessException("The created file security could not be verified.", error)
            : new IOException("The created file security could not be verified.", error);
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int GetSecurityInfo(
        SafeFileHandle handle,
        int objectType,
        int securityInformation,
        out IntPtr owner,
        out IntPtr group,
        out IntPtr dacl,
        out IntPtr sacl,
        out IntPtr securityDescriptor);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint GetSecurityDescriptorLength(IntPtr securityDescriptor);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private InitializationLock AcquireInitializationLock(CancellationToken cancellationToken)
    {
        var mutex = new Mutex(
            initiallyOwned: false,
            name: LocalNotificationPreferenceFileStore.CreateInitializationMutexName(_filePath));
        try
        {
            if (WaitHandle.WaitAny([mutex, cancellationToken.WaitHandle], _lockTimeout) != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException();
            }

            return new InitializationLock(mutex);
        }
        catch (AbandonedMutexException)
        {
            return new InitializationLock(mutex);
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    private static bool IsSimpleLocalFileName(string fileName)
    {
        return fileName.Length is > 0 and <= 128 &&
            fileName != "." && fileName != ".." &&
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
            fileName.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, ':']) < 0 &&
            !fileName.EndsWith('.') && !fileName.EndsWith(' ') &&
            !IsReservedWindowsDeviceName(fileName);
    }

    private static bool IsReservedWindowsDeviceName(string fileName)
    {
        var stem = fileName.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or
            "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or
            "COM6" or "COM7" or "COM8" or "COM9" or
            "LPT1" or "LPT2" or "LPT3" or "LPT4" or
            "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9";
    }

    private sealed class InitializationLock(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }

    private static DirectorySecurity CreateProtectedDirectorySecurity(WindowsIdentity identity)
    {
        var security = new DirectorySecurity();
        security.SetOwner(identity.User!);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new(
            identity.User!,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        return security;
    }

    private static bool IsTrustedDirectory(string path, WindowsIdentity identity)
    {
        var info = new DirectoryInfo(path);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        var security = info.GetAccessControl();
        return IsOwnedBy(security, identity) && HasNoUntrustedWriteAccess(security, identity);
    }

    private static bool IsTrustedFile(string path, WindowsIdentity identity)
    {
        var info = new FileInfo(path);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null) return false;
        if (!HasSingleLink(path)) return false;
        var security = info.GetAccessControl();
        return IsOwnedBy(security, identity) && HasNoUntrustedWriteAccess(security, identity);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string path,
        uint desiredAccess,
        uint shareMode,
        ref SecurityAttributes securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenFileForMetadata(string path, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public ulong CreationTime;
        public ulong LastAccessTime;
        public ulong LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        public bool InheritHandle;
    }

    private static bool IsOwnedBy(FileSystemSecurity security, WindowsIdentity identity) =>
        identity.User!.Equals(security.GetOwner(typeof(SecurityIdentifier)));

    private static bool HasNoUntrustedWriteAccess(FileSystemSecurity security, WindowsIdentity identity)
    {
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if ((descriptor.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0 ||
            descriptor.DiscretionaryAcl is null)
            return false;

        foreach (FileSystemAccessRule rule in security.GetAccessRules(
                     includeExplicit: true,
                     includeInherited: true,
                     targetType: typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Deny) continue;
            if (IsTrustedWritePrincipal(rule.IdentityReference, identity))
                continue;
            if ((rule.FileSystemRights & WriteRights) != 0) return false;
        }

        return true;
    }

    private static bool IsTrustedWritePrincipal(IdentityReference principal, WindowsIdentity identity) =>
        identity.User!.Equals(principal) ||
        LocalSystemSid.Equals(principal) ||
        AdministratorsSid.Equals(principal);

    // Revalidate the caller-owned boundary on every read and CAS under the
    // store mutex. These checks are point-in-time, not a guarantee against
    // uncooperative same-user or privileged writers.
    private LocalNotificationPreferenceFileStore CreateTrustedStore() => new(
        _target, _filePath, _lockTimeout, () =>
        {
            using var identity = WindowsIdentity.GetCurrent();
            var directory = Path.GetDirectoryName(_filePath)!;
            LocalNotificationPreferenceFileStore.ValidateDirectoryPath(directory);
            var parent = Path.GetDirectoryName(directory)!;
            return IsTrustedDirectory(parent, identity) && IsTrustedDirectory(directory, identity) &&
                IsTrustedFile(_filePath, identity);
        },
        LocalNotificationPreferenceStoreInitializer.CreateProtectedFileStream);

    private static LocalNotificationPreferenceStoreInitializationResult Failed(string code) =>
        new(false, null, null, code);

    private static string CodeForReadStatus(NotificationPreferenceStoreReadStatus status) => status switch
    {
        NotificationPreferenceStoreReadStatus.Missing => PersistenceCodes.Missing,
        NotificationPreferenceStoreReadStatus.Corrupt => PersistenceCodes.Corrupt,
        NotificationPreferenceStoreReadStatus.Denied => PersistenceCodes.Denied,
        NotificationPreferenceStoreReadStatus.Uncertain => PersistenceCodes.Uncertain,
        _ => PersistenceCodes.Unavailable
    };
}
