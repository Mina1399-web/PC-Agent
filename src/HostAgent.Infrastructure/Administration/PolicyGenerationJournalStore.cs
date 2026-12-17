using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HostAgent.Infrastructure.Administration;

/// <summary>Reads or extends an existing, caller-provisioned journal. Callers must supply a trusted, isolated path.</summary>
internal sealed partial class PolicyGenerationJournalStore
{
    private readonly string path;

    internal PolicyGenerationJournalStore(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("Expected an absolute journal path.", nameof(path));
        this.path = path;
    }

    internal PolicyGenerationJournalChain Read()
    {
        using var reader = OpenReader();
        return PolicyGenerationJournalCodec.DecodeFrames(ReadFrames(reader));
    }

    internal PolicyGenerationJournalChain Append(PolicyGenerationJournalRecord record)
    {
        var frame = PolicyGenerationJournalCodec.Encode(record);
        const uint appendData = 0x4, readAttributes = 0x80, readControl = 0x20000;
        const uint writeThrough = 0x80000000;
        string? expectedHash;
        using (var writer = OpenExisting(appendData | readAttributes | readControl, FileShare.Read, writeThrough))
        {
            using (var reader = OpenReader())
            {
                if (reader.Length > PolicyGenerationJournalCodec.MaximumJournalBytes - frame.Length)
                    throw new InvalidDataException("policy_journal_size_limit");
                expectedHash = PolicyGenerationJournalCodec.DecodeFrames(ReadFrames(reader).Append(frame)).FinalRecordSha256;
            }

            if (!WriteFile(writer, frame, (uint)frame.Length, out var written, IntPtr.Zero))
                throw NativeIoError("policy_journal_write_indeterminate");
            if (written != frame.Length)
                throw new IOException("policy_journal_short_write_indeterminate");
            if (!FlushFileBuffers(writer))
                throw NativeIoError("policy_journal_flush_indeterminate");
        }

        // Close the append handle before reopening read-only for a full-chain readback.
        var persisted = Read();
        if (!string.Equals(persisted.FinalRecordSha256, expectedHash, StringComparison.Ordinal))
            throw new InvalidDataException("policy_journal_readback_mismatch");
        return persisted;
    }

    private FileStream OpenReader()
    {
        const uint genericRead = 0x80000000;
        var handle = OpenExisting(genericRead, FileShare.ReadWrite);
        try { return new FileStream(handle, FileAccess.Read); }
        catch { handle.Dispose(); throw; }
    }

    private SafeFileHandle OpenExisting(uint access, FileShare share, uint flags = 0)
    {
        const uint openExisting = 3, fileAttributeNormal = 0x80, openReparsePoint = 0x00200000;
        var handle = CreateFile(path, access, share, IntPtr.Zero, openExisting, flags | fileAttributeNormal | openReparsePoint, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid)
                throw NativeIoError("policy_journal_open_failed");
            if ((File.GetAttributes(handle) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("policy_journal_reparse_point");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static IEnumerable<byte[]> ReadFrames(FileStream reader)
    {
        var remaining = reader.Length;
        if (remaining > PolicyGenerationJournalCodec.MaximumJournalBytes)
            throw new InvalidDataException("policy_journal_size_limit");
        var header = new byte[sizeof(uint)];
        const int overhead = sizeof(uint) + PolicyGenerationJournalCodec.ChecksumLength;
        while (remaining > 0)
        {
            if (remaining <= overhead)
                throw new InvalidDataException("policy_journal_frame_incomplete");
            reader.ReadExactly(header);
            var bodyLength = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (bodyLength == 0 || bodyLength > remaining - overhead)
                throw new InvalidDataException("policy_journal_frame_incomplete");
            var frame = new byte[overhead + (int)bodyLength];
            header.CopyTo(frame, 0);
            reader.ReadExactly(frame.AsSpan(header.Length));
            remaining -= frame.Length;
            yield return frame;
        }
        if (reader.ReadByte() != -1)
            throw new InvalidDataException("policy_journal_length_changed");
    }

    private static IOException NativeIoError(string message) => new(message, new Win32Exception(Marshal.GetLastPInvokeError()));

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security, uint creation, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WriteFile(SafeFileHandle handle, [In] byte[] bytes, uint count, out uint written, IntPtr overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlushFileBuffers(SafeFileHandle handle);
}
