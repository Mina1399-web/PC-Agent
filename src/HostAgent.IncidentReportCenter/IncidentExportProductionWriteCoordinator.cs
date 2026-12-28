using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HostAgent.IncidentReportCenter;

internal enum IncidentLocalCreateStatus { CreatedNew, AlreadyExists, NotDispatched, Uncertain }

internal interface IIncidentLocalWriteBackend
{
    IIncidentPinnedDirectory? Pin(IncidentExportLocalDestinationTicket ticket);
}

internal interface IIncidentPinnedDirectory : IDisposable
{
    bool Validate();
    IncidentLocalCreateStatus CreateNew(Func<bool> mayDispatch, out IIncidentPinnedFile? file);
}

internal interface IIncidentPinnedFile : IDisposable
{
    bool Validate(bool empty);
    bool WriteAndFlush(ImmutableArray<byte> bytes, Func<bool> mayWrite);
    bool ReadBack(ImmutableArray<byte> expectedBytes);
}

/// <summary>
/// Production-only local export. Exact resolver and consent objects; only one dispatch;
/// no path-based write, overwrite, retry, deletion, or rollback. The synchronous native
/// calls may block in the operating system; the bounded budget and cancellation are checked
/// before dispatch and after every step, not a guarantee of interrupting a native call.
/// A possible mutation is always reported as uncertain on failure/cancellation/expiry.
/// </summary>
internal sealed class IncidentExportProductionWriteCoordinator
{
    internal static TimeSpan DefaultOperationTimeout => TimeSpan.FromSeconds(10);
    internal static TimeSpan MaximumOperationTimeout => TimeSpan.FromMinutes(1);
    private readonly IncidentExportLocalDestinationResolver _destinationResolver;
    private readonly IIncidentLocalWriteBackend _backend;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _operationTimeout;
    private static int _nativeWriteInFlight;
    internal static bool IsWriteInFlight => Volatile.Read(ref _nativeWriteInFlight) != 0;

    internal IncidentExportProductionWriteCoordinator(
        IncidentExportLocalDestinationResolver destinationResolver,
        Func<DateTimeOffset>? utcNow = null, TimeSpan? operationTimeout = null)
        : this(destinationResolver, CreateWindowsBackend(), utcNow, operationTimeout) { }

    internal IncidentExportProductionWriteCoordinator(
        IncidentExportLocalDestinationResolver destinationResolver,
        IIncidentLocalWriteBackend backend,
        Func<DateTimeOffset>? utcNow = null, TimeSpan? operationTimeout = null)
    {
        _destinationResolver = destinationResolver ?? throw new ArgumentNullException(nameof(destinationResolver));
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
        _operationTimeout = operationTimeout ?? DefaultOperationTimeout;
        if (_operationTimeout <= TimeSpan.Zero || _operationTimeout > MaximumOperationTimeout)
            throw new ArgumentOutOfRangeException(nameof(operationTimeout));
    }

    private static IIncidentLocalWriteBackend CreateWindowsBackend()
        => OperatingSystem.IsWindows()
            ? new WindowsIncidentLocalWriteBackend()
            : throw new PlatformNotSupportedException();

    /// <summary>
    /// Caller-bounded entrypoint for a future UI. A synchronous NTFS call cannot in general
    /// be forcibly interrupted safely. If it is still running at cancellation/deadline, return
    /// uncertainty immediately; the worker retains handle ownership and observes cancellation
    /// before any subsequent mutating step. Never retry a timed-out approval.
    /// </summary>
    internal async Task<IncidentExportProductionWriteResult> WriteAsync(
        IncidentExportApprovedPayload? payload,
        IncidentExportLocalDestinationTicket? ticket,
        CancellationToken cancellationToken = default,
        Func<bool>? contextCurrent = null)
    {
        if (cancellationToken.IsCancellationRequested)
            return IncidentExportProductionWriteResult.CanceledBeforeWrite();
        if (Interlocked.CompareExchange(ref _nativeWriteInFlight, 1, 0) != 0)
        {
            BurnAuthenticApproval(payload, ticket);
            return IncidentExportProductionWriteResult.Rejected(IncidentExportWriteReason.WriteInFlight);
        }
        // Own the lease and both cancellation sources until the actual native worker
        // settles, NOT merely until the bounded caller wait returns.
        var timeout = new CancellationTokenSource(_operationTimeout);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var workerToken = linked.Token;
        var worker = Task.Run(() =>
        {
            try { return WriteCore(payload, ticket, workerToken, contextCurrent); }
            finally
            {
                Volatile.Write(ref _nativeWriteInFlight, 0);
            }
        });
        try
        {
            return await worker.WaitAsync(workerToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (workerToken.IsCancellationRequested)
        {
            BurnAuthenticApproval(payload, ticket);
            return IncidentExportProductionWriteResult.Uncertain(
                cancellationToken.IsCancellationRequested ? IncidentExportWriteReason.WriteCanceled : IncidentExportWriteReason.WriteTimedOut);
        }
        finally
        {
            // Cleanup only when both the caller has stopped waiting and the worker
            // has settled; never dispose cancellation sources under an active wait.
            _ = worker.ContinueWith(_ =>
            {
                linked.Dispose();
                timeout.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private static void BurnAuthenticApproval(IncidentExportApprovedPayload? payload, IncidentExportLocalDestinationTicket? ticket)
    {
        if (payload is not null && ticket is not null &&
            IncidentExportConsentCoordinator.IsIssuedPayload(payload) &&
            !payload.DestinationDigest.IsDefaultOrEmpty && !ticket.DestinationIdentity.Digest.IsDefaultOrEmpty &&
            CryptographicOperations.FixedTimeEquals(payload.DestinationDigest.AsSpan(), ticket.DestinationIdentity.Digest.AsSpan()))
            IncidentExportApprovedPayloadReservation.TryReserve(payload);
    }

    internal IncidentExportProductionWriteResult Write(
        IncidentExportApprovedPayload? payload,
        IncidentExportLocalDestinationTicket? ticket,
        CancellationToken cancellationToken = default,
        Func<bool>? contextCurrent = null)
    {
        if (Interlocked.CompareExchange(ref _nativeWriteInFlight, 1, 0) != 0)
        {
            BurnAuthenticApproval(payload, ticket);
            return IncidentExportProductionWriteResult.Rejected(IncidentExportWriteReason.WriteInFlight);
        }
        try { return WriteCore(payload, ticket, cancellationToken, contextCurrent); }
        finally { Volatile.Write(ref _nativeWriteInFlight, 0); }
    }

    private IncidentExportProductionWriteResult WriteCore(
        IncidentExportApprovedPayload? payload,
        IncidentExportLocalDestinationTicket? ticket,
        CancellationToken cancellationToken,
        Func<bool>? contextCurrent)
    {
        if (payload is null || ticket is null)
            return IncidentExportProductionWriteResult.Rejected(IncidentExportWriteReason.MalformedRequest);

        var timer = Stopwatch.StartNew();
        DateTimeOffset lastUtc = default;
        bool dispatched = false;
        bool readingBack = false;
        IncidentExportProductionWriteResult Failure(IncidentExportWriteReason reason) => dispatched
            ? IncidentExportProductionWriteResult.Uncertain(reason)
            : IncidentExportProductionWriteResult.Rejected(reason);
        IncidentExportProductionWriteResult? Check(out DateTimeOffset now)
        {
            now = default;
            if (cancellationToken.IsCancellationRequested)
                return dispatched
                    ? Failure(readingBack ? IncidentExportWriteReason.ReadbackCanceled : IncidentExportWriteReason.WriteCanceled)
                    : IncidentExportProductionWriteResult.CanceledBeforeWrite();
            if (timer.Elapsed >= _operationTimeout)
                return Failure(readingBack ? IncidentExportWriteReason.ReadbackTimedOut : IncidentExportWriteReason.WriteTimedOut);
            now = _utcNow().ToUniversalTime();
            if (now < lastUtc || now < ticket.IssuedAtUtc || now < payload.ApprovedAtUtc)
                return Failure(IncidentExportWriteReason.ClockInvalid);
            lastUtc = now;
            if (now >= ticket.ExpiresAtUtc || now >= payload.ExpiresAtUtc)
                return Failure(dispatched ? IncidentExportWriteReason.ExpiredBeforeVerification : IncidentExportWriteReason.Expired);
            if (!_destinationResolver.IsIssuedTicket(ticket))
                return Failure(IncidentExportWriteReason.DestinationMismatch);
            // The final authorization check reads the authoritative, immutable connection
            // generation and cancellation state on this native worker, never a UI timer.
            if (contextCurrent is not null && !contextCurrent())
                return dispatched ? Failure(IncidentExportWriteReason.WriteCanceled) : IncidentExportProductionWriteResult.CanceledBeforeWrite();
            if (cancellationToken.IsCancellationRequested)
                return dispatched ? Failure(IncidentExportWriteReason.WriteCanceled) : IncidentExportProductionWriteResult.CanceledBeforeWrite();
            return null;
        }

        try
        {
            lastUtc = _utcNow().ToUniversalTime();
            var reason = IncidentExportWriteCoordinator.ValidateApprovedPayload(
                payload, ticket.DestinationIdentity, lastUtc, out var bytes, out var digest);
            if (reason != IncidentExportWriteReason.None)
                return Failure(reason);
            if (!IncidentExportConsentCoordinator.IsIssuedPayload(payload))
                return Failure(IncidentExportWriteReason.MalformedApprovedPayload);
            var failure = Check(out _);
            if (failure is not null) return failure;
            if (_destinationResolver.Revalidate(ticket, out _) is null)
                return Failure(IncidentExportWriteReason.DestinationMismatch);
            failure = Check(out _);
            if (failure is not null) return failure;

            using var directory = _backend.Pin(ticket);
            if (directory is null || !directory.Validate())
                return Failure(IncidentExportWriteReason.DestinationMismatch);
            failure = Check(out _);
            if (failure is not null) return failure;
            // Both the fake-only and production coordinators reserve this exact object.
            if (!IncidentExportApprovedPayloadReservation.TryReserve(payload))
                return Failure(IncidentExportWriteReason.PayloadAlreadyConsumed);
            failure = Check(out _);
            if (failure is not null) return failure;

            // From this point an empty/partial file may exist. Never retry or remove it.
            bool MayDispatch()
            {
                failure = Check(out _);
                if (failure is not null) return false;
                if (dispatched) return false;
                dispatched = true;
                return true;
            }
            var createStatus = directory.CreateNew(MayDispatch, out var created);
            using var file = created;
            if (failure is not null) return failure;
            if (!dispatched) return Failure(IncidentExportWriteReason.WriteFailed);
            if (createStatus == IncidentLocalCreateStatus.AlreadyExists && file is null)
                return IncidentExportProductionWriteResult.Rejected(IncidentExportWriteReason.WriteNotExclusive);
            if (createStatus != IncidentLocalCreateStatus.CreatedNew || file is null)
                return Failure(IncidentExportWriteReason.WriteFailed);
            failure = Check(out _);
            if (failure is not null) return failure;
            if (!directory.Validate() || !file.Validate(empty: true))
                return Failure(IncidentExportWriteReason.WriteFailed);
            failure = Check(out var beforeBytes);
            if (failure is not null) return failure;
            reason = IncidentExportWriteCoordinator.ValidateApprovedPayload(
                payload, ticket.DestinationIdentity, beforeBytes, out var freshBytes, out var freshDigest);
            if (reason != IncidentExportWriteReason.None || !bytes.AsSpan().SequenceEqual(freshBytes.AsSpan()) ||
                !CryptographicOperations.FixedTimeEquals(digest.AsSpan(), freshDigest.AsSpan()))
                return Failure(reason == IncidentExportWriteReason.None ? IncidentExportWriteReason.MalformedApprovedPayload : reason);
            failure = Check(out _);
            if (failure is not null) return failure;
            bool MayWrite()
            {
                failure = Check(out _);
                return failure is null;
            }
            if (!file.WriteAndFlush(bytes, MayWrite))
                return failure ?? Failure(IncidentExportWriteReason.WriteFailed);
            failure = Check(out _);
            if (failure is not null) return failure;
            readingBack = true;
            if (!file.ReadBack(bytes) || !file.Validate(empty: false) || !directory.Validate())
                return Failure(IncidentExportWriteReason.ReadbackMismatch);
            failure = Check(out var verifiedAt);
            if (failure is not null) return failure;
            return IncidentExportProductionWriteResult.Succeeded(
                new IncidentExportVerifiedLocalWriteReceipt(Guid.NewGuid(), payload.PreparationId,
                    ticket.DestinationIdentity.Digest, digest, bytes.Length, verifiedAt));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Exception messages can carry the destination or report bytes. Never return them.
            if (cancellationToken.IsCancellationRequested && !dispatched)
                return IncidentExportProductionWriteResult.CanceledBeforeWrite();
            return Failure(readingBack ? IncidentExportWriteReason.ReadbackFailed : IncidentExportWriteReason.WriteFailed);
        }
    }
}

/// <summary>
/// Native local NTFS implementation. Keeps every canonical ancestor and the exact trusted
/// directory open without delete sharing, verifies identity/path on the pinned handles, and
/// creates only a SINGLE validated name relative to the directory handle, with a protected
/// user/SYSTEM/Administrators DACL attached atomically at FILE_CREATE. No path-based write.
/// Sharing/ACL/path checks cannot establish an absolute safety guarantee against privileged
/// or same-user noncooperating changes, kernel faults, or storage failures.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsIncidentLocalWriteBackend : IIncidentLocalWriteBackend
{
    private const uint ReadAttributes = 0x80;
    private const uint AddFile = 0x02;
    private const uint Traverse = 0x20;
    private const uint ReadControl = 0x00020000;
    private const uint Synchronize = 0x00100000;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePointWin32 = 0x00200000;
    private const uint OpenExisting = 3;
    private const uint ShareReadWrite = 3;
    private const uint FileCreate = 2;
    private const uint FileCreated = 2;
    private const uint FileWriteThrough = 0x02;
    private const uint FileSynchronousIoNonalert = 0x20;
    private const uint FileNonDirectoryFile = 0x40;
    private const uint FileOpenReparsePoint = 0x00200000;
    private const uint ObjDontReparse = 0x1000;
    private const uint FileAttributeNormal = 0x80;
    private const uint OwnerAndDaclSecurityInformation = 5;
    private const int FileCaseSensitiveInfo = 23;
    private const int StatusObjectNameCollision = unchecked((int)0xC0000035);
    private const int ErrorInsufficientBuffer = 122;
    private const int MaximumSecurityDescriptorBytes = 16 * 1024;
    private static readonly SecurityIdentifier LocalSystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private const uint WriteMask = 0x50000000u | (uint)(FileSystemRights.WriteData | FileSystemRights.AppendData |
        FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete |
        FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership);

    public IIncidentPinnedDirectory? Pin(IncidentExportLocalDestinationTicket ticket)
    {
        if (!IsFixedLocalVolume(ticket.CanonicalDirectoryPath)) return null;
        var root = Path.GetPathRoot(ticket.CanonicalDirectoryPath);
        if (root is null || root.Length != 3) return null;
        var handles = new List<PinnedPath>();
        bool transferred = false;
        try
        {
            var parts = ticket.CanonicalDirectoryPath[root.Length..].Split('\\');
            var current = root;
            foreach (var segment in new[] { string.Empty }.Concat(parts))
            {
                if (segment.Length != 0) current = Path.Combine(current, segment);
                var isTarget = string.Equals(current, ticket.CanonicalDirectoryPath, StringComparison.Ordinal);
                var handle = CreateFileW(current, ReadAttributes | (isTarget ? ReadControl | AddFile | Traverse : 0),
                    ShareReadWrite, IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePointWin32, IntPtr.Zero);
                handles.Add(new PinnedPath(current, handle));
                if (!TryMetadata(handle, current, directory: true, out _)) return null;
            }
            var pinned = new PinnedDirectory(ticket, handles);
            if (!pinned.Validate()) return null;
            transferred = true;
            return pinned;
        }
        finally
        {
            if (!transferred)
                foreach (var path in handles) path.Handle.Dispose();
        }
    }

    private sealed record PinnedPath(string Path, SafeFileHandle Handle);
    private sealed class PinnedDirectory(IncidentExportLocalDestinationTicket ticket, List<PinnedPath> paths)
        : IIncidentPinnedDirectory
    {
        private SafeFileHandle Handle => paths[^1].Handle;
        public bool Validate()
        {
            if (paths.Count == 0 || !IsFixedLocalVolume(ticket.CanonicalDirectoryPath)) return false;
            foreach (var path in paths)
                if (!TryMetadata(path.Handle, path.Path, directory: true, out var info) ||
                    info.VolumeSerialNumber != ticket.DirectoryVolumeSerialNumber)
                    return false;
            return TryMetadata(Handle, ticket.CanonicalDirectoryPath, directory: true, out var target) &&
                FileId(target) == ticket.DirectoryFileId &&
                GetFileInformationByHandleEx(Handle, FileCaseSensitiveInfo, out var flags, sizeof(uint)) && flags == 0 &&
                ReadOwner(out var owner) && IsTrustedDirectory(Handle, owner);
        }

        public IncidentLocalCreateStatus CreateNew(Func<bool> mayDispatch, out IIncidentPinnedFile? file)
        {
            file = null;
            if (!ReadOwner(out var owner)) return IncidentLocalCreateStatus.Uncertain;
            var descriptor = BuildPrivateDescriptor(owner);
            var name = ticket.FileName;
            if (name.Length == 0 || name.Length > IncidentExportLocalDestinationResolver.MaxFileNameLength ||
                name.IndexOfAny(['\\', '/', ':', '\0']) >= 0)
                return IncidentLocalCreateStatus.Uncertain;
            var nameBytes = Encoding.Unicode.GetBytes(name);
            var nameBuffer = Marshal.AllocHGlobal(nameBytes.Length);
            var unicodePointer = IntPtr.Zero;
            var securityPointer = IntPtr.Zero;
            bool referenced = false;
            SafeFileHandle? leaf = null;
            try
            {
                Marshal.Copy(nameBytes, 0, nameBuffer, nameBytes.Length);
                var unicode = new UnicodeString { Length = checked((ushort)nameBytes.Length), MaximumLength = checked((ushort)nameBytes.Length), Buffer = nameBuffer };
                unicodePointer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
                Marshal.StructureToPtr(unicode, unicodePointer, false);
                securityPointer = Marshal.AllocHGlobal(descriptor.Length);
                Marshal.Copy(descriptor, 0, securityPointer, descriptor.Length);
                Handle.DangerousAddRef(ref referenced);
                var attrs = new ObjectAttributes
                {
                    Length = (uint)Marshal.SizeOf<ObjectAttributes>(), RootDirectory = Handle.DangerousGetHandle(),
                    ObjectName = unicodePointer, Attributes = ObjDontReparse, SecurityDescriptor = securityPointer
                };
                if (!Validate() || !mayDispatch()) return IncidentLocalCreateStatus.NotDispatched;
                var status = NtCreateFile(out leaf, GenericRead | GenericWrite | ReadControl | Synchronize,
                    ref attrs, out var io, IntPtr.Zero, FileAttributeNormal, 0, FileCreate,
                    FileWriteThrough | FileSynchronousIoNonalert | FileNonDirectoryFile | FileOpenReparsePoint,
                    IntPtr.Zero, 0);
                if (status == StatusObjectNameCollision) return IncidentLocalCreateStatus.AlreadyExists;
                if (status != 0 || leaf.IsInvalid || io.Information.ToUInt64() != FileCreated)
                    return IncidentLocalCreateStatus.Uncertain;
                var expectedPath = Path.Combine(ticket.CanonicalDirectoryPath, ticket.FileName);
                if (!TryMetadata(leaf, expectedPath, directory: false, out var info) ||
                    info.VolumeSerialNumber != ticket.DirectoryVolumeSerialNumber || info.NumberOfLinks != 1 ||
                    FileId(info) == 0 || info.FileSizeHigh != 0 || info.FileSizeLow != 0 || !HasPrivateAcl(leaf, owner))
                    return IncidentLocalCreateStatus.Uncertain;
                file = new PinnedFile(leaf, expectedPath, info.VolumeSerialNumber, FileId(info), owner);
                leaf = null;
                return IncidentLocalCreateStatus.CreatedNew;
            }
            finally
            {
                leaf?.Dispose();
                if (referenced) Handle.DangerousRelease();
                if (securityPointer != IntPtr.Zero) Marshal.FreeHGlobal(securityPointer);
                if (unicodePointer != IntPtr.Zero) Marshal.FreeHGlobal(unicodePointer);
                Marshal.FreeHGlobal(nameBuffer);
            }
        }

        public void Dispose()
        {
            foreach (var path in paths) path.Handle.Dispose();
        }
    }

    private sealed class PinnedFile(SafeFileHandle handle, string path, uint volume, ulong id, SecurityIdentifier owner) : IIncidentPinnedFile
    {
        private FileStream? _stream;
        public bool Validate(bool empty) =>
            TryMetadata(handle, path, directory: false, out var info) && info.VolumeSerialNumber == volume &&
            FileId(info) == id && info.NumberOfLinks == 1 && (!empty || (info.FileSizeHigh == 0 && info.FileSizeLow == 0)) &&
            HasPrivateAcl(handle, owner);

        public bool WriteAndFlush(ImmutableArray<byte> bytes, Func<bool> mayWrite)
        {
            if (_stream is not null) return false;
            _stream = new FileStream(handle, FileAccess.ReadWrite, bufferSize: 1, isAsync: false);
            if (!Validate(empty: true) || !mayWrite()) return false;
            _stream.Write(bytes.AsSpan());
            _stream.Flush(flushToDisk: true);
            return true;
        }

        public bool ReadBack(ImmutableArray<byte> expectedBytes)
        {
            if (_stream is null || !Validate(empty: false) || _stream.Length != expectedBytes.Length) return false;
            _stream.Position = 0;
            var actual = new byte[expectedBytes.Length];
            _stream.ReadExactly(actual);
            return CryptographicOperations.FixedTimeEquals(actual, expectedBytes.AsSpan()) && _stream.Length == expectedBytes.Length;
        }

        public void Dispose()
        {
            try { _stream?.Dispose(); }
            finally { handle.Dispose(); }
        }
    }

    private static bool TryMetadata(SafeFileHandle handle, string expectedPath, bool directory, out ByHandleFileInformation info)
    {
        info = default;
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out info)) return false;
        var attributes = (FileAttributes)info.FileAttributes;
        return (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
            ((attributes & FileAttributes.Directory) != 0) == directory &&
            TryReadFinalPath(handle, out var actualPath) && string.Equals(expectedPath, actualPath, StringComparison.Ordinal);
    }

    private static bool ReadOwner(out SecurityIdentifier owner)
    {
        using var identity = WindowsIdentity.GetCurrent();
        owner = identity.User!;
        return owner is not null;
    }

    private static bool IsTrustedDirectory(SafeFileHandle handle, SecurityIdentifier owner)
    {
        var descriptor = ReadSecurityDescriptor(handle);
        if (descriptor is null || descriptor.Owner != owner || descriptor.DiscretionaryAcl is null ||
            (descriptor.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0) return false;
        foreach (var ace in descriptor.DiscretionaryAcl)
        {
            if (ace is not CommonAce common || common.IsCallback) return false;
            if (common.AceQualifier == AceQualifier.AccessDenied) continue;
            if (common.AceQualifier != AceQualifier.AccessAllowed) return false;
            if (!IsTrustedSid(common.SecurityIdentifier, owner) && ((uint)common.AccessMask & WriteMask) != 0) return false;
        }
        return true;
    }

    private static bool HasPrivateAcl(SafeFileHandle handle, SecurityIdentifier owner)
    {
        var descriptor = ReadSecurityDescriptor(handle);
        if (descriptor is null || descriptor.Owner != owner || descriptor.DiscretionaryAcl is null ||
            (descriptor.ControlFlags & (ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected)) !=
                (ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected)) return false;
        bool ownerFull = false;
        foreach (var ace in descriptor.DiscretionaryAcl)
        {
            if (ace is not CommonAce common || common.IsCallback || common.AceQualifier != AceQualifier.AccessAllowed ||
                common.AceFlags != AceFlags.None || !IsTrustedSid(common.SecurityIdentifier, owner)) return false;
            if (common.SecurityIdentifier == owner && (common.AccessMask & (int)FileSystemRights.FullControl) == (int)FileSystemRights.FullControl)
                ownerFull = true;
        }
        return ownerFull;
    }

    private static bool IsTrustedSid(SecurityIdentifier sid, SecurityIdentifier owner) =>
        sid == owner || sid == LocalSystemSid || sid == AdministratorsSid;

    private static byte[] BuildPrivateDescriptor(SecurityIdentifier owner)
    {
        var security = new FileSecurity();
        security.SetOwner(owner);
        security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { owner, LocalSystemSid, AdministratorsSid }.Distinct())
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        var bytes = security.GetSecurityDescriptorBinaryForm();
        if (bytes.Length == 0 || bytes.Length > MaximumSecurityDescriptorBytes) throw new InvalidOperationException();
        return bytes;
    }

    private static RawSecurityDescriptor? ReadSecurityDescriptor(SafeFileHandle handle)
    {
        if (GetKernelObjectSecurity(handle, OwnerAndDaclSecurityInformation, null, 0, out var needed) ||
            Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer || needed == 0 || needed > MaximumSecurityDescriptorBytes)
            return null;
        var bytes = new byte[needed];
        return GetKernelObjectSecurity(handle, OwnerAndDaclSecurityInformation, bytes, needed, out var returned) &&
            returned != 0 && returned <= needed ? new RawSecurityDescriptor(bytes, 0) : null;
    }

    private static ulong FileId(ByHandleFileInformation info) => ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
    private static bool TryReadFinalPath(SafeFileHandle handle, out string path)
    {
        var buffer = new StringBuilder(1024);
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        path = string.Empty;
        if (length == 0 || length >= buffer.Capacity) return false;
        var nativePath = buffer.ToString();
        if (!nativePath.StartsWith(@"\\?\", StringComparison.Ordinal) || nativePath.Length < 7 ||
            nativePath[5] != ':' || nativePath[6] != '\\') return false;
        path = nativePath[4..];
        return true;
    }

    private static bool IsFixedLocalVolume(string directoryPath)
    {
        var root = Path.GetPathRoot(directoryPath);
        if (root is null || root.Length != 3) return false;
        var drive = new DriveInfo(root);
        var target = new StringBuilder(1024);
        var count = QueryDosDevice(root[..2], target, target.Capacity);
        var mapping = target.ToString();
        const string prefix = @"\Device\HarddiskVolume";
        return drive.DriveType == DriveType.Fixed && string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase) &&
            count > 0 && mapping.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && mapping.Length > prefix.Length &&
            mapping[prefix.Length..].All(char.IsAsciiDigit);
    }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NtCreateFile(out SafeFileHandle fileHandle, uint desiredAccess, ref ObjectAttributes objectAttributes,
        out IoStatusBlock ioStatusBlock, IntPtr allocationSize, uint fileAttributes, uint shareAccess, uint createDisposition,
        uint createOptions, IntPtr eaBuffer, uint eaLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation information);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out uint information, int size);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint pathLength, uint flags);
    [DllImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string deviceName, StringBuilder targetPath, int capacity);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetKernelObjectSecurity(SafeFileHandle handle, uint requestedInformation, [Out] byte[]? securityDescriptor, uint length, out uint lengthNeeded);

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { public ushort Length; public ushort MaximumLength; public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock { public IntPtr Status; public UIntPtr Information; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public uint Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
}