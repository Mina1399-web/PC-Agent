using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class PolicyGenerationJournalCodecTests
{
    [Fact]
    public void Empty_in_memory_journal_has_no_active_generation()
    {
        var chain = PolicyGenerationJournalCodec.DecodeChain([]);

        Assert.Empty(chain.Records);
        Assert.Null(chain.FinalRecordSha256);
    }

    [Theory]
    [InlineData(PolicyGenerationRecordType.Active)]
    [InlineData(PolicyGenerationRecordType.PendingInstaller)]
    [InlineData(PolicyGenerationRecordType.InstallerRollback)]
    public void Record_round_trips_deterministically_without_file_access(PolicyGenerationRecordType recordType)
    {
        var record = NewRecord(1, ZeroHash, recordType);

        var encoded = PolicyGenerationJournalCodec.Encode(record);
        var decoded = PolicyGenerationJournalCodec.Decode(encoded);

        Assert.Equal(encoded, PolicyGenerationJournalCodec.Encode(decoded));
        Assert.Equal(record.FormatVersion, decoded.FormatVersion);
        Assert.Equal(record.Generation, decoded.Generation);
        Assert.Equal(record.PreviousRecordSha256, decoded.PreviousRecordSha256);
        Assert.Equal(record.RecordType, decoded.RecordType);
        Assert.Equal(record.RequestId, decoded.RequestId);
        Assert.Equal(record.CanonicalPolicyPayload.ToArray(), decoded.CanonicalPolicyPayload.ToArray());
    }

    [Fact]
    public void Record_copies_caller_payload_and_preserves_opaque_canonical_bytes()
    {
        byte[] source = [0x00, 0x7f, 0xff];
        var record = new PolicyGenerationJournalRecord(1, 1, ZeroHash, PolicyGenerationRecordType.Active,
            Guid.ParseExact("00112233445566778899aabbccddeeff", "N"), source);
        source[0] = 0xff;

        var decoded = PolicyGenerationJournalCodec.Decode(PolicyGenerationJournalCodec.Encode(record));

        Assert.Equal(new byte[] { 0x00, 0x7f, 0xff }, decoded.CanonicalPolicyPayload.ToArray());
    }

    [Fact]
    public void Chain_requires_genesis_then_exact_generation_and_previous_record_hash()
    {
        var first = PolicyGenerationJournalCodec.Encode(NewRecord(1, ZeroHash, PolicyGenerationRecordType.PendingInstaller));
        var firstHash = Convert.ToHexString(SHA256.HashData(first));
        var second = PolicyGenerationJournalCodec.Encode(NewRecord(2, firstHash, PolicyGenerationRecordType.Active));

        var chain = PolicyGenerationJournalCodec.DecodeChain([first, second]);

        Assert.Equal(2, chain.Records.Count);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(second)), chain.FinalRecordSha256);
    }

    [Fact]
    public void Chain_requires_increasing_generations_but_does_not_require_contiguous_numbers()
    {
        var first = PolicyGenerationJournalCodec.Encode(NewRecord(1, ZeroHash, PolicyGenerationRecordType.Active));
        var firstHash = Convert.ToHexString(SHA256.HashData(first));
        var duplicate = PolicyGenerationJournalCodec.Encode(NewRecord(1, firstHash, PolicyGenerationRecordType.Active));
        var skipped = PolicyGenerationJournalCodec.Encode(NewRecord(3, Convert.ToHexString(SHA256.HashData(first)), PolicyGenerationRecordType.Active));
        var earlier = PolicyGenerationJournalCodec.Encode(NewRecord(2, ZeroHash, PolicyGenerationRecordType.Active));
        var backward = PolicyGenerationJournalCodec.Encode(NewRecord(1, Convert.ToHexString(SHA256.HashData(earlier)), PolicyGenerationRecordType.Active));

        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalCodec.DecodeChain([first, duplicate]));
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalCodec.DecodeChain([earlier, backward]));
        Assert.Equal(3UL, Assert.Single(PolicyGenerationJournalCodec.DecodeChain([first, skipped]).Records.Skip(1)).Generation);
    }

    [Fact]
    public void Decoder_rejects_torn_frame_bad_length_and_checksum_corruption()
    {
        var encoded = PolicyGenerationJournalCodec.Encode(NewRecord(1, ZeroHash, PolicyGenerationRecordType.Active));
        var torn = encoded[..^1];
        var badLength = encoded.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(badLength.AsSpan(0, sizeof(uint)), checked((uint)(encoded.Length + 1)));
        var badChecksum = encoded.ToArray();
        badChecksum[^1] ^= 0x80;

        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalCodec.Decode(torn));
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalCodec.Decode(badLength));
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalCodec.Decode(badChecksum));
    }

    [Fact]
    public void Decoder_rejects_unknown_fields_duplicate_fields_and_unknown_record_types()
    {
        Assert.Throws<InvalidDataException>(() => DecodeRawJson("{\"formatVersion\":1,\"generation\":1,\"previousRecordSha256\":\"" + ZeroHash + "\",\"recordType\":\"Other\",\"requestId\":\"00000000000000000000000000000001\",\"canonicalPolicyPayload\":\"e30=\"}"));
        Assert.Throws<InvalidDataException>(() => DecodeRawJson("{\"formatVersion\":1,\"formatVersion\":1,\"generation\":1,\"previousRecordSha256\":\"" + ZeroHash + "\",\"recordType\":\"Active\",\"requestId\":\"00000000000000000000000000000001\",\"canonicalPolicyPayload\":\"e30=\"}"));
        Assert.Throws<InvalidDataException>(() => DecodeRawJson("{\"formatVersion\":1,\"generation\":1,\"previousRecordSha256\":\"" + ZeroHash + "\",\"recordType\":\"Active\",\"requestId\":\"00000000000000000000000000000001\",\"canonicalPolicyPayload\":\"e30=\",\"unexpected\":true}"));
    }

    [Fact]
    public void Decoder_rejects_noncanonical_json_and_wrong_field_types()
    {
        Assert.Throws<InvalidDataException>(() => DecodeRawJson("{ \"formatVersion\":1,\"generation\":1,\"previousRecordSha256\":\"" + ZeroHash + "\",\"recordType\":\"Active\",\"requestId\":\"00112233445566778899aabbccddeeff\",\"canonicalPolicyPayload\":\"e30=\"}"));
        Assert.Throws<InvalidDataException>(() => DecodeRawJson("{\"formatVersion\":\"1\",\"generation\":1,\"previousRecordSha256\":\"" + ZeroHash + "\",\"recordType\":\"Active\",\"requestId\":\"00112233445566778899aabbccddeeff\",\"canonicalPolicyPayload\":\"e30=\"}"));
        Assert.Throws<InvalidDataException>(() => DecodeRawJson("{\"formatVersion\":1,\"generation\":1,\"previousRecordSha256\":null,\"recordType\":\"Active\",\"requestId\":\"00112233445566778899aabbccddeeff\",\"canonicalPolicyPayload\":\"e30=\"}"));
    }

    [Fact]
    public void Encoder_rejects_invalid_generation_hash_request_and_record_type()
    {
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalCodec.Encode(NewRecord(0, ZeroHash, PolicyGenerationRecordType.Active)));
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalCodec.Encode(new PolicyGenerationJournalRecord(2, 1, ZeroHash, PolicyGenerationRecordType.Active, Guid.NewGuid(), new byte[] { 1 })));
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalCodec.Encode(NewRecord(1, "not-a-hash", PolicyGenerationRecordType.Active)));
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalCodec.Encode(new PolicyGenerationJournalRecord(1, 1, ZeroHash, PolicyGenerationRecordType.Active, Guid.Empty, new byte[] { 1 })));
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalCodec.Encode(new PolicyGenerationJournalRecord(1, 1, ZeroHash, PolicyGenerationRecordType.Active, Guid.NewGuid(), ReadOnlyMemory<byte>.Empty)));
        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalCodec.Encode(NewRecord(1, ZeroHash, (PolicyGenerationRecordType)99)));
    }

    [Fact]
    public void Model_rejects_payload_that_cannot_fit_within_the_journal_bound_before_copying()
    {
        var oversized = new byte[PolicyGenerationJournalCodec.MaximumJournalBytes];

        Assert.Throws<InvalidDataException>(() => new PolicyGenerationJournalRecord(
            1, 1, ZeroHash, PolicyGenerationRecordType.Active, Guid.NewGuid(), oversized));
    }

    [Fact]
    public void Chain_rejects_payload_that_changes_after_its_frame_was_hashed()
    {
        var first = PolicyGenerationJournalCodec.Encode(NewRecord(1, ZeroHash, PolicyGenerationRecordType.Active));
        var second = PolicyGenerationJournalCodec.Encode(NewRecord(2, Convert.ToHexString(SHA256.HashData(first)), PolicyGenerationRecordType.Active));
        var changed = first.ToArray();
        changed[sizeof(uint) + 10] ^= 1;

        Assert.Throws<InvalidDataException>(() => PolicyGenerationJournalCodec.DecodeChain([changed, second]));
    }

    private static PolicyGenerationJournalRecord NewRecord(ulong generation, string previousHash, PolicyGenerationRecordType type) =>
        new(1, generation, previousHash, type, Guid.ParseExact("00112233445566778899aabbccddeeff", "N"), Encoding.UTF8.GetBytes("{\"mode\":\"Shadow\"}"));

    private static string ZeroHash => new('0', 64);

    private static PolicyGenerationJournalRecord DecodeRawJson(string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var frame = new byte[sizeof(uint) + body.Length + PolicyGenerationJournalCodec.ChecksumLength];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, sizeof(uint)), checked((uint)body.Length));
        body.CopyTo(frame.AsSpan(sizeof(uint)));
        SHA256.HashData(body).CopyTo(frame.AsSpan(sizeof(uint) + body.Length));
        return PolicyGenerationJournalCodec.Decode(frame);
    }
}
