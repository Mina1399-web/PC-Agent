using System.Buffers.Binary;
using System.Text;
using HostAgent.NotificationCenter.Models;
using HostAgent.NotificationCenter.Persistence;
using Xunit;

namespace HostAgent.NotificationCenter.Persistence.Tests;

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
    public async Task ContendedMutexTimesOutOrCancelsWithoutWriting()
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
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(25));
            var canceled = await store.CompareExchangeAsync(Target, 1, bytes, cts.Token);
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

    [Fact]
    public void ReparsePathIsRejectedWhenSymbolicLinksAreSupported()
    {
        var targetPath = Path.Combine(_directory, "target.store");
        SeedFile(targetPath, CreateEnvelope(
            Target,
            1,
            NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff).Bytes));
        var linkPath = Path.Combine(_directory, "link.store");
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        Assert.Throws<NotSupportedException>(() => CreateStore(linkPath));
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
