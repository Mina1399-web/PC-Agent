using System.Security.Cryptography;
using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class PolicyGenerationJournalStoreTests : IDisposable
{
    private readonly string path = Path.GetTempFileName();
    private static readonly string Genesis = new('0', 64);
    private PolicyGenerationJournalStore Store => new(path);

    [Fact]
    public void Reopens_and_validates_the_complete_appended_chain()
    {
        var empty = Store.Read();
        Assert.Empty(empty.Records);
        Assert.Null(empty.FinalRecordSha256);

        var first = Record(1, Genesis);
        var firstBytes = PolicyGenerationJournalCodec.Encode(first);
        var firstReadback = Store.Append(first);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(firstBytes)), firstReadback.FinalRecordSha256);
        var second = Record(3, firstReadback.FinalRecordSha256!);
        var secondBytes = PolicyGenerationJournalCodec.Encode(second);
        var secondReadback = Store.Append(second);
        var reopened = Store.Read();

        Assert.Equal(Convert.ToHexString(SHA256.HashData(secondBytes)), secondReadback.FinalRecordSha256);
        Assert.Equal(secondReadback.FinalRecordSha256, reopened.FinalRecordSha256);
        Assert.Equal(new[] { first.RequestId, second.RequestId }, reopened.Records.Select(r => r.RequestId));
        Assert.Equal(firstBytes.Concat(secondBytes).ToArray(), File.ReadAllBytes(path));
    }

    [Fact]
    public void Missing_journal_is_never_created()
    {
        File.Delete(path);
        Assert.Throws<IOException>(() => Store.Read());
        Assert.Throws<IOException>(() => Store.Append(Record(1, Genesis)));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Append_rejects_a_stale_parent_without_modifying_a_valid_file()
    {
        var original = PolicyGenerationJournalCodec.Encode(Record(1, Genesis));
        File.WriteAllBytes(path, original);
        Assert.Throws<InvalidDataException>(() => Store.Append(Record(2, Genesis)));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("short-header")]
    [InlineData("excessive-body-length")]
    [InlineData("torn-checksum")]
    [InlineData("bad-checksum")]
    [InlineData("wrong-link")]
    public void Rejects_the_whole_damaged_chain_and_never_repairs_the_file(string damage)
    {
        var first = PolicyGenerationJournalCodec.Encode(Record(1, Genesis));
        var second = PolicyGenerationJournalCodec.Encode(Record(2, Convert.ToHexString(SHA256.HashData(first))));
        byte[] tail = damage switch
        {
            "short-header" => [0x12],
            "excessive-body-length" => Enumerable.Repeat(byte.MaxValue, 100).ToArray(),
            "torn-checksum" => second[..^1],
            "bad-checksum" => [.. second[..^1], (byte)(second[^1] ^ 1)],
            "wrong-link" => PolicyGenerationJournalCodec.Encode(Record(2, Genesis)),
            _ => throw new ArgumentOutOfRangeException(nameof(damage))
        };
        byte[] original = [.. first, .. tail];
        File.WriteAllBytes(path, original);

        Assert.Throws<InvalidDataException>(() => Store.Read());
        Assert.Throws<InvalidDataException>(() => Store.Append(Record(3, Convert.ToHexString(SHA256.HashData(tail)))));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void Rejects_an_oversized_file_before_allocating_for_its_contents()
    {
        using (var stream = File.OpenWrite(path))
            stream.SetLength(PolicyGenerationJournalCodec.MaximumJournalBytes + 1L);
        Assert.Throws<InvalidDataException>(() => Store.Read());
        Assert.Throws<InvalidDataException>(() => Store.Append(Record(1, Genesis)));
        Assert.Equal(PolicyGenerationJournalCodec.MaximumJournalBytes + 1L, new FileInfo(path).Length);
    }

    [Fact]
    public void Append_honors_an_incompatible_open_handle()
    {
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<IOException>(() => Store.Append(Record(1, Genesis)));
        Assert.Empty(File.ReadAllBytes(path));
    }

    private static PolicyGenerationJournalRecord Record(ulong generation, string previousHash) =>
        new(1, generation, previousHash, PolicyGenerationRecordType.Active, Guid.NewGuid(), new byte[] { 1, 2, 3 });

    public void Dispose() => File.Delete(path);
}
