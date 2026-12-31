using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace HostAgent.Infrastructure.Administration;

/// <summary>Isolated, deterministic V3 epoch-anchor proof. No journal I/O, migration,
/// actor authorization or production decoding/writer integration is provided.</summary>
internal static class PolicyGenerationJournalV3AnchorCodec
{
    private const int HeaderBytes = sizeof(uint);
    internal const int MaximumAnchorBytes = 2048;

    internal static byte[] EncodeAnchor(IReadOnlyList<byte[]> v2Frames)
    {
        ArgumentNullException.ThrowIfNull(v2Frames);
        // Derive all anchor fields from the exact strictly decoded V2 prefix, never
        // from a caller-constructed chain or an externally supplied identity.
        var snapshot = new List<byte[]>();
        var prefixBytes = 0;
        foreach (var frame in v2Frames)
        {
            if (frame is null || frame.Length < HeaderBytes + PolicyGenerationJournalV2Codec.ChecksumLength + 1 ||
                frame.Length > PolicyGenerationJournalV2Codec.MaximumJournalBytes - prefixBytes)
                throw InvalidAnchor();
            snapshot.Add(frame.ToArray());
            prefixBytes += frame.Length;
        }
        var chain = PolicyGenerationJournalV2Codec.DecodeChain(snapshot);
        if (chain.RecoveryRequired || chain.PendingRecord is not null ||
            chain.ActivePolicy is not { InstalledIdentity: { } identity } active ||
            chain.FinalRecordSha256 is not { } tail || chain.JournalSequence == ulong.MaxValue ||
            chain.EffectivePolicyGeneration is not > 0 || chain.EffectivePolicyGeneration != active.PolicyGeneration ||
            chain.PolicyGenerationHighWater < active.PolicyGeneration)
            throw InvalidAnchor();

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("formatVersion", 3);
            writer.WriteString("recordKind", "EpochAnchor");
            writer.WriteNumber("journalSequence", chain.JournalSequence + 1);
            writer.WriteString("previousRecordSha256", tail);
            writer.WriteNumber("activeJournalSequence", active.JournalSequence);
            writer.WriteString("activeRecordSha256", active.RecordSha256);
            writer.WriteNumber("effectivePolicyGeneration", active.PolicyGeneration);
            writer.WriteNumber("policyGenerationHighWater", chain.PolicyGenerationHighWater);
            writer.WriteString("productCode", identity.ProductCode.ToString("N"));
            writer.WriteString("serviceBinarySha256", identity.ServiceBinarySha256);
            writer.WriteString("helperBinarySha256", identity.HelperBinarySha256);
            writer.WriteString("canonicalPolicyPayloadSha256", active.CanonicalPolicyPayloadSha256);
            writer.WriteString("serviceProjectionSha256", active.ServiceProjectionSha256);
            writer.WriteString("helperProjectionSha256", active.HelperProjectionSha256);
            writer.WriteEndObject();
        }
        var body = buffer.ToArray();
        var length = checked(body.Length + HeaderBytes + PolicyGenerationJournalV2Codec.ChecksumLength);
        if (length > MaximumAnchorBytes || length > PolicyGenerationJournalV2Codec.MaximumJournalBytes - prefixBytes)
            throw InvalidAnchor();
        var output = new byte[length];
        BinaryPrimitives.WriteUInt32LittleEndian(output, checked((uint)body.Length));
        body.CopyTo(output.AsSpan(HeaderBytes));
        SHA256.HashData(body).CopyTo(output.AsSpan(HeaderBytes + body.Length));
        return output;
    }

    /// <summary>Only the exact canonical anchor for this prefix is accepted. Comparing
    /// with a derivation rejects extra/missing fields, alternate encodings and checksums,
    /// with no permissive parse or implicit migration.</summary>
    internal static bool ValidateAnchor(IReadOnlyList<byte[]> v2Frames, ReadOnlySpan<byte> anchor)
    {
        if (anchor.Length is < HeaderBytes + PolicyGenerationJournalV2Codec.ChecksumLength + 1 or > MaximumAnchorBytes)
            return false;
        try { return anchor.SequenceEqual(EncodeAnchor(v2Frames)); }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or OverflowException or JsonException)
        {
            return false;
        }
    }

    private static InvalidDataException InvalidAnchor() => new("policy_generation_v3_anchor_invalid");
}
