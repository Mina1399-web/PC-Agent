using System.Buffers.Binary;
using System.Security.Cryptography;
using HostAgent.Infrastructure.Security;

namespace HostAgent.Infrastructure.Administration;

/// <summary>Canonical, domain-separated encoding for typed installer preflight evidence.</summary>
public static class PolicyGenerationJournalV2PreflightCodec
{
    private static readonly byte[] Domain = "HostAgent.PolicyInstallerPreflight\0"u8.ToArray();

    public static byte[] Encode(InstallerPreflightSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Validate(snapshot);
        using var stream = new MemoryStream();
        stream.Write(Domain);
        stream.WriteByte(snapshot.SchemaVersion);
        WriteGuid(stream, snapshot.CorrelationId);
        stream.WriteByte(PurposeCode(snapshot.Purpose));
        WriteInt64(stream, snapshot.CapturedAtUtc.UtcDateTime.Ticks);
        WriteOptionalIdentity(stream, snapshot.SourceIdentity);
        WriteIdentity(stream, snapshot.TargetIdentity);
        WriteOptionalUInt64(stream, snapshot.TargetPolicyGeneration);
        stream.WriteByte((byte)snapshot.PriorJournalState);
        WriteOptionalUInt64(stream, snapshot.PriorJournalSequence);
        WriteOptionalHash(stream, snapshot.PriorJournalTailSha256);
        WriteOptionalUInt64(stream, snapshot.PriorEffectivePolicyGeneration);
        WriteUInt64(stream, snapshot.PriorPolicyGenerationHighWater);
        WriteOptionalUInt64(stream, snapshot.PriorActiveJournalSequence);
        WriteOptionalHash(stream, snapshot.PriorActiveRecordSha256);
        stream.WriteByte((byte)snapshot.Projections.State);
        if (snapshot.Projections.State == InstallerProjectionPairState.BothPresentValidated)
        {
            WriteProjection(stream, snapshot.Projections.Service!);
            WriteProjection(stream, snapshot.Projections.Helper!);
        }
        return stream.ToArray();
    }

    public static string ComputeSha256(InstallerPreflightSnapshot snapshot) =>
        Convert.ToHexString(SHA256.HashData(Encode(snapshot)));

    internal static InstallerPreflightSnapshot Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 128 or > PolicyGenerationJournalV2Codec.MaximumJournalBytes)
            throw InvalidSnapshot();
        var reader = new SnapshotReader(bytes);
        if (!reader.ReadBytes(Domain.Length).SequenceEqual(Domain))
            throw InvalidSnapshot();
        var version = reader.ReadByte();
        var correlation = reader.ReadGuid();
        var purpose = ReadPurpose(reader.ReadByte());
        var capturedAtTicks = reader.ReadInt64();
        if (capturedAtTicks < DateTime.MinValue.Ticks || capturedAtTicks > DateTime.MaxValue.Ticks)
            throw InvalidSnapshot();
        var source = reader.ReadOptionalIdentity();
        var target = reader.ReadIdentity();
        var targetGeneration = reader.ReadOptionalUInt64();
        var priorState = ReadPriorState(reader.ReadByte());
        var priorSequence = reader.ReadOptionalUInt64();
        var priorTail = reader.ReadOptionalHash();
        var priorEffective = reader.ReadOptionalUInt64();
        var highWater = reader.ReadUInt64();
        var priorActiveSequence = reader.ReadOptionalUInt64();
        var priorActiveHash = reader.ReadOptionalHash();
        var projectionState = ReadProjectionState(reader.ReadByte());
        InstallerParsedProjection? service = null;
        InstallerParsedProjection? helper = null;
        if (projectionState == InstallerProjectionPairState.BothPresentValidated)
        {
            service = reader.ReadProjection();
            helper = reader.ReadProjection();
        }
        if (!reader.AtEnd)
            throw InvalidSnapshot();

        var snapshot = new InstallerPreflightSnapshot(version, correlation, purpose,
            new DateTimeOffset(capturedAtTicks, TimeSpan.Zero), source, target, targetGeneration,
            priorState, priorSequence, priorTail, priorEffective, highWater,
            priorActiveSequence, priorActiveHash,
            InstallerProjectionPairSnapshot.Decode(projectionState, service, helper));
        Validate(snapshot);
        if (!bytes.SequenceEqual(Encode(snapshot)))
            throw InvalidSnapshot();
        return snapshot;
    }

    internal static void Validate(InstallerPreflightSnapshot snapshot)
    {
        if (snapshot.SchemaVersion != InstallerPreflightSnapshot.CurrentSchemaVersion ||
            snapshot.CorrelationId == Guid.Empty || snapshot.CapturedAtUtc.Offset != TimeSpan.Zero ||
            snapshot.TargetIdentity is null ||
            snapshot.PriorEffectivePolicyGeneration == 0 ||
            snapshot.PriorEffectivePolicyGeneration is { } effective && effective > snapshot.PriorPolicyGenerationHighWater ||
            !ValidIdentity(snapshot.TargetIdentity) ||
            snapshot.SourceIdentity is not null && !ValidIdentity(snapshot.SourceIdentity) ||
            snapshot.PriorJournalState is not (InstallerPriorJournalState.Absent or InstallerPriorJournalState.VerifiedV1ReadOnly or InstallerPriorJournalState.VerifiedV2) ||
            snapshot.Purpose is not (PolicyGenerationJournalV2RecordPurpose.Upgrade or PolicyGenerationJournalV2RecordPurpose.LegacyMigration or PolicyGenerationJournalV2RecordPurpose.FreshInstall))
            throw InvalidSnapshot();

        switch (snapshot.PriorJournalState)
        {
            case InstallerPriorJournalState.Absent:
                if (snapshot.PriorJournalSequence is not null || snapshot.PriorJournalTailSha256 is not null ||
                    snapshot.PriorEffectivePolicyGeneration is not null || snapshot.PriorPolicyGenerationHighWater != 0 ||
                    snapshot.PriorActiveJournalSequence is not null || snapshot.PriorActiveRecordSha256 is not null)
                    throw InvalidSnapshot();
                break;
            case InstallerPriorJournalState.VerifiedV1ReadOnly:
                if (snapshot.PriorJournalSequence is not > 0 || !PolicyGenerationJournalV2Validator.IsSha256(snapshot.PriorJournalTailSha256) ||
                    snapshot.PriorEffectivePolicyGeneration is not null || snapshot.PriorPolicyGenerationHighWater != 0 ||
                    snapshot.PriorActiveJournalSequence is not null || snapshot.PriorActiveRecordSha256 is not null)
                    throw InvalidSnapshot();
                break;
            case InstallerPriorJournalState.VerifiedV2:
                if (snapshot.PriorJournalSequence is not > 0 || !PolicyGenerationJournalV2Validator.IsSha256(snapshot.PriorJournalTailSha256) ||
                    snapshot.PriorPolicyGenerationHighWater == 0 ||
                    snapshot.PriorEffectivePolicyGeneration is null != (snapshot.PriorActiveJournalSequence is null) ||
                    snapshot.PriorActiveJournalSequence is null != (snapshot.PriorActiveRecordSha256 is null) ||
                    snapshot.PriorActiveJournalSequence is { } activeSequence && activeSequence == 0 ||
                    snapshot.PriorActiveJournalSequence is { } activeJournalSequence &&
                        snapshot.PriorJournalSequence is { } priorSequence && activeJournalSequence > priorSequence ||
                    snapshot.PriorActiveRecordSha256 is { } activeHash && !PolicyGenerationJournalV2Validator.IsSha256(activeHash))
                    throw InvalidSnapshot();
                break;
        }

        if (snapshot.PriorJournalSequence is null != (snapshot.PriorJournalTailSha256 is null) ||
            snapshot.PriorJournalTailSha256 is { } tailHash && !PolicyGenerationJournalV2Validator.IsSha256(tailHash) ||
            snapshot.PriorActiveJournalSequence is null != (snapshot.PriorActiveRecordSha256 is null) ||
            snapshot.PriorActiveRecordSha256 is { } activeRecordHash && !PolicyGenerationJournalV2Validator.IsSha256(activeRecordHash))
            throw InvalidSnapshot();

        switch (snapshot.Purpose)
        {
            case PolicyGenerationJournalV2RecordPurpose.Upgrade:
                if (snapshot.SourceIdentity is null || snapshot.TargetPolicyGeneration is not null ||
                    snapshot.PriorJournalState != InstallerPriorJournalState.VerifiedV2 ||
                    snapshot.PriorEffectivePolicyGeneration is null || snapshot.Projections.State != InstallerProjectionPairState.BothPresentValidated)
                    throw InvalidSnapshot();
                break;
            case PolicyGenerationJournalV2RecordPurpose.LegacyMigration:
                if (snapshot.SourceIdentity is null || snapshot.TargetPolicyGeneration is not > 0 ||
                    snapshot.TargetPolicyGeneration is { } migrationTarget && migrationTarget <= snapshot.PriorPolicyGenerationHighWater ||
                    snapshot.PriorJournalState != InstallerPriorJournalState.Absent || snapshot.Projections.State != InstallerProjectionPairState.BothPresentValidated)
                    throw InvalidSnapshot();
                break;
            case PolicyGenerationJournalV2RecordPurpose.FreshInstall:
                if (snapshot.SourceIdentity is not null || snapshot.TargetPolicyGeneration is not > 0 ||
                    snapshot.PriorEffectivePolicyGeneration is not null || snapshot.Projections.State != InstallerProjectionPairState.BothAbsent ||
                    snapshot.TargetPolicyGeneration is { } freshTarget && freshTarget <= snapshot.PriorPolicyGenerationHighWater ||
                    snapshot.PriorJournalState is not (InstallerPriorJournalState.Absent or InstallerPriorJournalState.VerifiedV2) ||
                    snapshot.PriorActiveJournalSequence is not null || snapshot.PriorActiveRecordSha256 is not null)
                    throw InvalidSnapshot();
                break;
        }

        switch (snapshot.Projections.State)
        {
            case InstallerProjectionPairState.BothAbsent:
                if (snapshot.Projections.Service is not null || snapshot.Projections.Helper is not null)
                    throw InvalidSnapshot();
                break;
            case InstallerProjectionPairState.BothPresentValidated:
                if (snapshot.Projections.Service is not { } service || snapshot.Projections.Helper is not { } helper ||
                    !ValidProjection(service) || !ValidProjection(helper) ||
                    service.SchemaVersion != helper.SchemaVersion ||
                    service.SourceIdentity != helper.SourceIdentity || service.SourceIdentity != snapshot.SourceIdentity ||
                    service.PolicyGeneration != helper.PolicyGeneration ||
                    service.CanonicalPolicyPayloadSha256 != helper.CanonicalPolicyPayloadSha256 ||
                    service.Mode != helper.Mode || service.ReadOnly != helper.ReadOnly || service.KillSwitch != helper.KillSwitch)
                    throw InvalidSnapshot();
                if (snapshot.Purpose == PolicyGenerationJournalV2RecordPurpose.LegacyMigration && service.PolicyGeneration is not null ||
                    snapshot.Purpose == PolicyGenerationJournalV2RecordPurpose.Upgrade &&
                    service.PolicyGeneration != snapshot.PriorEffectivePolicyGeneration)
                    throw InvalidSnapshot();
                break;
            default:
                throw InvalidSnapshot();
        }
    }

    private static bool ValidProjection(InstallerParsedProjection projection) =>
        projection.SchemaVersion == 1 && ValidIdentity(projection.SourceIdentity) &&
        (projection.PolicyGeneration is null or > 0) &&
        PolicyGenerationJournalV2Validator.IsSha256(projection.CanonicalPolicyPayloadSha256) &&
        Enum.IsDefined(projection.Mode) && PolicyGenerationJournalV2Validator.IsSha256(projection.RawFileSha256);

    internal static bool ValidIdentity(InstallerBinaryIdentity identity) =>
        identity.ProductCode != Guid.Empty &&
        PolicyGenerationJournalV2Validator.IsSha256(identity.ServiceBinarySha256) &&
        PolicyGenerationJournalV2Validator.IsSha256(identity.HelperBinarySha256);

    private static byte PurposeCode(PolicyGenerationJournalV2RecordPurpose purpose) => purpose switch
    {
        PolicyGenerationJournalV2RecordPurpose.Upgrade => 2,
        PolicyGenerationJournalV2RecordPurpose.LegacyMigration => 3,
        PolicyGenerationJournalV2RecordPurpose.FreshInstall => 4,
        _ => throw InvalidSnapshot()
    };

    private static PolicyGenerationJournalV2RecordPurpose ReadPurpose(byte value) => value switch
    {
        2 => PolicyGenerationJournalV2RecordPurpose.Upgrade,
        3 => PolicyGenerationJournalV2RecordPurpose.LegacyMigration,
        4 => PolicyGenerationJournalV2RecordPurpose.FreshInstall,
        _ => throw InvalidSnapshot()
    };

    private static InstallerPriorJournalState ReadPriorState(byte value) => value switch
    {
        0 => InstallerPriorJournalState.Absent,
        1 => InstallerPriorJournalState.VerifiedV1ReadOnly,
        2 => InstallerPriorJournalState.VerifiedV2,
        _ => throw InvalidSnapshot()
    };

    private static InstallerProjectionPairState ReadProjectionState(byte value) => value switch
    {
        0 => InstallerProjectionPairState.BothAbsent,
        1 => InstallerProjectionPairState.BothPresentValidated,
        _ => throw InvalidSnapshot()
    };

    private static void WriteProjection(Stream stream, InstallerParsedProjection projection)
    {
        stream.WriteByte(projection.SchemaVersion);
        WriteIdentity(stream, projection.SourceIdentity);
        WriteOptionalUInt64(stream, projection.PolicyGeneration);
        WriteHash(stream, projection.CanonicalPolicyPayloadSha256);
        stream.WriteByte(projection.Mode switch
        {
            OperatingMode.Shadow => 0,
            OperatingMode.Confirmation => 1,
            _ => throw InvalidSnapshot()
        });
        stream.WriteByte(projection.ReadOnly ? (byte)1 : (byte)0);
        stream.WriteByte(projection.KillSwitch ? (byte)1 : (byte)0);
        WriteHash(stream, projection.RawFileSha256);
    }

    private static void WriteIdentity(Stream stream, InstallerBinaryIdentity identity)
    {
        if (!ValidIdentity(identity)) throw InvalidSnapshot();
        WriteGuid(stream, identity.ProductCode);
        WriteHash(stream, identity.ServiceBinarySha256);
        WriteHash(stream, identity.HelperBinarySha256);
    }

    private static void WriteOptionalIdentity(Stream stream, InstallerBinaryIdentity? identity)
    {
        stream.WriteByte(identity is null ? (byte)0 : (byte)1);
        if (identity is not null) WriteIdentity(stream, identity);
    }

    private static void WriteGuid(Stream stream, Guid value) => stream.Write(Convert.FromHexString(value.ToString("N")));
    private static void WriteHash(Stream stream, string value) => stream.Write(Convert.FromHexString(value));

    private static void WriteOptionalHash(Stream stream, string? value)
    {
        stream.WriteByte(value is null ? (byte)0 : (byte)1);
        if (value is not null) WriteHash(stream, value);
    }

    private static void WriteOptionalUInt64(Stream stream, ulong? value)
    {
        stream.WriteByte(value is null ? (byte)0 : (byte)1);
        if (value is { } number) WriteUInt64(stream, number);
    }

    private static void WriteUInt64(Stream stream, ulong value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteInt64(Stream stream, long value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static InvalidDataException InvalidSnapshot() => new("policy_generation_preflight_invalid");

    private ref struct SnapshotReader
    {
        private readonly ReadOnlySpan<byte> _bytes;
        private int _offset;

        public SnapshotReader(ReadOnlySpan<byte> bytes) { _bytes = bytes; _offset = 0; }
        public bool AtEnd => _offset == _bytes.Length;

        public byte ReadByte() => ReadBytes(1)[0];

        public Guid ReadGuid() => new(ReadBytes(16), bigEndian: true);

        public ReadOnlySpan<byte> ReadBytes(int count)
        {
            if (count < 0 || count > _bytes.Length - _offset) throw InvalidSnapshot();
            var value = _bytes.Slice(_offset, count);
            _offset += count;
            return value;
        }

        public ulong ReadUInt64() => BinaryPrimitives.ReadUInt64BigEndian(ReadBytes(sizeof(ulong)));
        public long ReadInt64() => BinaryPrimitives.ReadInt64BigEndian(ReadBytes(sizeof(long)));

        public ulong? ReadOptionalUInt64() => ReadOptionalMarker() switch
        {
            0 => null,
            1 => ReadUInt64(),
            _ => throw InvalidSnapshot()
        };

        public string? ReadOptionalHash() => ReadOptionalMarker() switch
        {
            0 => null,
            1 => Convert.ToHexString(ReadBytes(32)),
            _ => throw InvalidSnapshot()
        };

        public InstallerBinaryIdentity? ReadOptionalIdentity() => ReadOptionalMarker() switch
        {
            0 => null,
            1 => ReadIdentity(),
            _ => throw InvalidSnapshot()
        };

        public InstallerBinaryIdentity ReadIdentity() => new(
            new Guid(ReadBytes(16), bigEndian: true), Convert.ToHexString(ReadBytes(32)), Convert.ToHexString(ReadBytes(32)));

        public InstallerParsedProjection ReadProjection()
        {
            var version = ReadByte();
            var identity = ReadIdentity();
            var generation = ReadOptionalUInt64();
            var payloadHash = Convert.ToHexString(ReadBytes(32));
            var mode = ReadByte() switch
            {
                0 => OperatingMode.Shadow,
                1 => OperatingMode.Confirmation,
                _ => throw InvalidSnapshot()
            };
            var readOnly = ReadBoolean();
            var killSwitch = ReadBoolean();
            var rawHash = Convert.ToHexString(ReadBytes(32));
            return new(version, identity, generation, payloadHash, mode, readOnly, killSwitch, rawHash);
        }

        private byte ReadOptionalMarker()
        {
            var marker = ReadByte();
            if (marker is not (0 or 1)) throw InvalidSnapshot();
            return marker;
        }

        private bool ReadBoolean() => ReadByte() switch
        {
            0 => false,
            1 => true,
            _ => throw InvalidSnapshot()
        };
    }
}
