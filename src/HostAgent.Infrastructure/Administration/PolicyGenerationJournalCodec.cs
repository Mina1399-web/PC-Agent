using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HostAgent.Infrastructure.Administration;

public enum PolicyGenerationRecordType
{
    PendingInstaller,
    Active,
    InstallerRollback
}

/// <summary>A bounded, in-memory model for a policy generation journal record.</summary>
public sealed class PolicyGenerationJournalRecord
{
    public PolicyGenerationJournalRecord(
        int formatVersion,
        ulong generation,
        string previousRecordSha256,
        PolicyGenerationRecordType recordType,
        Guid requestId,
        ReadOnlyMemory<byte> canonicalPolicyPayload)
    {
        if (canonicalPolicyPayload.Length == 0 || canonicalPolicyPayload.Length > PolicyGenerationJournalCodec.MaximumPayloadBytes)
            throw new InvalidDataException("policy_generation_record_invalid");

        FormatVersion = formatVersion;
        Generation = generation;
        PreviousRecordSha256 = previousRecordSha256;
        RecordType = recordType;
        RequestId = requestId;
        CanonicalPolicyPayload = canonicalPolicyPayload.ToArray().ToImmutableArray();
    }

    public int FormatVersion { get; }
    public ulong Generation { get; }
    public string PreviousRecordSha256 { get; }
    public PolicyGenerationRecordType RecordType { get; }
    public Guid RequestId { get; }
    public ImmutableArray<byte> CanonicalPolicyPayload { get; }
}

public sealed record PolicyGenerationJournalChain(
    IReadOnlyList<PolicyGenerationJournalRecord> Records,
    string? FinalRecordSha256);

/// <summary>
/// Deterministic bounded codec for synthetic/in-memory policy-generation records.
/// It performs no file access and is not a journal writer or policy state machine.
/// </summary>
public static class PolicyGenerationJournalCodec
{
    public const int MaximumJournalBytes = 16 * 1024 * 1024;
    public const int ChecksumLength = 32;
    private const int HeaderLength = sizeof(uint);
    // Reserve room for the envelope and Base64 expansion so the encoded frame stays bounded.
    internal const int MaximumPayloadBytes = ((MaximumJournalBytes - HeaderLength - ChecksumLength - 512) * 3) / 4;
    private const int CurrentFormatVersion = 1;
    private static readonly string ZeroHash = new('0', 64);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static byte[] Encode(PolicyGenerationJournalRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        ValidateRecord(record);

        using var bodyStream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bodyStream, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("formatVersion", record.FormatVersion);
            writer.WriteNumber("generation", record.Generation);
            writer.WriteString("previousRecordSha256", record.PreviousRecordSha256);
            writer.WriteString("recordType", GetRecordTypeName(record.RecordType));
            writer.WriteString("requestId", record.RequestId.ToString("N"));
            writer.WriteBase64String("canonicalPolicyPayload", record.CanonicalPolicyPayload.AsSpan());
            writer.WriteEndObject();
        }

        var body = bodyStream.ToArray();
        var frameLength = checked(HeaderLength + body.Length + ChecksumLength);
        if (frameLength > MaximumJournalBytes)
            throw InvalidRecord();

        var frame = new byte[frameLength];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, HeaderLength), checked((uint)body.Length));
        body.CopyTo(frame.AsSpan(HeaderLength));
        SHA256.HashData(body).CopyTo(frame.AsSpan(HeaderLength + body.Length));
        return frame;
    }

    public static PolicyGenerationJournalRecord Decode(ReadOnlySpan<byte> frame)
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

        JsonDocument document;
        try
        {
            _ = StrictUtf8.GetString(body);
            document = JsonDocument.Parse(body.ToArray(), new JsonDocumentOptions { MaxDepth = 2, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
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
            string[] expectedNames = ["formatVersion", "generation", "previousRecordSha256", "recordType", "requestId", "canonicalPolicyPayload"];
            if (properties.Length != expectedNames.Length ||
                !properties.Select(static property => property.Name).SequenceEqual(expectedNames, StringComparer.Ordinal))
                throw InvalidRecord();

            var formatElement = root.GetProperty("formatVersion");
            var generationElement = root.GetProperty("generation");
            var previousHashElement = root.GetProperty("previousRecordSha256");
            var typeElement = root.GetProperty("recordType");
            var requestElement = root.GetProperty("requestId");
            var payloadElement = root.GetProperty("canonicalPolicyPayload");
            if (formatElement.ValueKind != JsonValueKind.Number || !formatElement.TryGetInt32(out var formatVersion) ||
                generationElement.ValueKind != JsonValueKind.Number || !generationElement.TryGetUInt64(out var generation))
                throw InvalidRecord();

            var previousHash = previousHashElement.ValueKind == JsonValueKind.String ? previousHashElement.GetString() : null;
            var typeName = typeElement.ValueKind == JsonValueKind.String ? typeElement.GetString() : null;
            var requestText = requestElement.ValueKind == JsonValueKind.String ? requestElement.GetString() : null;
            var payloadText = payloadElement.ValueKind == JsonValueKind.String ? payloadElement.GetString() : null;
            if (previousHash is null || typeName is null || requestText is null || payloadText is null)
                throw InvalidRecord();

            if (!Guid.TryParseExact(requestText, "N", out var requestId) || requestId == Guid.Empty || requestId.ToString("N") != requestText)
                throw InvalidRecord();

            byte[] payload;
            try
            {
                payload = Convert.FromBase64String(payloadText);
            }
            catch (FormatException)
            {
                throw InvalidRecord();
            }

            if (payload.Length > MaximumPayloadBytes || Convert.ToBase64String(payload) != payloadText)
                throw InvalidRecord();

            var record = new PolicyGenerationJournalRecord(
                formatVersion,
                generation,
                previousHash,
                ParseRecordType(typeName),
                requestId,
                payload);
            ValidateRecord(record);

            // Reject semantically equivalent but noncanonical JSON encodings.
            var canonical = Encode(record);
            if (!frame.SequenceEqual(canonical))
                throw InvalidRecord();

            return record;
        }
    }

    public static PolicyGenerationJournalChain DecodeChain(IReadOnlyList<byte[]> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        return DecodeFrames(frames);
    }

    internal static PolicyGenerationJournalChain DecodeFrames(IEnumerable<byte[]> frames)
    {
        var totalBytes = 0;
        // Do not allocate based on the caller's Count before the encoded-byte limit is checked.
        var records = new List<PolicyGenerationJournalRecord>();
        var previousHash = ZeroHash;
        ulong? previousGeneration = null;

        foreach (var frame in frames)
        {
            if (frame is null)
                throw InvalidRecord();
            if (frame.Length > MaximumJournalBytes - totalBytes)
                throw InvalidRecord();
            totalBytes += frame.Length;

            var record = Decode(frame);
            if ((previousGeneration is null && record.Generation == 0) ||
                (previousGeneration is not null && record.Generation <= previousGeneration.Value) ||
                !string.Equals(record.PreviousRecordSha256, previousHash, StringComparison.Ordinal))
                throw InvalidRecord();

            records.Add(record);
            previousHash = Convert.ToHexString(SHA256.HashData(frame));
            previousGeneration = record.Generation;
        }

        return new PolicyGenerationJournalChain(records.AsReadOnly(), records.Count == 0 ? null : previousHash);
    }

    private static void ValidateRecord(PolicyGenerationJournalRecord record)
    {
        if (record.FormatVersion != CurrentFormatVersion || record.Generation == 0 || record.RequestId == Guid.Empty ||
            record.CanonicalPolicyPayload.IsDefaultOrEmpty || record.CanonicalPolicyPayload.Length > MaximumPayloadBytes ||
            record.PreviousRecordSha256 is null || record.PreviousRecordSha256.Length != 64 ||
            record.PreviousRecordSha256.Any(static value => !((value >= '0' && value <= '9') || (value >= 'A' && value <= 'F'))))
            throw InvalidRecord();
        _ = GetRecordTypeName(record.RecordType);
    }

    private static string GetRecordTypeName(PolicyGenerationRecordType type) => type switch
    {
        PolicyGenerationRecordType.PendingInstaller => "PendingInstaller",
        PolicyGenerationRecordType.Active => "Active",
        PolicyGenerationRecordType.InstallerRollback => "InstallerRollback",
        _ => throw InvalidRecord()
    };

    private static PolicyGenerationRecordType ParseRecordType(string? type) => type switch
    {
        "PendingInstaller" => PolicyGenerationRecordType.PendingInstaller,
        "Active" => PolicyGenerationRecordType.Active,
        "InstallerRollback" => PolicyGenerationRecordType.InstallerRollback,
        _ => throw InvalidRecord()
    };

    private static InvalidDataException InvalidRecord() => new("policy_generation_record_invalid");
}
