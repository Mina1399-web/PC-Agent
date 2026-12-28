using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Text;
using HostAgent.NotificationCenter.Models;
using HostAgent.NotificationCenter.Persistence;
using Xunit;

namespace HostAgent.NotificationCenter.Persistence.Tests;

[AttributeUsage(AttributeTargets.Method)]
public sealed class RequiresDirectorySymbolicLinkAttribute : FactAttribute
{
    public RequiresDirectorySymbolicLinkAttribute()
    {
        if (!CanCreateDirectorySymbolicLink())
            Skip = "The current test account cannot create a temporary directory symbolic link.";
    }

    private static bool CanCreateDirectorySymbolicLink()
    {
        if (!OperatingSystem.IsWindows()) return false;

        var root = Path.Combine(Path.GetTempPath(), $"HostAgent.LinkProbe.{Guid.NewGuid():N}");
        var target = Path.Combine(root, "target");
        var link = Path.Combine(root, "link");
        try
        {
            Directory.CreateDirectory(target);
            Directory.CreateSymbolicLink(link, target);
            return (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
        finally
        {
            try
            {
                if (Directory.Exists(link)) Directory.Delete(link);
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "The junction regression requires Windows.";
    }
}

public sealed class LocalNotificationPreferenceFileStoreTests : IDisposable
{
    private static readonly NotificationPreferenceTarget Target = new("local-file-store/target");
    private static readonly NotificationPreferenceTarget OtherTarget = new("local-file-store/other");
    private readonly string _directory;
    private readonly string _filePath;

    public LocalNotificationPreferenceFileStoreTests()
    {
        _directory = Path.Combine(
            Path.GetTempPath(),
            $"HostAgent.LocalPreferenceStore.{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        _filePath = Path.Combine(_directory, "preferences.store");
    }

    [Fact]
    public async Task CompareExchangeCommitsExactTargetRevisionAndBytesWithReadback()
    {
        var proposedPreferences = NotificationPreferences.DefaultOff.WithEnabled(
            NotificationChannel.LocalInApp,
            enabled: true);
        var proposedBytes = NotificationPreferencesCodec.Serialize(proposedPreferences).Bytes;
        Seed(Target, 1, NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff).Bytes);
        var store = CreateStore();

        var cas = await store.CompareExchangeAsync(Target, 1, proposedBytes);
        var read = await store.ReadAsync(Target);

        Assert.Equal(NotificationPreferenceStoreCasStatus.Committed, cas.Status);
        Assert.Equal(PersistenceCodes.Success, cas.Code);
        Assert.Equal(NotificationPreferenceStoreReadStatus.Available, read.Status);
        Assert.Equal(Target, read.Record!.Target);
        Assert.Equal(2, read.Record.Revision);
        Assert.True(read.Record.Bytes.Span.SequenceEqual(proposedBytes.Span));
        Assert.Equal(CreateEnvelope(Target, 2, proposedBytes), await File.ReadAllBytesAsync(_filePath));
    }

    [Fact]
    public async Task MissingFileStaysMissingAndIsNeverCreated()
    {
        Seed(Target, 1, NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff).Bytes);
        var store = CreateStore();
        File.Delete(_filePath);
        var proposedBytes = NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff).Bytes;

        var read = await store.ReadAsync(Target);
        var cas = await store.CompareExchangeAsync(Target, 1, proposedBytes);

        Assert.Equal(NotificationPreferenceStoreReadStatus.Missing, read.Status);
        Assert.Equal(PersistenceCodes.Missing, read.Code);
        Assert.Equal(NotificationPreferenceStoreCasStatus.Missing, cas.Status);
        Assert.Equal(PersistenceCodes.Missing, cas.Code);
        Assert.False(File.Exists(_filePath));
    }

    [Fact]
    public async Task MalformedFileIsCorruptAndIsNotReplaced()
    {
        var original = Encoding.UTF8.GetBytes("not a preference envelope");
        await File.WriteAllBytesAsync(_filePath, original);
        var store = CreateStore();
        var proposedBytes = NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff).Bytes;

        var read = await store.ReadAsync(Target);
        var cas = await store.CompareExchangeAsync(Target, 1, proposedBytes);

        Assert.Equal(NotificationPreferenceStoreReadStatus.Corrupt, read.Status);
        Assert.Equal(PersistenceCodes.Malformed, read.Code);
        Assert.Equal(NotificationPreferenceStoreCasStatus.Conflict, cas.Status);
        Assert.Equal(PersistenceCodes.Malformed, cas.Code);
        Assert.Equal(original, await File.ReadAllBytesAsync(_filePath));
    }

    [Fact]
    public async Task TargetMismatchIsCorruptAndConflictsWithoutWriting()
    {
        var original = CreateEnvelope(
            OtherTarget,
            1,
            NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff).Bytes);
        await File.WriteAllBytesAsync(_filePath, original);
        var store = CreateStore();
        var proposedBytes = NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff).Bytes;

        var read = await store.ReadAsync(Target);
        var cas = await store.CompareExchangeAsync(Target, 1, proposedBytes);

        Assert.Equal(NotificationPreferenceStoreReadStatus.Corrupt, read.Status);
        Assert.Equal(PersistenceCodes.TargetMismatch, read.Code);
        Assert.Equal(NotificationPreferenceStoreCasStatus.Conflict, cas.Status);
        Assert.Equal(PersistenceCodes.TargetMismatch, cas.Code);
        Assert.Equal(original, await File.ReadAllBytesAsync(_filePath));
    }

    [Fact]
    public async Task InvalidRevisionIsCorruptAndConflictsWithoutWriting()
    {
        var original = CreateEnvelope(
            Target,
            0,
            NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff).Bytes);
        await File.WriteAllBytesAsync(_filePath, original);
        var store = CreateStore();
        var proposedBytes = NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff).Bytes;

        var read = await store.ReadAsync(Target);
        var cas = await store.CompareExchangeAsync(Target, 1, proposedBytes);

        Assert.Equal(NotificationPreferenceStoreReadStatus.Corrupt, read.Status);
        Assert.Equal(PersistenceCodes.RevisionInvalid, read.Code);
        Assert.Equal(NotificationPreferenceStoreCasStatus.Conflict, cas.Status);
        Assert.Equal(PersistenceCodes.RevisionInvalid, cas.Code);
        Assert.Equal(original, await File.ReadAllBytesAsync(_filePath));
    }

    [Fact]
    public async Task OversizedFileIsRejectedBeforeReplacement()
    {
        var original = new byte[LocalNotificationPreferenceFileStore.MaxEnvelopeBytes + 1];
        await File.WriteAllBytesAsync(_filePath, original);
        var store = CreateStore();
        var proposedBytes = NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff).Bytes;

        var read = await store.ReadAsync(Target);
        var cas = await store.CompareExchangeAsync(Target, 1, proposedBytes);

        Assert.Equal(NotificationPreferenceStoreReadStatus.Corrupt, read.Status);
        Assert.Equal(PersistenceCodes.InputTooLarge, read.Code);
        Assert.Equal(NotificationPreferenceStoreCasStatus.Conflict, cas.Status);
        Assert.Equal(PersistenceCodes.InputTooLarge, cas.Code);
        Assert.Equal(original, await File.ReadAllBytesAsync(_filePath));
    }

    [Fact]
    public async Task NoWriteConflictPreservesTheOldFile()
    {
        var original = CreateEnvelope(
            Target,
            2,
            NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff).Bytes);
        await File.WriteAllBytesAsync(_filePath, original);
        var store = CreateStore();
        var proposedBytes = NotificationPreferencesCodec.Serialize(
            NotificationPreferences.DefaultOff.WithEnabled(NotificationChannel.LocalInApp, true)).Bytes;

        var cas = await store.CompareExchangeAsync(Target, 1, proposedBytes);

        Assert.Equal(NotificationPreferenceStoreCasStatus.Conflict, cas.Status);
        Assert.Equal(PersistenceCodes.RevisionConflict, cas.Code);
        Assert.Equal(2, cas.Current!.Revision);
        Assert.Equal(original, await File.ReadAllBytesAsync(_filePath));
    }

    [Fact]
    public async Task TwoInstancesCompetingForTheSameFileAreSerialized()
    {
        Seed(Target, 1, NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff).Bytes);
        var first = CreateStore();
        var second = CreateStore();
        var firstBytes = NotificationPreferencesCodec.Serialize(
            NotificationPreferences.DefaultOff.WithEnabled(NotificationChannel.LocalInApp, true)).Bytes;
        var secondBytes = NotificationPreferencesCodec.Serialize(
            NotificationPreferences.DefaultOff.WithEnabled(NotificationChannel.PushoverPush, true)).Bytes;

        var firstTask = first.CompareExchangeAsync(Target, 1, firstBytes);
        var secondTask = second.CompareExchangeAsync(Target, 1, secondBytes);
        var results = await Task.WhenAll(firstTask, secondTask);

        var statuses = new[] { results[0].Status, results[1].Status };
        Assert.Contains(NotificationPreferenceStoreCasStatus.Committed, statuses);
        Assert.Contains(NotificationPreferenceStoreCasStatus.Conflict, statuses);
        Assert.Single(statuses, NotificationPreferenceStoreCasStatus.Committed);
        var winnerBytes = results[0].Status == NotificationPreferenceStoreCasStatus.Committed
            ? firstBytes
            : secondBytes;
        Assert.Equal(CreateEnvelope(Target, 2, winnerBytes), await File.ReadAllBytesAsync(_filePath));
    }

    [Fact]
    public async Task FinalRepresentableRevisionCanBeReadButNotAdvanced()
    {
        var bytes = NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff).Bytes;
        Seed(Target, long.MaxValue - 1, bytes);
        var store = CreateStore();
        Assert.Equal(NotificationPreferenceStoreCasStatus.Committed,
            (await store.CompareExchangeAsync(Target, long.MaxValue - 1, bytes)).Status);
        Assert.Equal(long.MaxValue, (await store.ReadAsync(Target)).Record!.Revision);
        Assert.Equal(NotificationPreferenceStoreCasStatus.Unavailable,
            (await store.CompareExchangeAsync(Target, long.MaxValue, bytes)).Status);
        Assert.Equal(CreateEnvelope(Target, long.MaxValue, bytes), await File.ReadAllBytesAsync(_filePath));
    }

    [Fact]
    public async Task MalformedProposedBytesDoNotWrite()
    {
        var bytes = NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff).Bytes;
        Seed(Target, 1, bytes);
        var store = CreateStore();
        var result = await store.CompareExchangeAsync(Target, 1, "invalid"u8.ToArray());
        Assert.Equal(NotificationPreferenceStoreCasStatus.Unavailable, result.Status);
        Assert.Equal(CreateEnvelope(Target, 1, bytes), await File.ReadAllBytesAsync(_filePath));
    }

    [Fact]
    public async Task ContendedMutexTimesOutWithoutWriting()
    {
        var bytes = NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff).Bytes;
        Seed(Target, 1, bytes);
        var store = new LocalNotificationPreferenceFileStore(Target, _filePath, TimeSpan.FromMilliseconds(150));
        var canonical = Path.GetFullPath(_filePath).ToUpperInvariant();
        var name = "Local\\HostAgent.NotificationCenter.Persistence." +
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var holder = Task.Run(() =>
        {
            using var mutex = new Mutex(false, name);
            if (!mutex.WaitOne(TimeSpan.FromSeconds(2))) throw new TimeoutException();
            try { entered.SetResult(); release.Wait(TimeSpan.FromSeconds(8)); }
            finally { mutex.ReleaseMutex(); }
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var timedOut = await store.CompareExchangeAsync(Target, 1, bytes);
            Assert.Equal(NotificationPreferenceStoreCasStatus.Unavailable, timedOut.Status);
            Assert.Equal(CreateEnvelope(Target, 1, bytes), await File.ReadAllBytesAsync(_filePath));
        }
        finally { release.Set(); await holder; }
    }

    [Fact]
    public async Task ContendedMutexCancellationReturnsCanceledWithoutWriting()
    {
        var bytes = NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff).Bytes;
        Seed(Target, 1, bytes);
        var store = new LocalNotificationPreferenceFileStore(Target, _filePath, TimeSpan.FromSeconds(2));
        var canonical = Path.GetFullPath(_filePath).ToUpperInvariant();
        var name = "Local\\HostAgent.NotificationCenter.Persistence." +
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var holder = Task.Run(() =>
        {
            using var mutex = new Mutex(false, name);
            if (!mutex.WaitOne(TimeSpan.FromSeconds(2))) throw new TimeoutException();
            try { entered.SetResult(); release.Wait(TimeSpan.FromSeconds(8)); }
            finally { mutex.ReleaseMutex(); }
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            using var cancellation = new CancellationTokenSource();
            var pending = store.CompareExchangeAsync(Target, 1, bytes, cancellation.Token);
            await Task.Delay(TimeSpan.FromMilliseconds(50));
            Assert.False(pending.IsCompleted, "The operation should remain blocked while the mutex is held.");
            cancellation.Cancel();
            var canceled = await pending.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(PersistenceCodes.Canceled, canceled.Code);
            Assert.Equal(CreateEnvelope(Target, 1, bytes), await File.ReadAllBytesAsync(_filePath));
        }
        finally { release.Set(); await holder; }
    }

    [Fact]
    public async Task CancellationBeforeOperationDoesNotWrite()
    {
        var original = CreateEnvelope(
            Target,
            1,
            NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff).Bytes);
        await File.WriteAllBytesAsync(_filePath, original);
        var store = CreateStore();
        var proposedBytes = NotificationPreferencesCodec.Serialize(
            NotificationPreferences.DefaultOff.WithEnabled(NotificationChannel.LocalInApp, true)).Bytes;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var read = await store.ReadAsync(Target, cancellation.Token);
        var cas = await store.CompareExchangeAsync(Target, 1, proposedBytes, cancellation.Token);

        Assert.Equal(NotificationPreferenceStoreReadStatus.Unavailable, read.Status);
        Assert.Equal(PersistenceCodes.Canceled, read.Code);
        Assert.Equal(NotificationPreferenceStoreCasStatus.Unavailable, cas.Status);
        Assert.Equal(PersistenceCodes.Canceled, cas.Code);
        Assert.Equal(original, await File.ReadAllBytesAsync(_filePath));
    }

    [RequiresDirectorySymbolicLink]
    public void ReparsePathIsRejectedWhenSymbolicLinksAreSupported()
    {
        var targetPath = Path.Combine(_directory, "target.store");
        SeedFile(targetPath, CreateEnvelope(
            Target,
            1,
            NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff).Bytes));
        var linkPath = Path.Combine(_directory, "link.store");
        File.CreateSymbolicLink(linkPath, targetPath);

        Assert.Throws<NotSupportedException>(() => CreateStore(linkPath));
    }

    [WindowsFact]
    public async Task ReplacedParentReparseDirectoryIsDeniedBeforeReadingTheTarget()
    {
        var parentPath = Path.Combine(_directory, "replaceable-parent");
        var movedParentPath = Path.Combine(_directory, "original-parent");
        var emptyTargetPath = Path.Combine(_directory, "empty-target");
        Directory.CreateDirectory(parentPath);
        Directory.CreateDirectory(emptyTargetPath);
        var targetPath = Path.Combine(parentPath, "preferences.store");
        var originalBytes = CreateEnvelope(
            Target,
            1,
            NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff).Bytes);
        SeedFile(targetPath, originalBytes);
        var store = CreateStore(targetPath);

        Directory.Move(parentPath, movedParentPath);
        Directory.CreateDirectory(parentPath);
        CreateDirectoryJunction(parentPath, emptyTargetPath);

        try
        {
            var read = await store.ReadAsync(Target);
            var proposedBytes = NotificationPreferencesCodec.Serialize(
                NotificationPreferences.DefaultOff.WithEnabled(NotificationChannel.LocalInApp, true)).Bytes;
            var cas = await store.CompareExchangeAsync(Target, 1, proposedBytes);

            Assert.Equal(NotificationPreferenceStoreReadStatus.Denied, read.Status);
            Assert.Equal(PersistenceCodes.Denied, read.Code);
            Assert.Equal(NotificationPreferenceStoreCasStatus.Denied, cas.Status);
            Assert.Equal(PersistenceCodes.Denied, cas.Code);
            Assert.Empty(Directory.GetFiles(emptyTargetPath));
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(Path.Combine(movedParentPath, "preferences.store")));
        }
        finally
        {
            Directory.Delete(parentPath);
            Directory.Move(movedParentPath, parentPath);
        }
    }

    [Fact]
    public void NonLocalAndMissingPathsAreRejected()
    {
        Assert.Throws<NotSupportedException>(() => CreateStore(@"\\server\share\preferences.store"));
        Assert.Throws<FileNotFoundException>(() => CreateStore(Path.Combine(_directory, "missing.store")));
    }

    private LocalNotificationPreferenceFileStore CreateStore(string? filePath = null) =>
        new(Target, filePath ?? _filePath, TimeSpan.FromSeconds(2));

    private void Seed(NotificationPreferenceTarget target, long revision, ReadOnlyMemory<byte> bytes) =>
        SeedFile(_filePath, CreateEnvelope(target, revision, bytes));

    private static void SeedFile(string path, byte[] bytes) => File.WriteAllBytes(path, bytes);

    private static void CreateDirectoryJunction(string junctionPath, string targetPath)
    {
        const uint GenericWrite = 0x40000000;
        const uint ShareReadWriteDelete = 0x00000007;
        const uint OpenExisting = 3;
        const uint FileFlagOpenReparsePoint = 0x00200000;
        const uint FileFlagBackupSemantics = 0x02000000;
        const uint FsctlSetReparsePoint = 0x000900A4;
        const uint MountPointTag = 0xA0000003;

        var fullTargetPath = Path.GetFullPath(targetPath);
        var substituteName = @"\??\" + fullTargetPath;
        var substituteBytes = Encoding.Unicode.GetBytes(substituteName);
        var printBytes = Encoding.Unicode.GetBytes(fullTargetPath);
        var pathBufferLength = substituteBytes.Length + sizeof(char) + printBytes.Length + sizeof(char);
        var reparseDataLength = 8 + pathBufferLength;
        var buffer = new byte[8 + reparseDataLength];

        BinaryPrimitives.WriteUInt32LittleEndian(buffer, MountPointTag);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4), checked((ushort)reparseDataLength));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(10), checked((ushort)substituteBytes.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(12), checked((ushort)(substituteBytes.Length + sizeof(char))));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(14), checked((ushort)printBytes.Length));
        substituteBytes.CopyTo(buffer, 16);
        printBytes.CopyTo(buffer, 16 + substituteBytes.Length + sizeof(char));

        using var handle = CreateFile(
            junctionPath,
            GenericWrite,
            ShareReadWriteDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint | FileFlagBackupSemantics,
            IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (!DeviceIoControl(
                handle,
                FsctlSetReparsePoint,
                buffer,
                checked((uint)buffer.Length),
                IntPtr.Zero,
                0,
                out _,
                IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint controlCode,
        byte[] inputBuffer,
        uint inputBufferSize,
        IntPtr outputBuffer,
        uint outputBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);

    private static byte[] CreateEnvelope(NotificationPreferenceTarget target, long revision, ReadOnlyMemory<byte> bytes)
    {
        var targetBytes = Encoding.UTF8.GetBytes(target.TargetId);
        var envelope = new byte[21 + targetBytes.Length + bytes.Length];
        Encoding.ASCII.GetBytes("HANP").CopyTo(envelope, 0);
        envelope[4] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(envelope.AsSpan(5), (uint)targetBytes.Length);
        Buffer.BlockCopy(targetBytes, 0, envelope, 9, targetBytes.Length);
        BinaryPrimitives.WriteInt64LittleEndian(envelope.AsSpan(9 + targetBytes.Length), revision);
        BinaryPrimitives.WriteUInt32LittleEndian(envelope.AsSpan(17 + targetBytes.Length), (uint)bytes.Length);
        bytes.CopyTo(envelope.AsMemory(21 + targetBytes.Length));
        return envelope;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
