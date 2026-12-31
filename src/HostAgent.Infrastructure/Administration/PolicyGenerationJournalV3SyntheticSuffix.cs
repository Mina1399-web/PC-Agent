using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HostAgent.Infrastructure.Administration;

internal enum V3SyntheticKind { Prepare = 1, Active = 2 }
internal enum V3SyntheticOperation { KillSwitchEnable = 1, KillSwitchDisable = 2 }
internal enum V3SyntheticStatus { Rejected, Committed, Pending }

// Synthetic commitments only; a canonical SID string does not authenticate its sender.
internal sealed record V3SyntheticRecord(int FormatVersion, V3SyntheticKind Kind, ulong Sequence,
    string PreviousSha256, Guid Correlation, string InitiatorSid, V3SyntheticOperation Operation,
    ulong PriorEffective, ulong PriorHighWater, ulong TargetGeneration, string PayloadBase64,
    string PayloadSha256, string ServiceSha256, string HelperSha256);
internal sealed record V3SyntheticState(V3SyntheticStatus Status, ulong? EffectiveGeneration,
    ulong? HighWater, V3SyntheticRecord? PendingIntent)
{
    // Recorded evidence only: never current live authority.
    public V3SyntheticRecord? LastCommittedRecord { get; init; }
    public ulong? LastSequence { get; init; }
    public string? LastFrameSha256 { get; init; }
}

/// <summary>In-memory actor-binding proof, not a production journal reader or writer.
/// No token authentication, file readback, policy authorization, recovery or migration.</summary>
internal static class PolicyGenerationJournalV3SyntheticSuffix
{
    private const int Header = sizeof(uint);
    private const int Checksum = PolicyGenerationJournalV2Codec.ChecksumLength;
    private const int Limit = PolicyGenerationJournalV2Codec.MaximumJournalBytes;
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 2
    };

    internal static byte[] Encode(V3SyntheticRecord record)
    {
        ValidateRecord(record);
        var body = JsonSerializer.SerializeToUtf8Bytes(record, Options);
        if (body.Length > Limit - Header - Checksum) throw Invalid();
        var frame = new byte[Header + body.Length + Checksum];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)body.Length);
        body.CopyTo(frame.AsSpan(Header));
        SHA256.HashData(body).CopyTo(frame.AsSpan(Header + body.Length));
        return frame;
    }

    private static V3SyntheticRecord Decode(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < Header + Checksum + 1 || frame.Length > Limit) throw Invalid();
        var length = BinaryPrimitives.ReadUInt32LittleEndian(frame);
        if (length != frame.Length - Header - Checksum) throw Invalid();
        var body = frame.Slice(Header, (int)length);
        if (!SHA256.HashData(body).AsSpan().SequenceEqual(frame[(Header + (int)length)..])) throw Invalid();
        var record = JsonSerializer.Deserialize<V3SyntheticRecord>(body, Options) ?? throw Invalid();
        if (!frame.SequenceEqual(Encode(record))) throw Invalid();
        return record;
    }

    private static void ValidateRecord(V3SyntheticRecord record)
    {
        if (record is null || record.FormatVersion != 3 || !Enum.IsDefined(record.Kind) || !Enum.IsDefined(record.Operation) ||
            record.Sequence == 0 || record.Correlation == Guid.Empty || record.PriorEffective == 0 ||
            record.PriorHighWater < record.PriorEffective || record.PriorHighWater == ulong.MaxValue ||
            record.TargetGeneration != record.PriorHighWater + 1 || !Hex(record.PreviousSha256) ||
            !Hex(record.PayloadSha256) || !Hex(record.ServiceSha256) || !Hex(record.HelperSha256) ||
            string.IsNullOrEmpty(record.InitiatorSid) || record.InitiatorSid.Length > 184 ||
            new SecurityIdentifier(record.InitiatorSid).Value != record.InitiatorSid ||
            string.IsNullOrEmpty(record.PayloadBase64) || record.PayloadBase64.Length > Limit)
            throw Invalid();
        var payload = Convert.FromBase64String(record.PayloadBase64);
        if (payload.Length == 0 || payload.Length > PolicyGenerationJournalCodec.MaximumPayloadBytes ||
            Convert.ToBase64String(payload) != record.PayloadBase64 || Hash(payload) != record.PayloadSha256 ||
            !PolicyGenerationTransitionPlanner.TryReadKillSwitch(payload, out var switchValue) ||
            switchValue != (record.Operation == V3SyntheticOperation.KillSwitchEnable)) throw Invalid();
    }

    internal static V3SyntheticState Validate(IReadOnlyList<byte[]> v2Frames, byte[] anchor, IReadOnlyList<byte[]> suffix)
    {
        try
        {
            var bytes = 0;
            var prefix = Snapshot(v2Frames, ref bytes);
            var anchorCopy = Snapshot([anchor], ref bytes)[0];
            var records = Snapshot(suffix, ref bytes);
            if (!PolicyGenerationJournalV3AnchorCodec.ValidateAnchor(prefix, anchorCopy)) throw Invalid();
            var chain = PolicyGenerationJournalV2Codec.DecodeChain(prefix);
            var effective = chain.EffectivePolicyGeneration ?? throw Invalid();
            var highwater = chain.PolicyGenerationHighWater;
            var sequence = checked(chain.JournalSequence + 1);
            var previous = Hash(anchorCopy);
            var used = chain.Records.Select(r => r.CorrelationId).ToHashSet();
            V3SyntheticRecord? pending = null;
            V3SyntheticRecord? committed = null;
            var installedIdentity = chain.ActivePolicy?.InstalledIdentity ?? throw Invalid();
            var committedPayload = chain.ActivePolicy.CanonicalPolicyPayload.ToArray();
            foreach (var frame in records)
            {
                var record = Decode(frame);
                if (sequence == ulong.MaxValue || record.Sequence != sequence + 1 || record.PreviousSha256 != previous) throw Invalid();
                if (pending is null)
                {
                    if (record.Kind != V3SyntheticKind.Prepare || record.Sequence == ulong.MaxValue ||
                        !used.Add(record.Correlation) || record.PriorEffective != effective || record.PriorHighWater != highwater)
                        throw Invalid();
                    if (!PreservesUnrelatedPolicy(committedPayload, record, installedIdentity)) throw Invalid();
                    pending = record;
                    highwater = record.TargetGeneration;
                }
                else
                {
                    if (record.Kind != V3SyntheticKind.Active || record != (pending with
                        { Kind = V3SyntheticKind.Active, Sequence = record.Sequence, PreviousSha256 = record.PreviousSha256 }))
                        throw Invalid();
                    effective = record.TargetGeneration;
                    committed = record;
                    committedPayload = Convert.FromBase64String(record.PayloadBase64);
                    pending = null;
                }
                sequence = record.Sequence;
                previous = Hash(frame);
            }
            return pending is null ? new(V3SyntheticStatus.Committed, effective, highwater, null)
                { LastCommittedRecord = committed, LastSequence = sequence, LastFrameSha256 = previous }
                : new(V3SyntheticStatus.Pending, null, highwater, pending)
                { LastSequence = sequence, LastFrameSha256 = previous };
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or FormatException or
            OverflowException or JsonException or InvalidOperationException)
        {
            return new(V3SyntheticStatus.Rejected, null, null, null);
        }
    }

    // Strictly rederive canonical target from prior full typed payload, changing only
    // the paired switch. Raw projection digests remain commitments, not live readback.
    private static bool PreservesUnrelatedPolicy(byte[] before, V3SyntheticRecord next, InstallerBinaryIdentity identity)
    {
        if (!PolicyGenerationTransitionPlanner.TryReadKillSwitch(before, out var previous)) return false;
        var target = next.Operation == V3SyntheticOperation.KillSwitchEnable;
        if (previous == target) return false; // no-op is not a new policy generation
        using var document = JsonDocument.Parse(before, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("service", out var service) ||
            !root.TryGetProperty("helper", out var helper)) return false;
        var original = InstallerProjectionPairParser.Capture(System.Text.Encoding.UTF8.GetBytes(service.GetRawText()),
            System.Text.Encoding.UTF8.GetBytes(helper.GetRawText()), identity);
        if (!before.AsSpan().SequenceEqual(original.CanonicalPolicyPayload.AsSpan())) return false;
        var expected = InstallerProjectionPairParser.Capture(WithSwitch(service, target), WithSwitch(helper, target), identity);
        return expected.CanonicalPolicyPayload.AsSpan().SequenceEqual(Convert.FromBase64String(next.PayloadBase64));
    }

    private static byte[] WithSwitch(JsonElement projection, bool target)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in projection.EnumerateObject())
                if (property.NameEquals("killSwitch")) writer.WriteBoolean("killSwitch", target);
                else property.WriteTo(writer);
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    private static List<byte[]> Snapshot(IReadOnlyList<byte[]> source, ref int bytes)
    {
        ArgumentNullException.ThrowIfNull(source);
        var snapshot = new List<byte[]>();
        foreach (var frame in source)
        {
            if (frame is null || frame.Length < Header + Checksum + 1 || frame.Length > Limit - bytes) throw Invalid();
            snapshot.Add(frame.ToArray());
            bytes += frame.Length;
        }
        return snapshot;
    }

    private static bool Hex(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    internal static string Hash(ReadOnlySpan<byte> value) => Convert.ToHexString(SHA256.HashData(value));
    private static InvalidDataException Invalid() => new("policy_generation_v3_suffix_invalid");
}
