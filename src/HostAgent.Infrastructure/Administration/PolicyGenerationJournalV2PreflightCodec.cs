using System.Collections.Immutable;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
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
                    service.SourceIdentity != snapshot.SourceIdentity || helper.SourceIdentity != snapshot.SourceIdentity ||
                    snapshot.Projections.CanonicalPolicyPayload.IsDefaultOrEmpty ||
                    snapshot.Projections.CanonicalPolicyPayloadSha256 is not { } canonicalHash ||
                    !PolicyGenerationJournalV2Validator.IsSha256(canonicalHash))
                    throw InvalidSnapshot();
                var validatedPair = InstallerProjectionPairSnapshot.Decode(
                    InstallerProjectionPairState.BothPresentValidated, service, helper);
                if (!validatedPair.CanonicalPolicyPayload.AsSpan().SequenceEqual(snapshot.Projections.CanonicalPolicyPayload.AsSpan()) ||
                    validatedPair.CanonicalPolicyPayloadSha256 != canonicalHash)
                    throw InvalidSnapshot();
                break;
            default:
                throw InvalidSnapshot();
        }
    }

    private static bool ValidProjection(InstallerParsedProjection projection) =>
        InstallerProjectionPairParser.IsValidProjection(projection) &&
        ValidIdentity(projection.SourceIdentity) &&
        PolicyGenerationJournalV2Validator.IsSha256(projection.RawFileSha256);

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
        stream.WriteByte((byte)projection.Kind);
        WriteIdentity(stream, projection.SourceIdentity);
        WriteHash(stream, projection.RawFileSha256);
        switch (projection.Kind)
        {
            case InstallerProjectionKind.Service when projection.Service is { } service && projection.Helper is null:
                stream.WriteByte((byte)service.Mode);
                stream.WriteByte(service.ReadOnly ? (byte)1 : (byte)0);
                stream.WriteByte(service.KillSwitch ? (byte)1 : (byte)0);
                WriteInt32(stream, service.CollectionIntervalSeconds);
                WriteInt32(stream, service.HeartbeatIntervalSeconds);
                WriteInt32(stream, service.RequestTimeoutSeconds);
                stream.WriteByte(service.EnablePushover ? (byte)1 : (byte)0);
                stream.WriteByte(service.EnableHeartbeat ? (byte)1 : (byte)0);
                stream.WriteByte(service.EnableNetworkProbes ? (byte)1 : (byte)0);
                return;
            case InstallerProjectionKind.Helper when projection.Helper is { } helper && projection.Service is null:
                stream.WriteByte(helper.ReadOnly ? (byte)1 : (byte)0);
                stream.WriteByte(helper.Shadow ? (byte)1 : (byte)0);
                stream.WriteByte(helper.KillSwitch ? (byte)1 : (byte)0);
                WriteInt32(stream, helper.ExecutionTimeoutSeconds);
                WriteCount(stream, helper.Services.Length);
                foreach (var registration in helper.Services.OrderBy(static item => item.Id, StringComparer.Ordinal))
                {
                    WriteString(stream, registration.Id);
                    WriteString(stream, registration.ServiceName);
                    WriteCount(stream, registration.EnabledOperations.Length);
                    foreach (var operation in registration.EnabledOperations.Order(StringComparer.Ordinal))
                        WriteString(stream, operation);
                }
                WriteCount(stream, helper.Processes.Length);
                foreach (var registration in helper.Processes.OrderBy(static item => item.Id, StringComparer.Ordinal))
                {
                    WriteString(stream, registration.Id);
                    WriteString(stream, registration.ExecutablePath);
                    WriteString(stream, registration.Sha256);
                    stream.WriteByte(registration.Enabled ? (byte)1 : (byte)0);
                }
                WriteCount(stream, helper.ApproverSids.Length);
                foreach (var sid in helper.ApproverSids.Order(StringComparer.Ordinal))
                    WriteString(stream, sid);
                return;
            default:
                throw InvalidSnapshot();
        }
    }

    private static void WriteCount(Stream stream, int count)
    {
        if (count is < 0 or > ushort.MaxValue) throw InvalidSnapshot();
        Span<byte> bytes = stackalloc byte[sizeof(ushort)];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)count);
        stream.Write(bytes);
    }

    private static void WriteString(Stream stream, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > 16_384) throw InvalidSnapshot();
        WriteInt32(stream, bytes.Length);
        stream.Write(bytes);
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

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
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
        public int ReadInt32() => BinaryPrimitives.ReadInt32BigEndian(ReadBytes(sizeof(int)));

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
            var kind = ReadByte() switch
            {
                (byte)InstallerProjectionKind.Service => InstallerProjectionKind.Service,
                (byte)InstallerProjectionKind.Helper => InstallerProjectionKind.Helper,
                _ => throw InvalidSnapshot()
            };
            var identity = ReadIdentity();
            var rawHash = Convert.ToHexString(ReadBytes(32));
            InstallerServicePolicyProjection? service = null;
            InstallerHelperPolicyProjection? helper = null;
            if (kind == InstallerProjectionKind.Service)
            {
                var mode = ReadByte() switch
                {
                    (byte)OperatingMode.Shadow => OperatingMode.Shadow,
                    (byte)OperatingMode.Confirmation => OperatingMode.Confirmation,
                    _ => throw InvalidSnapshot()
                };
                service = new(mode, ReadBoolean(), ReadBoolean(), ReadInt32(), ReadInt32(), ReadInt32(),
                    ReadBoolean(), ReadBoolean(), ReadBoolean());
            }
            else
            {
                var readOnly = ReadBoolean();
                var shadow = ReadBoolean();
                var killSwitch = ReadBoolean();
                var timeout = ReadInt32();
                var serviceCount = ReadCount(64);
                var services = ImmutableArray.CreateBuilder<InstallerHelperServiceRegistration>(serviceCount);
                for (var index = 0; index < serviceCount; index++)
                {
                    var id = ReadString();
                    var name = ReadString();
                    var operationCount = ReadCount(4);
                    var operations = ImmutableArray.CreateBuilder<string>(operationCount);
                    for (var operation = 0; operation < operationCount; operation++) operations.Add(ReadString());
                    services.Add(new(id, name, operations.ToImmutable()));
                }

                var processCount = ReadCount(64);
                var processes = ImmutableArray.CreateBuilder<InstallerHelperProcessRegistration>(processCount);
                for (var index = 0; index < processCount; index++)
                    processes.Add(new(ReadString(), ReadString(), ReadString(), ReadBoolean()));

                var approverCount = ReadCount(16);
                var approvers = ImmutableArray.CreateBuilder<string>(approverCount);
                for (var index = 0; index < approverCount; index++) approvers.Add(ReadString());
                helper = new(readOnly, shadow, killSwitch, timeout,
                    services.ToImmutable(), processes.ToImmutable(), approvers.ToImmutable());
            }

            return new(version, kind, identity, service, helper, rawHash);
        }

        private int ReadCount(int maximum)
        {
            var count = BinaryPrimitives.ReadUInt16BigEndian(ReadBytes(sizeof(ushort)));
            return count <= maximum ? count : throw InvalidSnapshot();
        }

        private string ReadString()
        {
            var length = ReadInt32();
            if (length is < 0 or > 16_384) throw InvalidSnapshot();
            try { return new UTF8Encoding(false, true).GetString(ReadBytes(length)); }
            catch (DecoderFallbackException) { throw InvalidSnapshot(); }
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
