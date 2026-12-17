using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HostAgent.Infrastructure.Administration;

/// <summary>Canonical bounded v2 codec. It performs no file access and exposes no append operation.</summary>
public static class PolicyGenerationJournalV2Codec
{
    public const int MaximumJournalBytes = PolicyGenerationJournalCodec.MaximumJournalBytes;
    public const int ChecksumLength = PolicyGenerationJournalCodec.ChecksumLength;
    private const int HeaderLength = sizeof(uint);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly string ZeroHash = new('0', 64);
    private static readonly string[] PropertyNames =
    [
        "formatVersion", "recordKind", "recordPurpose", "journalSequence", "previousRecordSha256",
        "correlationId", "effectivePolicyGeneration", "policyGenerationHighWater", "priorPolicyGeneration",
        "targetPolicyGeneration", "referencedRecordKind", "referencedJournalSequence", "referencedRecordSha256",
        "relatedPendingJournalSequence", "relatedPendingRecordSha256", "relatedActiveJournalSequence",
        "relatedActiveRecordSha256", "canonicalPolicyPayload", "canonicalPolicyPayloadSha256",
        "sourceIdentity", "targetIdentity", "preflightSnapshot",
        "serviceProjectionSha256", "helperProjectionSha256", "priorServiceProjectionSha256",
        "priorHelperProjectionSha256", "preflightSha256"
    ];

    public static byte[] Encode(PolicyGenerationJournalV2Record record)
    {
        ArgumentNullException.ThrowIfNull(record);
        PolicyGenerationJournalV2Validator.ValidateRecordShape(record);
        var body = EncodeBody(record);
        var frameLength = checked(HeaderLength + body.Length + ChecksumLength);
        if (frameLength > MaximumJournalBytes)
            throw InvalidRecord();

        var frame = new byte[frameLength];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, HeaderLength), checked((uint)body.Length));
        body.CopyTo(frame.AsSpan(HeaderLength));
        SHA256.HashData(body).CopyTo(frame.AsSpan(HeaderLength + body.Length));
        return frame;
    }

    public static PolicyGenerationJournalV2Record Decode(ReadOnlySpan<byte> frame)
    {
        var body = ReadBody(frame);
        JsonDocument document;
        try
        {
            _ = StrictUtf8.GetString(body);
            document = JsonDocument.Parse(body.ToArray(), new JsonDocumentOptions
            {
                MaxDepth = 2,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false
            });
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException)
        {
            throw InvalidRecord();
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw InvalidRecord();
            var properties = root.EnumerateObject().ToArray();
            if (properties.Length != PropertyNames.Length ||
                !properties.Select(static property => property.Name).SequenceEqual(PropertyNames, StringComparer.Ordinal))
                throw InvalidRecord();

            var format = RequiredInt32(root, "formatVersion");
            var kind = PolicyGenerationJournalV2Validator.ParseKind(RequiredString(root, "recordKind"));
            var purpose = PolicyGenerationJournalV2Validator.ParsePurpose(RequiredString(root, "recordPurpose"));
            var sequence = RequiredUInt64(root, "journalSequence");
            var previousHash = RequiredString(root, "previousRecordSha256");
            var correlationText = RequiredString(root, "correlationId");
            if (!Guid.TryParseExact(correlationText, "N", out var correlationId) ||
                correlationId == Guid.Empty || correlationId.ToString("N") != correlationText)
                throw InvalidRecord();

            var effective = OptionalUInt64(root, "effectivePolicyGeneration");
            var highWater = RequiredUInt64(root, "policyGenerationHighWater");
            var prior = OptionalUInt64(root, "priorPolicyGeneration");
            var target = OptionalUInt64(root, "targetPolicyGeneration");
            var referencedKindText = OptionalString(root, "referencedRecordKind");
            PolicyGenerationJournalV2RecordKind? referencedKind = referencedKindText is null
                ? null
                : PolicyGenerationJournalV2Validator.ParseKind(referencedKindText);
            var referencedSequence = OptionalUInt64(root, "referencedJournalSequence");
            var referencedHash = OptionalString(root, "referencedRecordSha256");
            var relatedPendingSequence = OptionalUInt64(root, "relatedPendingJournalSequence");
            var relatedPendingHash = OptionalString(root, "relatedPendingRecordSha256");
            var relatedActiveSequence = OptionalUInt64(root, "relatedActiveJournalSequence");
            var relatedActiveHash = OptionalString(root, "relatedActiveRecordSha256");
            var payloadText = RequiredString(root, "canonicalPolicyPayload");
            var payloadHash = RequiredString(root, "canonicalPolicyPayloadSha256");
            var sourceIdentity = OptionalIdentity(root, "sourceIdentity");
            var targetIdentity = OptionalIdentity(root, "targetIdentity");
            var preflightSnapshot = OptionalPreflightSnapshot(root, "preflightSnapshot");
            var serviceHash = RequiredString(root, "serviceProjectionSha256");
            var helperHash = RequiredString(root, "helperProjectionSha256");
            var priorServiceHash = OptionalString(root, "priorServiceProjectionSha256");
            var priorHelperHash = OptionalString(root, "priorHelperProjectionSha256");
            var preflightHash = OptionalString(root, "preflightSha256");

            byte[] payload;
            try
            {
                payload = Convert.FromBase64String(payloadText);
            }
            catch (FormatException)
            {
                throw InvalidRecord();
            }

            if (payload.Length == 0 || payload.Length > PolicyGenerationJournalCodec.MaximumPayloadBytes ||
                Convert.ToBase64String(payload) != payloadText)
                throw InvalidRecord();

            var record = new PolicyGenerationJournalV2Record(
                kind, purpose, sequence, previousHash, correlationId, effective, highWater, prior, target,
                referencedKind, referencedSequence, referencedHash, relatedPendingSequence, relatedPendingHash,
                relatedActiveSequence, relatedActiveHash, payload, sourceIdentity, targetIdentity, preflightSnapshot,
                serviceHash, helperHash,
                priorServiceHash, priorHelperHash, preflightHash);
            if (format != PolicyGenerationJournalV2Record.CurrentFormatVersion ||
                !string.Equals(record.CanonicalPolicyPayloadSha256, payloadHash, StringComparison.Ordinal))
                throw InvalidRecord();
            PolicyGenerationJournalV2Validator.ValidateRecordShape(record);

            if (!frame.SequenceEqual(Encode(record)))
                throw InvalidRecord();
            return record;
        }
    }

    public static PolicyGenerationJournalV2Chain DecodeChain(IReadOnlyList<byte[]> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        var records = new List<PolicyGenerationJournalV2Record>();
        var hashes = new List<string>();
        var totalBytes = 0;
        foreach (var frame in frames)
        {
            if (frame is null || frame.Length > MaximumJournalBytes - totalBytes)
                throw InvalidRecord();
            totalBytes += frame.Length;
            records.Add(Decode(frame));
            hashes.Add(Convert.ToHexString(SHA256.HashData(frame)));
        }

        return PolicyGenerationJournalV2Validator.Validate(records.AsReadOnly(), hashes.AsReadOnly());
    }

    /// <summary>Reads one homogeneous format. V1 is returned as read-only data and never selects an active policy.</summary>
    public static PolicyGenerationJournalReadResult DecodeVersionedChain(IReadOnlyList<byte[]> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0)
            return new(PolicyGenerationJournalV2Record.CurrentFormatVersion, false, null, DecodeChain([]));

        int? chainVersion = null;
        foreach (var frame in frames)
        {
            if (frame is null)
                throw InvalidRecord();
            var version = ReadFormatVersion(frame);
            if (version is not (1 or PolicyGenerationJournalV2Record.CurrentFormatVersion) ||
                chainVersion is not null && chainVersion.Value != version)
                throw InvalidRecord();
            chainVersion = version;
        }

        if (chainVersion == 1)
            return new(1, true, PolicyGenerationJournalCodec.DecodeChain(frames), null);
        return new(PolicyGenerationJournalV2Record.CurrentFormatVersion, false, null, DecodeChain(frames));
    }

    internal static ReadOnlySpan<byte> ReadBody(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < HeaderLength + ChecksumLength || frame.Length > MaximumJournalBytes)
            throw InvalidRecord();

        var bodyLength = BinaryPrimitives.ReadUInt32LittleEndian(frame[..HeaderLength]);
        if (bodyLength == 0 || bodyLength > MaximumJournalBytes - HeaderLength - ChecksumLength ||
            frame.Length != HeaderLength + bodyLength + ChecksumLength)
            throw InvalidRecord();

        var body = frame.Slice(HeaderLength, checked((int)bodyLength));
        Span<byte> expectedChecksum = stackalloc byte[ChecksumLength];
        SHA256.HashData(body, expectedChecksum);
        if (!CryptographicOperations.FixedTimeEquals(expectedChecksum, frame[^ChecksumLength..]))
            throw InvalidRecord();
        return body;
    }

    private static byte[] EncodeBody(PolicyGenerationJournalV2Record record)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("formatVersion", record.FormatVersion);
            writer.WriteString("recordKind", PolicyGenerationJournalV2Validator.KindName(record.RecordKind));
            writer.WriteString("recordPurpose", PolicyGenerationJournalV2Validator.PurposeName(record.RecordPurpose));
            writer.WriteNumber("journalSequence", record.JournalSequence);
            writer.WriteString("previousRecordSha256", record.PreviousRecordSha256);
            writer.WriteString("correlationId", record.CorrelationId.ToString("N"));
            WriteNullableNumber(writer, "effectivePolicyGeneration", record.EffectivePolicyGeneration);
            writer.WriteNumber("policyGenerationHighWater", record.PolicyGenerationHighWater);
            WriteNullableNumber(writer, "priorPolicyGeneration", record.PriorPolicyGeneration);
            WriteNullableNumber(writer, "targetPolicyGeneration", record.TargetPolicyGeneration);
            if (record.ReferencedRecordKind is { } referencedKind)
                writer.WriteString("referencedRecordKind", PolicyGenerationJournalV2Validator.KindName(referencedKind));
            else
                writer.WriteNull("referencedRecordKind");
            WriteNullableNumber(writer, "referencedJournalSequence", record.ReferencedJournalSequence);
            WriteNullableString(writer, "referencedRecordSha256", record.ReferencedRecordSha256);
            WriteNullableNumber(writer, "relatedPendingJournalSequence", record.RelatedPendingJournalSequence);
            WriteNullableString(writer, "relatedPendingRecordSha256", record.RelatedPendingRecordSha256);
            WriteNullableNumber(writer, "relatedActiveJournalSequence", record.RelatedActiveJournalSequence);
            WriteNullableString(writer, "relatedActiveRecordSha256", record.RelatedActiveRecordSha256);
            writer.WriteBase64String("canonicalPolicyPayload", record.CanonicalPolicyPayload.AsSpan());
            writer.WriteString("canonicalPolicyPayloadSha256", record.CanonicalPolicyPayloadSha256);
            WriteIdentity(writer, "sourceIdentity", record.SourceIdentity);
            WriteIdentity(writer, "targetIdentity", record.TargetIdentity);
            if (record.PreflightSnapshot is null)
                writer.WriteNull("preflightSnapshot");
            else
                writer.WriteBase64String("preflightSnapshot", PolicyGenerationJournalV2PreflightCodec.Encode(record.PreflightSnapshot));
            writer.WriteString("serviceProjectionSha256", record.ServiceProjectionSha256);
            writer.WriteString("helperProjectionSha256", record.HelperProjectionSha256);
            WriteNullableString(writer, "priorServiceProjectionSha256", record.PriorServiceProjectionSha256);
            WriteNullableString(writer, "priorHelperProjectionSha256", record.PriorHelperProjectionSha256);
            WriteNullableString(writer, "preflightSha256", record.PreflightSha256);
            writer.WriteEndObject();
        }
        var body = stream.ToArray();
        if (body.Length > MaximumJournalBytes - HeaderLength - ChecksumLength)
            throw InvalidRecord();
        return body;
    }

    private static int ReadFormatVersion(ReadOnlySpan<byte> frame)
    {
        var body = ReadBody(frame);
        try
        {
            _ = StrictUtf8.GetString(body);
            using var document = JsonDocument.Parse(body.ToArray(), new JsonDocumentOptions { MaxDepth = 2 });
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("formatVersion", out var value) ||
                value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var version))
                throw InvalidRecord();
            return version;
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException)
        {
            throw InvalidRecord();
        }
    }

    private static int RequiredInt32(JsonElement root, string name)
    {
        var value = root.GetProperty(name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var parsed) ? parsed : throw InvalidRecord();
    }

    private static ulong RequiredUInt64(JsonElement root, string name)
    {
        var value = root.GetProperty(name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out var parsed) ? parsed : throw InvalidRecord();
    }

    private static ulong? OptionalUInt64(JsonElement root, string name)
    {
        var value = root.GetProperty(name);
        if (value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out var parsed) ? parsed : throw InvalidRecord();
    }

    private static string RequiredString(JsonElement root, string name)
    {
        var value = root.GetProperty(name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? throw InvalidRecord() : throw InvalidRecord();
    }

    private static string? OptionalString(JsonElement root, string name)
    {
        var value = root.GetProperty(name);
        if (value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? throw InvalidRecord() : throw InvalidRecord();
    }

    private static InstallerBinaryIdentity? OptionalIdentity(JsonElement root, string name)
    {
        var value = root.GetProperty(name);
        if (value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.Object)
            throw InvalidRecord();
        var properties = value.EnumerateObject().ToArray();
        if (properties.Length != 3 ||
            !properties.Select(static property => property.Name).SequenceEqual(
                ["productCode", "serviceBinarySha256", "helperBinarySha256"], StringComparer.Ordinal))
            throw InvalidRecord();
        var productCodeText = RequiredString(value, "productCode");
        if (!Guid.TryParseExact(productCodeText, "D", out var productCode) ||
            productCode == Guid.Empty || productCode.ToString("D").ToUpperInvariant() != productCodeText)
            throw InvalidRecord();
        var serviceHash = RequiredString(value, "serviceBinarySha256");
        var helperHash = RequiredString(value, "helperBinarySha256");
        if (!PolicyGenerationJournalV2PreflightCodec.ValidIdentity(new(productCode, serviceHash, helperHash)))
            throw InvalidRecord();
        return new(productCode, serviceHash, helperHash);
    }

    private static InstallerPreflightSnapshot? OptionalPreflightSnapshot(JsonElement root, string name)
    {
        var value = root.GetProperty(name);
        if (value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.String)
            throw InvalidRecord();
        byte[] bytes;
        var text = value.GetString() ?? throw InvalidRecord();
        try { bytes = Convert.FromBase64String(text); }
        catch (FormatException) { throw InvalidRecord(); }
        if (Convert.ToBase64String(bytes) != text)
            throw InvalidRecord();
        return PolicyGenerationJournalV2PreflightCodec.Decode(bytes);
    }

    private static void WriteIdentity(Utf8JsonWriter writer, string name, InstallerBinaryIdentity? identity)
    {
        if (identity is null)
        {
            writer.WriteNull(name);
            return;
        }
        if (!PolicyGenerationJournalV2PreflightCodec.ValidIdentity(identity))
            throw InvalidRecord();
        writer.WriteStartObject(name);
        writer.WriteString("productCode", identity.ProductCode.ToString("D").ToUpperInvariant());
        writer.WriteString("serviceBinarySha256", identity.ServiceBinarySha256);
        writer.WriteString("helperBinarySha256", identity.HelperBinarySha256);
        writer.WriteEndObject();
    }

    private static void WriteNullableNumber(Utf8JsonWriter writer, string name, ulong? value)
    {
        if (value is { } number)
            writer.WriteNumber(name, number);
        else
            writer.WriteNull(name);
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null)
            writer.WriteNull(name);
        else
            writer.WriteString(name, value);
    }

    private static InvalidDataException InvalidRecord() => new("policy_generation_record_invalid");
}
