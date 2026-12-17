using System.Text;
using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    [Fact]
    public void File_store_reads_empty_precreated_file_as_v2_with_no_active_policy()
    {
        using var fixture = new JournalFileFixture();
        var result = new PolicyGenerationJournalV2FileStore(fixture.Path).Read();

        Assert.Equal(PolicyGenerationJournalV2Record.CurrentFormatVersion, result.FormatVersion);
        Assert.False(result.LegacyV1ReadOnly);
        Assert.Null(result.LegacyV1Chain);
        Assert.NotNull(result.Version2Chain);
        Assert.Empty(result.Version2Chain.Records);
        Assert.Null(result.Version2Chain.ActivePolicy);
    }

    [Fact]
    public void File_store_validates_pending_installer_before_selecting_active_policy()
    {
        using var fixture = new JournalFileFixture();
        var store = new PolicyGenerationJournalV2FileStore(fixture.Path);
        var frames = new List<byte[]>();
        var pending = CreatePendingInstaller(frames, PolicyGenerationJournalV2RecordPurpose.FreshInstall);

        var pendingAppend = store.Append(pending);
        Assert.Equal(PolicyGenerationJournalV2AppendStatus.Committed, pendingAppend.Status);
        Assert.NotNull(pendingAppend.Readback?.Version2Chain);
        Assert.True(pendingAppend.Readback.Version2Chain.RecoveryRequired);
        Assert.Null(pendingAppend.Readback.Version2Chain.ActivePolicy);

        Append(frames, pending);
        var active = CreateInstallerActive(frames, pending);
        var activeAppend = store.Append(active);

        Assert.Equal(PolicyGenerationJournalV2AppendStatus.Committed, activeAppend.Status);
        Assert.NotNull(activeAppend.Readback?.Version2Chain?.ActivePolicy);
        Assert.False(activeAppend.Readback.Version2Chain.RecoveryRequired);
        Assert.Equal(frames.Count + 1, activeAppend.Readback.Version2Chain.Records.Count);
        Assert.Equal(active.JournalSequence, activeAppend.Readback.Version2Chain.ActivePolicy.JournalSequence);
        Append(frames, active);
        Assert.Equal(frames.SelectMany(static frame => frame).ToArray(), File.ReadAllBytes(fixture.Path));
    }

    [Fact]
    public void File_store_appends_ordinary_prepare_and_active_only_after_full_chain_validation()
    {
        using var fixture = new JournalFileFixture();
        var frames = FreshInstallSuccess();
        var existingBytes = frames.SelectMany(static frame => frame).ToArray();
        File.WriteAllBytes(fixture.Path, existingBytes);
        var store = new PolicyGenerationJournalV2FileStore(fixture.Path);
        var (prepare, active) = AddOrdinaryPair(frames, appendActive: false);

        var prepared = store.Append(prepare);
        Assert.Equal(PolicyGenerationJournalV2AppendStatus.Committed, prepared.Status);
        Assert.True(prepared.Readback!.Version2Chain!.RecoveryRequired);
        Assert.Null(prepared.Readback.Version2Chain.ActivePolicy);
        byte[] preparedBytes = [.. existingBytes, .. PolicyGenerationJournalV2Codec.Encode(prepare)];
        Assert.Equal(preparedBytes, File.ReadAllBytes(fixture.Path));

        var committed = store.Append(active);
        Assert.Equal(PolicyGenerationJournalV2AppendStatus.Committed, committed.Status);
        Assert.False(committed.Readback!.Version2Chain!.RecoveryRequired);
        Assert.Equal(2UL, committed.Readback.Version2Chain.ActivePolicy!.PolicyGeneration);
        Assert.Equal(frames.Count + 1, committed.Readback.Version2Chain.Records.Count);
        byte[] committedBytes = [.. preparedBytes, .. PolicyGenerationJournalV2Codec.Encode(active)];
        Assert.Equal(committedBytes, File.ReadAllBytes(fixture.Path));
    }

    [Fact]
    public void File_store_reads_v1_as_read_only_and_refuses_append_without_changing_bytes()
    {
        using var fixture = new JournalFileFixture();
        var v1Frame = CreateV1Frame();
        File.WriteAllBytes(fixture.Path, v1Frame);
        var before = File.ReadAllBytes(fixture.Path);
        var store = new PolicyGenerationJournalV2FileStore(fixture.Path);

        var result = store.Read();
        Assert.Equal(1, result.FormatVersion);
        Assert.True(result.LegacyV1ReadOnly);
        Assert.NotNull(result.LegacyV1Chain);
        Assert.Null(result.Version2Chain);
        Assert.Throws<InvalidOperationException>(() => store.Append(
            CreatePendingInstaller([], PolicyGenerationJournalV2RecordPurpose.FreshInstall)));
        Assert.Equal(before, File.ReadAllBytes(fixture.Path));
    }

    [Theory]
    [InlineData("mixed")]
    [InlineData("corrupt")]
    [InlineData("torn")]
    public void File_store_rejects_mixed_corrupt_or_torn_chain_without_changing_bytes(string damage)
    {
        using var fixture = new JournalFileFixture();
        var v1Frame = CreateV1Frame();
        var v2Frame = PolicyGenerationJournalV2Codec.Encode(
            CreatePendingInstaller([], PolicyGenerationJournalV2RecordPurpose.FreshInstall));
        var bytes = damage switch
        {
            "mixed" => [.. v1Frame, .. v2Frame],
            "corrupt" => [.. v2Frame[..^1], (byte)(v2Frame[^1] ^ 1)],
            "torn" => v2Frame[..^1],
            _ => throw new ArgumentOutOfRangeException(nameof(damage))
        };
        File.WriteAllBytes(fixture.Path, bytes);
        var before = File.ReadAllBytes(fixture.Path);
        var store = new PolicyGenerationJournalV2FileStore(fixture.Path);

        Assert.Throws<InvalidDataException>(() => store.Read());
        Assert.Throws<InvalidDataException>(() => store.Append(
            CreatePendingInstaller([], PolicyGenerationJournalV2RecordPurpose.FreshInstall)));
        Assert.Equal(before, File.ReadAllBytes(fixture.Path));
    }

    [Fact]
    public void File_store_never_creates_a_missing_explicit_file()
    {
        using var fixture = new JournalFileFixture();
        File.Delete(fixture.Path);
        var store = new PolicyGenerationJournalV2FileStore(fixture.Path);

        Assert.Throws<IOException>(() => store.Read());
        Assert.Throws<IOException>(() => store.Append(
            CreatePendingInstaller([], PolicyGenerationJournalV2RecordPurpose.FreshInstall)));
        Assert.False(File.Exists(fixture.Path));
    }

    [Fact]
    public void File_store_writer_respects_read_only_share_and_does_not_change_file_on_conflict()
    {
        using var fixture = new JournalFileFixture();
        var store = new PolicyGenerationJournalV2FileStore(fixture.Path);
        var pending = CreatePendingInstaller([], PolicyGenerationJournalV2RecordPurpose.FreshInstall);
        var before = File.ReadAllBytes(fixture.Path);
        PolicyGenerationJournalV2AppendResult result;
        using (var incompatibleWriter = new FileStream(fixture.Path, FileMode.Open, FileAccess.Write, FileShare.Read))
            result = store.Append(pending);

        Assert.Equal(PolicyGenerationJournalV2AppendStatus.Indeterminate, result.Status);
        Assert.Null(result.Readback);
        Assert.Equal(before, File.ReadAllBytes(fixture.Path));
    }

    [Fact]
    public void File_store_rejects_oversized_file_without_changing_its_length()
    {
        using var fixture = new JournalFileFixture();
        using (var stream = new FileStream(fixture.Path, FileMode.Open, FileAccess.Write, FileShare.Read))
            stream.SetLength(PolicyGenerationJournalV2Codec.MaximumJournalBytes + 1L);
        var store = new PolicyGenerationJournalV2FileStore(fixture.Path);

        Assert.Throws<InvalidDataException>(() => store.Read());
        Assert.Throws<InvalidDataException>(() => store.Append(
            CreatePendingInstaller([], PolicyGenerationJournalV2RecordPurpose.FreshInstall)));
        Assert.Equal(PolicyGenerationJournalV2Codec.MaximumJournalBytes + 1L, new FileInfo(fixture.Path).Length);
    }

    [Theory]
    [InlineData("ShortWrite")]
    [InlineData("Flush")]
    [InlineData("Readback")]
    [InlineData("InvalidReadback")]
    public void File_store_reports_indeterminate_after_write_flush_or_readback_ambiguity(string faultName)
    {
        using var fixture = new JournalFileFixture();
        var fault = Enum.Parse<StoreIoFault>(faultName);
        var io = new FaultInjectingStoreIo(fault);
        var store = new PolicyGenerationJournalV2FileStore(fixture.Path, io);
        var pending = CreatePendingInstaller([], PolicyGenerationJournalV2RecordPurpose.FreshInstall);

        var result = store.Append(pending);

        Assert.Equal(PolicyGenerationJournalV2AppendStatus.Indeterminate, result.Status);
        Assert.Null(result.Readback);
        Assert.True(new FileInfo(fixture.Path).Length > 0);
        if (fault == StoreIoFault.InvalidReadback)
        {
            Assert.True(io.InvalidDataReadbackInjected);
            Assert.Equal(PolicyGenerationJournalV2Codec.Encode(pending), File.ReadAllBytes(fixture.Path));
        }
    }

    [Fact]
    public async Task File_store_serializes_transition_appends_within_one_instance()
    {
        using var fixture = new JournalFileFixture();
        using var writerEntered = new ManualResetEventSlim();
        using var releaseWriter = new ManualResetEventSlim();
        using var activeStarted = new ManualResetEventSlim();
        var io = new BlockingStoreIo(writerEntered, releaseWriter);
        var store = new PolicyGenerationJournalV2FileStore(fixture.Path, io);
        var frames = new List<byte[]>();
        var pending = CreatePendingInstaller(frames, PolicyGenerationJournalV2RecordPurpose.FreshInstall);
        Append(frames, pending);
        var active = CreateInstallerActive(frames, pending);

        var pendingTask = Task.Run(() => store.Append(pending));
        Assert.True(writerEntered.Wait(TimeSpan.FromSeconds(5)));
        var activeTask = Task.Run(() =>
        {
            activeStarted.Set();
            return store.Append(active);
        });
        Assert.True(activeStarted.Wait(TimeSpan.FromSeconds(5)));
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.False(activeTask.IsCompleted);

        releaseWriter.Set();
        var results = await Task.WhenAll(pendingTask, activeTask);

        Assert.All(results, result => Assert.Equal(PolicyGenerationJournalV2AppendStatus.Committed, result.Status));
        var chain = store.Read().Version2Chain!;
        Assert.False(chain.RecoveryRequired);
        Assert.Equal(active.JournalSequence, chain.ActivePolicy!.JournalSequence);
    }

    private static byte[] CreateV1Frame() => PolicyGenerationJournalCodec.Encode(new PolicyGenerationJournalRecord(
        1, 1, new string('0', 64), PolicyGenerationRecordType.Active, Guid.NewGuid(), Encoding.UTF8.GetBytes("{}")));

    private enum StoreIoFault
    {
        ShortWrite,
        Flush,
        Readback,
        InvalidReadback
    }

    private sealed class JournalFileFixture : IDisposable
    {
        internal JournalFileFixture() => Path = System.IO.Path.GetTempFileName();
        internal string Path { get; }
        public void Dispose()
        {
            if (File.Exists(Path))
                File.Delete(Path);
        }
    }

    private sealed class FaultInjectingStoreIo(StoreIoFault fault) : IPolicyGenerationJournalV2FileStoreIo
    {
        private readonly WindowsPolicyGenerationJournalV2FileStoreIo inner = new();
        private int readCount;
        internal bool InvalidDataReadbackInjected { get; private set; }

        public byte[] ReadAllBytes(string path)
        {
            readCount++;
            if (fault == StoreIoFault.Readback && readCount == 2)
                throw new IOException("injected_readback_failure");
            if (fault == StoreIoFault.InvalidReadback && readCount == 2)
            {
                InvalidDataReadbackInjected = true;
                throw new InvalidDataException("injected_invalid_readback");
            }
            return inner.ReadAllBytes(path);
        }

        public void AppendAndFlush(string path, byte[] frame)
        {
            if (fault == StoreIoFault.ShortWrite)
            {
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                stream.Write(frame, 0, Math.Max(1, frame.Length / 2));
                stream.Flush(flushToDisk: true);
                throw new IOException("injected_short_write");
            }

            if (fault == StoreIoFault.Flush)
            {
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                stream.Write(frame);
                stream.Flush(flushToDisk: false);
                throw new IOException("injected_flush_failure");
            }

            inner.AppendAndFlush(path, frame);
        }
    }

    private sealed class BlockingStoreIo(
        ManualResetEventSlim writerEntered,
        ManualResetEventSlim releaseWriter) : IPolicyGenerationJournalV2FileStoreIo
    {
        private readonly WindowsPolicyGenerationJournalV2FileStoreIo inner = new();
        private int appendCount;

        public byte[] ReadAllBytes(string path) => inner.ReadAllBytes(path);

        public void AppendAndFlush(string path, byte[] frame)
        {
            if (Interlocked.Increment(ref appendCount) == 1)
            {
                writerEntered.Set();
                if (!releaseWriter.Wait(TimeSpan.FromSeconds(5)))
                    throw new IOException("injected_append_gate_timeout");
            }
            inner.AppendAndFlush(path, frame);
        }
    }
}
