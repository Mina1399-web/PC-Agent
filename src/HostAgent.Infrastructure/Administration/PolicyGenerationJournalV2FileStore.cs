using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using HostAgent.Infrastructure.Security;
using Microsoft.Win32.SafeHandles;

namespace HostAgent.Infrastructure.Administration;

internal enum PolicyGenerationJournalV2AppendStatus
{
    Committed,
    Indeterminate
}

internal sealed record PolicyGenerationJournalV2AppendResult(
    PolicyGenerationJournalV2AppendStatus Status,
    PolicyGenerationJournalReadResult? Readback);

internal interface IPolicyGenerationJournalV2FileStoreIo
{
    byte[] ReadAllBytes(string path);
    void AppendAndFlush(string path, byte[] frame);
}

/// <summary>Bounded append/read persistence. Production callers must use the protected-path overload and mutex.</summary>
internal sealed class PolicyGenerationJournalV2FileStore
{
    private readonly string path;
    private readonly IPolicyGenerationJournalV2FileStoreIo io;
    private readonly SecurityIdentifier? expectedServiceSid;
    private readonly object writeGate = new();
    internal string JournalPath => path;

    internal PolicyGenerationJournalV2FileStore(string path)
        : this(path, new WindowsPolicyGenerationJournalV2FileStoreIo())
    {
    }

    internal PolicyGenerationJournalV2FileStore(string path, IPolicyGenerationJournalV2FileStoreIo io)
        : this(path, io, null)
    {
    }

    internal PolicyGenerationJournalV2FileStore(string path, SecurityIdentifier expectedServiceSid)
        : this(path, new WindowsPolicyGenerationJournalV2FileStoreIo(), expectedServiceSid)
    {
    }

    private PolicyGenerationJournalV2FileStore(string path, IPolicyGenerationJournalV2FileStoreIo io,
        SecurityIdentifier? expectedServiceSid)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("Expected an absolute journal path.", nameof(path));
        this.path = path;
        this.io = io ?? throw new ArgumentNullException(nameof(io));
        this.expectedServiceSid = expectedServiceSid;
    }

    internal PolicyGenerationJournalReadResult Read()
    {
        ValidateProtectedPath();
        lock (writeGate)
            return DecodeVersioned(io.ReadAllBytes(path));
    }

    /// <summary>Creates a new journal exactly once and verifies its complete chain after durable flush.</summary>
    internal PolicyGenerationJournalReadResult InitializeFresh(IReadOnlyList<PolicyGenerationJournalV2Record> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count != 2 || records[0].RecordKind != PolicyGenerationJournalV2RecordKind.PendingInstaller ||
            records[0].RecordPurpose != PolicyGenerationJournalV2RecordPurpose.FreshInstall ||
            records[1].RecordKind != PolicyGenerationJournalV2RecordKind.Active ||
            records[1].RecordPurpose != PolicyGenerationJournalV2RecordPurpose.InstallerCommit)
            throw new InvalidDataException("policy_generation_fresh_chain_invalid");

        var frames = records.Select(PolicyGenerationJournalV2Codec.Encode).ToArray();
        var proposed = PolicyGenerationJournalV2Codec.DecodeVersionedChain(frames);
        if (proposed.LegacyV1ReadOnly || proposed.Version2Chain is not
            { RecoveryRequired: false, PendingRecord: null, ActivePolicy: not null })
            throw new InvalidDataException("policy_generation_fresh_chain_invalid");

        var length = frames.Sum(static frame => frame.Length);
        if (length is <= 0 or > PolicyGenerationJournalV2Codec.MaximumJournalBytes)
            throw new InvalidDataException("policy_generation_journal_size_limit");
        var bytes = GC.AllocateUninitializedArray<byte>(length);
        var offset = 0;
        foreach (var frame in frames)
        {
            frame.CopyTo(bytes, offset);
            offset += frame.Length;
        }

        ValidateProtectedPath();
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
            bufferSize: 4096, FileOptions.WriteThrough))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        ValidateProtectedPath();
        var readback = Read();
        if (readback.LegacyV1ReadOnly || readback.Version2Chain is not
            { RecoveryRequired: false, PendingRecord: null, ActivePolicy: not null } chain ||
            chain.FinalRecordSha256 != proposed.Version2Chain.FinalRecordSha256)
            throw new IOException("policy_generation_fresh_chain_readback_mismatch");
        return readback;
    }

    internal PolicyGenerationJournalV2AppendResult Append(PolicyGenerationJournalV2Record record)
    {
        ArgumentNullException.ThrowIfNull(record);
        ValidateProtectedPath();
        lock (writeGate)
        {
            var originalBytes = io.ReadAllBytes(path);
            var originalFrames = ReadFrames(originalBytes);
            var current = PolicyGenerationJournalV2Codec.DecodeVersionedChain(originalFrames);
            if (current.LegacyV1ReadOnly)
                throw new InvalidOperationException("policy_generation_v1_is_read_only");
            if (current.Version2Chain is null)
                throw new InvalidDataException("policy_generation_v2_chain_unavailable");

            var frame = PolicyGenerationJournalV2Codec.Encode(record);
            if (originalBytes.Length > PolicyGenerationJournalV2Codec.MaximumJournalBytes - frame.Length)
                throw new InvalidDataException("policy_generation_journal_size_limit");

            var proposedFrames = new byte[originalFrames.Count + 1][];
            for (var index = 0; index < originalFrames.Count; index++)
                proposedFrames[index] = originalFrames[index];
            proposedFrames[^1] = frame;
            var proposed = PolicyGenerationJournalV2Codec.DecodeVersionedChain(proposedFrames);
            var expectedTailHash = proposed.Version2Chain?.FinalRecordSha256
                ?? throw new InvalidDataException("policy_generation_v2_chain_unavailable");
            var expectedBytes = new byte[originalBytes.Length + frame.Length];
            originalBytes.CopyTo(expectedBytes, 0);
            frame.CopyTo(expectedBytes, originalBytes.Length);

            try
            {
                // The writer is closed by AppendAndFlush before the independent readback begins.
                io.AppendAndFlush(path, frame);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
            {
                // Once append has begun, failures are ambiguous; never repair or truncate the file.
                return new(PolicyGenerationJournalV2AppendStatus.Indeterminate, null);
            }

            try
            {
                var persistedBytes = io.ReadAllBytes(path);
                if (!persistedBytes.AsSpan().SequenceEqual(expectedBytes))
                    return new(PolicyGenerationJournalV2AppendStatus.Indeterminate, null);

                var persisted = DecodeVersioned(persistedBytes);
                if (persisted.LegacyV1ReadOnly || persisted.Version2Chain?.FinalRecordSha256 != expectedTailHash)
                    return new(PolicyGenerationJournalV2AppendStatus.Indeterminate, null);

                return new(PolicyGenerationJournalV2AppendStatus.Committed, persisted);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
            {
                // Once append has begun, failures are ambiguous; never repair or truncate the file.
                return new(PolicyGenerationJournalV2AppendStatus.Indeterminate, null);
            }
        }
    }

    private void ValidateProtectedPath()
    {
        if (expectedServiceSid is not { } serviceSid) return;
        HelperProtectedFiles.ValidateExisting(path, serviceSid);
    }

    internal static PolicyGenerationJournalReadResult DecodeVersioned(byte[] bytes) =>
        PolicyGenerationJournalV2Codec.DecodeVersionedChain(ReadFrames(bytes));

    private static IReadOnlyList<byte[]> ReadFrames(byte[] bytes)
    {
        if (bytes.Length > PolicyGenerationJournalV2Codec.MaximumJournalBytes)
            throw new InvalidDataException("policy_generation_journal_size_limit");

        var frames = new List<byte[]>();
        var offset = 0;
        var overhead = sizeof(uint) + PolicyGenerationJournalV2Codec.ChecksumLength;
        while (offset < bytes.Length)
        {
            var remaining = bytes.Length - offset;
            if (remaining <= overhead)
                throw new InvalidDataException("policy_generation_frame_incomplete");

            var bodyLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, sizeof(uint)));
            if (bodyLength == 0 || bodyLength > (uint)(PolicyGenerationJournalV2Codec.MaximumJournalBytes - overhead) ||
                bodyLength > (uint)(remaining - overhead))
                throw new InvalidDataException("policy_generation_frame_incomplete");

            var frameLength = overhead + checked((int)bodyLength);
            frames.Add(bytes.AsSpan(offset, frameLength).ToArray());
            offset += frameLength;
        }

        return frames.AsReadOnly();
    }
}

internal sealed partial class WindowsPolicyGenerationJournalV2FileStoreIo : IPolicyGenerationJournalV2FileStoreIo
{
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x80;
    private const uint FileFlagWriteThrough = 0x80000000;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const int ErrorIoPending = 997;

    public byte[] ReadAllBytes(string path)
    {
        using var handle = CreateFile(path, GenericRead, FileShare.ReadWrite, IntPtr.Zero,
            OpenExisting, FileAttributeNormal | FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
            throw NativeIoError("policy_generation_journal_open_failed");
        ValidateRegularFileHandle(handle);

        using var reader = new FileStream(handle, FileAccess.Read);
        var length = reader.Length;
        if (length > PolicyGenerationJournalV2Codec.MaximumJournalBytes)
            throw new InvalidDataException("policy_generation_journal_size_limit");

        var bytes = GC.AllocateUninitializedArray<byte>(checked((int)length));
        reader.ReadExactly(bytes);
        if (reader.ReadByte() != -1)
            throw new InvalidDataException("policy_generation_journal_length_changed");
        return bytes;
    }

    public void AppendAndFlush(string path, byte[] frame)
    {
        using var handle = CreateFile(path, GenericWrite, FileShare.Read, IntPtr.Zero,
            OpenExisting, FileAttributeNormal | FileFlagWriteThrough | FileFlagOverlapped | FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
            throw NativeIoError("policy_generation_journal_open_failed");
        ValidateRegularFileHandle(handle);

        using var completionEvent = new EventWaitHandle(false, EventResetMode.ManualReset);
        var overlappedPointer = IntPtr.Zero;
        var pinnedBuffer = default(GCHandle);
        try
        {
            var overlapped = new FileOverlapped
            {
                Offset = uint.MaxValue,
                OffsetHigh = uint.MaxValue,
                EventHandle = completionEvent.SafeWaitHandle.DangerousGetHandle()
            };
            overlappedPointer = Marshal.AllocHGlobal(Marshal.SizeOf<FileOverlapped>());
            Marshal.StructureToPtr(overlapped, overlappedPointer, fDeleteOld: false);
            pinnedBuffer = GCHandle.Alloc(frame, GCHandleType.Pinned);

            var started = WriteFile(handle, pinnedBuffer.AddrOfPinnedObject(), checked((uint)frame.Length),
                IntPtr.Zero, overlappedPointer);
            if (!started)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error != ErrorIoPending)
                    throw NativeIoError("policy_generation_journal_write_indeterminate", error);
            }

            if (!GetOverlappedResult(handle, overlappedPointer, out var written, wait: true))
                throw NativeIoError("policy_generation_journal_write_indeterminate");
            if (written != frame.Length)
                throw new IOException("policy_generation_journal_short_write_indeterminate");
            if (!FlushFileBuffers(handle))
                throw NativeIoError("policy_generation_journal_flush_indeterminate");
        }
        finally
        {
            if (pinnedBuffer.IsAllocated)
                pinnedBuffer.Free();
            if (overlappedPointer != IntPtr.Zero)
                Marshal.FreeHGlobal(overlappedPointer);
        }
    }

    private static IOException NativeIoError(string message) => NativeIoError(message, Marshal.GetLastPInvokeError());

    private static void ValidateRegularFileHandle(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var information))
            throw NativeIoError("policy_generation_journal_handle_check_failed");
        if ((information.FileAttributes & (uint)FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("policy_generation_journal_reparse_point");
    }

    private static IOException NativeIoError(string message, int error) =>
        new(message, new Win32Exception(error));

    [StructLayout(LayoutKind.Sequential)]
    private struct FileOverlapped
    {
        public IntPtr Internal;
        public IntPtr InternalHigh;
        public uint Offset;
        public uint OffsetHigh;
        public IntPtr EventHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation information);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WriteFile(SafeFileHandle handle, IntPtr buffer, uint count, IntPtr bytesWritten, IntPtr overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetOverlappedResult(SafeFileHandle handle, IntPtr overlapped, out uint transferred,
        [MarshalAs(UnmanagedType.Bool)] bool wait);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlushFileBuffers(SafeFileHandle handle);
}
