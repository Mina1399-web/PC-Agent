using System.Security.Cryptography;

namespace HostAgent.Infrastructure.Administration;

/// <summary>Pure transition validation for in-memory v2 journal records.</summary>
public static class PolicyGenerationJournalV2Validator
{
    private static readonly string ZeroHash = new('0', 64);

    internal static PolicyGenerationJournalV2Chain Validate(
        IReadOnlyList<PolicyGenerationJournalV2Record> records,
        IReadOnlyList<string> frameHashes)
    {
        if (records.Count != frameHashes.Count)
            throw InvalidRecord();

        var state = new ChainState();
        for (var index = 0; index < records.Count; index++)
        {
            var record = records[index];
            if (state.JournalSequence == ulong.MaxValue || record.JournalSequence != state.JournalSequence + 1 ||
                !string.Equals(record.PreviousRecordSha256, state.FinalRecordSha256 ?? ZeroHash, StringComparison.Ordinal))
                throw InvalidRecord();

            var currentFrameHash = frameHashes[index];
            switch (record.RecordKind)
            {
                case PolicyGenerationJournalV2RecordKind.Prepare:
                    ApplyPrepare(state, record);
                    break;
                case PolicyGenerationJournalV2RecordKind.Active:
                    ApplyActive(state, record, currentFrameHash);
                    break;
                case PolicyGenerationJournalV2RecordKind.PendingInstaller:
                    ApplyPendingInstaller(state, record);
                    break;
                case PolicyGenerationJournalV2RecordKind.InstallerRollback:
                    ApplyInstallerRollback(state, record);
                    break;
                default:
                    throw InvalidRecord();
            }

            state.JournalSequence = record.JournalSequence;
            state.FinalRecordSha256 = currentFrameHash;
            state.RecordHashes[record.JournalSequence] = currentFrameHash;
            state.LastRecord = record;
        }

        return new PolicyGenerationJournalV2Chain(
            records.ToArray(), state.FinalRecordSha256, state.JournalSequence,
            state.EffectivePolicyGeneration, state.PolicyGenerationHighWater,
            state.PendingRecord is not null, state.PendingRecord, state.ActivePolicy);
    }

    /// <summary>Recognizes an already committed identical rollback as a no-op; it never appends.</summary>
    public static bool IsIdempotentRollback(
        PolicyGenerationJournalV2Chain chain,
        PolicyGenerationJournalV2Record requestedRollback)
    {
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(requestedRollback);
        if (chain.Records.Count == 0 || chain.RecoveryRequired || chain.PendingRecord is not null ||
            chain.JournalSequence == ulong.MaxValue || chain.FinalRecordSha256 is null ||
            requestedRollback.RecordKind != PolicyGenerationJournalV2RecordKind.InstallerRollback ||
            !IsRollbackPurpose(requestedRollback.RecordPurpose) ||
            requestedRollback.JournalSequence != chain.JournalSequence + 1 ||
            !string.Equals(requestedRollback.PreviousRecordSha256, chain.FinalRecordSha256, StringComparison.Ordinal))
            return false;

        try
        {
            ValidateRecordShape(requestedRollback);
        }
        catch (InvalidDataException)
        {
            return false;
        }

        var last = chain.Records[^1];
        return last.RecordKind == PolicyGenerationJournalV2RecordKind.InstallerRollback &&
            SameRollbackIntent(last, requestedRollback);
    }

    private static bool SameRollbackIntent(PolicyGenerationJournalV2Record left, PolicyGenerationJournalV2Record right) =>
        left.RecordKind == right.RecordKind && left.RecordPurpose == right.RecordPurpose &&
        left.CorrelationId == right.CorrelationId &&
        left.EffectivePolicyGeneration == right.EffectivePolicyGeneration &&
        left.PolicyGenerationHighWater == right.PolicyGenerationHighWater &&
        left.PriorPolicyGeneration == right.PriorPolicyGeneration &&
        left.TargetPolicyGeneration == right.TargetPolicyGeneration &&
        left.ReferencedRecordKind == right.ReferencedRecordKind &&
        left.ReferencedJournalSequence == right.ReferencedJournalSequence &&
        left.ReferencedRecordSha256 == right.ReferencedRecordSha256 &&
        left.RelatedPendingJournalSequence == right.RelatedPendingJournalSequence &&
        left.RelatedPendingRecordSha256 == right.RelatedPendingRecordSha256 &&
        left.RelatedActiveJournalSequence == right.RelatedActiveJournalSequence &&
        left.RelatedActiveRecordSha256 == right.RelatedActiveRecordSha256 &&
        left.SourceIdentity == right.SourceIdentity && left.TargetIdentity == right.TargetIdentity &&
        left.CanonicalPolicyPayloadSha256 == right.CanonicalPolicyPayloadSha256 &&
        left.CanonicalPolicyPayload.AsSpan().SequenceEqual(right.CanonicalPolicyPayload.AsSpan()) &&
        left.ServiceProjectionSha256 == right.ServiceProjectionSha256 &&
        left.HelperProjectionSha256 == right.HelperProjectionSha256 &&
        left.PriorServiceProjectionSha256 == right.PriorServiceProjectionSha256 &&
        left.PriorHelperProjectionSha256 == right.PriorHelperProjectionSha256 &&
        left.PreflightSha256 == right.PreflightSha256;

    internal static void ValidateRecordShape(PolicyGenerationJournalV2Record record)
    {
        if (record.FormatVersion != PolicyGenerationJournalV2Record.CurrentFormatVersion ||
            record.JournalSequence == 0 || record.CorrelationId == Guid.Empty ||
            record.PolicyGenerationHighWater == 0 && record.TargetPolicyGeneration is not null ||
            record.EffectivePolicyGeneration is { } effective && effective > record.PolicyGenerationHighWater ||
            record.TargetPolicyGeneration is { } target && target > record.PolicyGenerationHighWater ||
            !IsSha256(record.PreviousRecordSha256) ||
            !IsSha256(record.CanonicalPolicyPayloadSha256) ||
            !IsSha256(record.ServiceProjectionSha256) ||
            !IsSha256(record.HelperProjectionSha256) ||
            !OptionalSha256(record.PriorServiceProjectionSha256) ||
            !OptionalSha256(record.PriorHelperProjectionSha256) ||
            !OptionalSha256(record.PreflightSha256) ||
            record.CanonicalPolicyPayload.IsDefaultOrEmpty ||
            record.CanonicalPolicyPayload.Length > PolicyGenerationJournalCodec.MaximumPayloadBytes ||
            !string.Equals(record.CanonicalPolicyPayloadSha256,
                Convert.ToHexString(SHA256.HashData(record.CanonicalPolicyPayload.AsSpan())), StringComparison.Ordinal))
            throw InvalidRecord();

        _ = KindName(record.RecordKind);
        _ = PurposeName(record.RecordPurpose);
        var installerEvent = record.RecordKind is PolicyGenerationJournalV2RecordKind.PendingInstaller or
            PolicyGenerationJournalV2RecordKind.InstallerRollback ||
            record.RecordKind == PolicyGenerationJournalV2RecordKind.Active &&
            record.RecordPurpose == PolicyGenerationJournalV2RecordPurpose.InstallerCommit;
        if (record.RecordKind == PolicyGenerationJournalV2RecordKind.PendingInstaller)
        {
            if (record.TargetIdentity is null || record.PreflightSnapshot is null ||
                (record.RecordPurpose is PolicyGenerationJournalV2RecordPurpose.Upgrade or PolicyGenerationJournalV2RecordPurpose.LegacyMigration) && record.SourceIdentity is null ||
                record.RecordPurpose == PolicyGenerationJournalV2RecordPurpose.FreshInstall && record.SourceIdentity is not null ||
                record.PreflightSnapshot.CorrelationId != record.CorrelationId ||
                record.PreflightSnapshot.Purpose != record.RecordPurpose ||
                record.PreflightSnapshot.SourceIdentity != record.SourceIdentity ||
                record.PreflightSnapshot.TargetIdentity != record.TargetIdentity ||
                record.PreflightSnapshot.TargetPolicyGeneration != record.TargetPolicyGeneration ||
                !string.Equals(record.PreflightSha256,
                    PolicyGenerationJournalV2PreflightCodec.ComputeSha256(record.PreflightSnapshot), StringComparison.Ordinal))
                throw InvalidRecord();
        }
        else if (record.PreflightSnapshot is not null)
        {
            throw InvalidRecord();
        }

        if (installerEvent)
        {
            if (record.TargetIdentity is null || !PolicyGenerationJournalV2PreflightCodec.ValidIdentity(record.TargetIdentity) ||
                record.RecordPurpose is not (PolicyGenerationJournalV2RecordPurpose.FreshInstall or
                    PolicyGenerationJournalV2RecordPurpose.FreshInstallRollback or
                    PolicyGenerationJournalV2RecordPurpose.InstallerCommit) &&
                (record.SourceIdentity is null || !PolicyGenerationJournalV2PreflightCodec.ValidIdentity(record.SourceIdentity)) ||
                record.RecordKind != PolicyGenerationJournalV2RecordKind.PendingInstaller && !IsSha256(record.PreflightSha256))
                throw InvalidRecord();
        }
        else if (record.SourceIdentity is not null || record.TargetIdentity is not null ||
            record.PreflightSnapshot is not null || record.PreflightSha256 is not null)
        {
            throw InvalidRecord();
        }

        if (!ReferenceShape(record.ReferencedRecordKind, record.ReferencedJournalSequence, record.ReferencedRecordSha256) ||
            !ReferenceShape(null, record.RelatedPendingJournalSequence, record.RelatedPendingRecordSha256) ||
            !ReferenceShape(null, record.RelatedActiveJournalSequence, record.RelatedActiveRecordSha256))
            throw InvalidRecord();
    }

    internal static bool IsSha256(string? value) => value is { Length: 64 } &&
        value.All(static character => (character >= '0' && character <= '9') || (character >= 'A' && character <= 'F'));

    internal static string KindName(PolicyGenerationJournalV2RecordKind kind) => kind switch
    {
        PolicyGenerationJournalV2RecordKind.Prepare => "Prepare",
        PolicyGenerationJournalV2RecordKind.Active => "Active",
        PolicyGenerationJournalV2RecordKind.PendingInstaller => "PendingInstaller",
        PolicyGenerationJournalV2RecordKind.InstallerRollback => "InstallerRollback",
        _ => throw InvalidRecord()
    };

    internal static PolicyGenerationJournalV2RecordKind ParseKind(string? value) => value switch
    {
        "Prepare" => PolicyGenerationJournalV2RecordKind.Prepare,
        "Active" => PolicyGenerationJournalV2RecordKind.Active,
        "PendingInstaller" => PolicyGenerationJournalV2RecordKind.PendingInstaller,
        "InstallerRollback" => PolicyGenerationJournalV2RecordKind.InstallerRollback,
        _ => throw InvalidRecord()
    };

    internal static string PurposeName(PolicyGenerationJournalV2RecordPurpose purpose) => purpose switch
    {
        PolicyGenerationJournalV2RecordPurpose.PolicyChange => "PolicyChange",
        PolicyGenerationJournalV2RecordPurpose.PolicyChangeCommit => "PolicyChangeCommit",
        PolicyGenerationJournalV2RecordPurpose.Upgrade => "Upgrade",
        PolicyGenerationJournalV2RecordPurpose.LegacyMigration => "LegacyMigration",
        PolicyGenerationJournalV2RecordPurpose.FreshInstall => "FreshInstall",
        PolicyGenerationJournalV2RecordPurpose.InstallerCommit => "InstallerCommit",
        PolicyGenerationJournalV2RecordPurpose.UpgradeRollback => "UpgradeRollback",
        PolicyGenerationJournalV2RecordPurpose.LegacyMigrationRollback => "LegacyMigrationRollback",
        PolicyGenerationJournalV2RecordPurpose.FreshInstallRollback => "FreshInstallRollback",
        _ => throw InvalidRecord()
    };

    internal static PolicyGenerationJournalV2RecordPurpose ParsePurpose(string? value) => value switch
    {
        "PolicyChange" => PolicyGenerationJournalV2RecordPurpose.PolicyChange,
        "PolicyChangeCommit" => PolicyGenerationJournalV2RecordPurpose.PolicyChangeCommit,
        "Upgrade" => PolicyGenerationJournalV2RecordPurpose.Upgrade,
        "LegacyMigration" => PolicyGenerationJournalV2RecordPurpose.LegacyMigration,
        "FreshInstall" => PolicyGenerationJournalV2RecordPurpose.FreshInstall,
        "InstallerCommit" => PolicyGenerationJournalV2RecordPurpose.InstallerCommit,
        "UpgradeRollback" => PolicyGenerationJournalV2RecordPurpose.UpgradeRollback,
        "LegacyMigrationRollback" => PolicyGenerationJournalV2RecordPurpose.LegacyMigrationRollback,
        "FreshInstallRollback" => PolicyGenerationJournalV2RecordPurpose.FreshInstallRollback,
        _ => throw InvalidRecord()
    };

    private static void ApplyPrepare(ChainState state, PolicyGenerationJournalV2Record record)
    {
        RequireStable(state);
        if (record.RecordPurpose != PolicyGenerationJournalV2RecordPurpose.PolicyChange ||
            state.ActivePolicy is null || state.EffectivePolicyGeneration is null ||
            record.PriorPolicyGeneration != state.EffectivePolicyGeneration ||
            record.EffectivePolicyGeneration != state.EffectivePolicyGeneration ||
            record.TargetPolicyGeneration != NextGeneration(state.PolicyGenerationHighWater) ||
            record.PolicyGenerationHighWater != record.TargetPolicyGeneration ||
            HasAnyReferences(record) || record.PreflightSha256 is not null ||
            record.PriorServiceProjectionSha256 is not null || record.PriorHelperProjectionSha256 is not null)
            throw InvalidRecord();

        state.PendingRecord = record;
        state.PendingPriorActivePolicy = state.ActivePolicy;
        state.ActivePolicy = null;
        state.PolicyGenerationHighWater = record.PolicyGenerationHighWater;
        state.LastInstallerCommit = null;
    }

    private static void ApplyActive(ChainState state, PolicyGenerationJournalV2Record record, string frameHash)
    {
        if (record.RecordPurpose == PolicyGenerationJournalV2RecordPurpose.PolicyChangeCommit)
        {
            var prepare = state.PendingRecord;
            if (prepare is null || prepare.RecordKind != PolicyGenerationJournalV2RecordKind.Prepare ||
                !ReferencesExactly(record, prepare, state) || record.CorrelationId != prepare.CorrelationId ||
                !SamePolicyContent(record, prepare) || record.PriorPolicyGeneration != prepare.PriorPolicyGeneration ||
                record.TargetPolicyGeneration != prepare.TargetPolicyGeneration ||
                record.EffectivePolicyGeneration != prepare.TargetPolicyGeneration ||
                record.PolicyGenerationHighWater != prepare.PolicyGenerationHighWater ||
                record.PreflightSha256 is not null || record.PriorServiceProjectionSha256 is not null ||
                record.PriorHelperProjectionSha256 is not null ||
                record.RelatedPendingJournalSequence is not null || record.RelatedActiveJournalSequence is not null)
                throw InvalidRecord();

            state.EffectivePolicyGeneration = record.EffectivePolicyGeneration;
            state.PolicyGenerationHighWater = record.PolicyGenerationHighWater;
            state.ActivePolicy = new PolicyGenerationJournalV2ActivePolicy(
                record, frameHash, state.PendingPriorActivePolicy?.InstalledIdentity);
            state.PendingRecord = null;
            state.PendingPriorActivePolicy = null;
            state.LastInstallerCommit = null;
            return;
        }

        if (record.RecordPurpose != PolicyGenerationJournalV2RecordPurpose.InstallerCommit ||
            state.PendingRecord is not { RecordKind: PolicyGenerationJournalV2RecordKind.PendingInstaller } pending ||
            !ReferencesExactly(record, pending, state) || record.CorrelationId != pending.CorrelationId ||
            !SamePolicyContent(record, pending) || record.PriorPolicyGeneration != pending.PriorPolicyGeneration ||
            record.TargetPolicyGeneration != pending.TargetPolicyGeneration ||
            record.PolicyGenerationHighWater != pending.PolicyGenerationHighWater ||
            record.PreflightSha256 != pending.PreflightSha256 ||
            record.SourceIdentity != pending.SourceIdentity || record.TargetIdentity != pending.TargetIdentity ||
            record.PriorServiceProjectionSha256 != pending.PriorServiceProjectionSha256 ||
            record.PriorHelperProjectionSha256 != pending.PriorHelperProjectionSha256 ||
            record.RelatedPendingJournalSequence is not null || record.RelatedActiveJournalSequence is not null)
            throw InvalidRecord();

        var installerEffective = pending.RecordPurpose switch
        {
            PolicyGenerationJournalV2RecordPurpose.Upgrade => pending.PriorPolicyGeneration,
            PolicyGenerationJournalV2RecordPurpose.LegacyMigration or PolicyGenerationJournalV2RecordPurpose.FreshInstall => pending.TargetPolicyGeneration,
            _ => throw InvalidRecord()
        };
        if (record.EffectivePolicyGeneration != installerEffective)
            throw InvalidRecord();

        state.EffectivePolicyGeneration = installerEffective;
        state.PolicyGenerationHighWater = pending.PolicyGenerationHighWater;
        state.ActivePolicy = new PolicyGenerationJournalV2ActivePolicy(record, frameHash, record.TargetIdentity);
        state.PendingRecord = null;
        state.LastInstallerCommit = new InstallerCommit(pending, record, state.PendingPriorActivePolicy);
        state.PendingPriorActivePolicy = null;
    }

    private static void ApplyPendingInstaller(ChainState state, PolicyGenerationJournalV2Record record)
    {
        RequireStable(state);
        if (record.RecordKind != PolicyGenerationJournalV2RecordKind.PendingInstaller ||
            HasAnyReferences(record) || record.RelatedPendingJournalSequence is not null ||
            record.RelatedActiveJournalSequence is not null || !PolicyGenerationJournalV2Validator.IsSha256(record.PreflightSha256))
            throw InvalidRecord();

        ValidatePreflightAgainstState(state, record);

        switch (record.RecordPurpose)
        {
            case PolicyGenerationJournalV2RecordPurpose.Upgrade:
                if (state.ActivePolicy is null || state.EffectivePolicyGeneration is null ||
                    record.SourceIdentity != state.ActivePolicy.InstalledIdentity ||
                    record.PriorPolicyGeneration != state.EffectivePolicyGeneration ||
                    record.TargetPolicyGeneration is not null ||
                    record.EffectivePolicyGeneration != state.EffectivePolicyGeneration ||
                    record.PolicyGenerationHighWater != state.PolicyGenerationHighWater ||
                    record.ServiceProjectionSha256 != state.ActivePolicy.ServiceProjectionSha256 ||
                    record.HelperProjectionSha256 != state.ActivePolicy.HelperProjectionSha256 ||
                    record.PriorServiceProjectionSha256 != state.ActivePolicy.ServiceProjectionSha256 ||
                    record.PriorHelperProjectionSha256 != state.ActivePolicy.HelperProjectionSha256 ||
                    !SamePolicyPayload(record, state.ActivePolicy))
                    throw InvalidRecord();
                break;
            case PolicyGenerationJournalV2RecordPurpose.LegacyMigration:
                ValidateNewInstallerReservation(state, record, requirePriorProjections: true);
                break;
            case PolicyGenerationJournalV2RecordPurpose.FreshInstall:
                ValidateNewInstallerReservation(state, record, requirePriorProjections: false);
                break;
            default:
                throw InvalidRecord();
        }

        state.PendingRecord = record;
        state.PendingPriorActivePolicy = state.ActivePolicy;
        state.ActivePolicy = null;
        state.EffectivePolicyGeneration = record.EffectivePolicyGeneration;
        state.PolicyGenerationHighWater = record.PolicyGenerationHighWater;
        state.LastInstallerCommit = null;
    }

    private static void ApplyInstallerRollback(ChainState state, PolicyGenerationJournalV2Record record)
    {
        if (record.RecordPurpose is not (PolicyGenerationJournalV2RecordPurpose.UpgradeRollback or
            PolicyGenerationJournalV2RecordPurpose.LegacyMigrationRollback or
            PolicyGenerationJournalV2RecordPurpose.FreshInstallRollback) ||
            record.ReferencedRecordKind is not null || record.ReferencedJournalSequence is not null ||
            record.ReferencedRecordSha256 is not null)
            throw InvalidRecord();

        var pending = state.PendingRecord is { RecordKind: PolicyGenerationJournalV2RecordKind.PendingInstaller } pendingRecord
            ? pendingRecord
            : state.LastInstallerCommit?.Pending;
        if (pending is null)
            throw InvalidRecord();

        var committed = state.LastInstallerCommit is { } lastCommit && ReferenceEquals(lastCommit.Pending, pending)
            ? lastCommit
            : null;
        if (record.CorrelationId != pending.CorrelationId ||
            !string.Equals(record.PreflightSha256, pending.PreflightSha256, StringComparison.Ordinal) ||
            !ReferencesRelatedExactly(record.RelatedPendingJournalSequence, record.RelatedPendingRecordSha256, pending, state) ||
            !RelatedActiveExactly(record, committed, state) ||
            !SamePolicyContent(record, pending) ||
            record.PriorPolicyGeneration != pending.PriorPolicyGeneration ||
            record.TargetPolicyGeneration != pending.TargetPolicyGeneration ||
            record.PolicyGenerationHighWater != pending.PolicyGenerationHighWater ||
            record.SourceIdentity != pending.SourceIdentity || record.TargetIdentity != pending.TargetIdentity ||
            record.PriorServiceProjectionSha256 != pending.PriorServiceProjectionSha256 ||
            record.PriorHelperProjectionSha256 != pending.PriorHelperProjectionSha256)
            throw InvalidRecord();

        var expectedPurpose = pending.RecordPurpose switch
        {
            PolicyGenerationJournalV2RecordPurpose.Upgrade => PolicyGenerationJournalV2RecordPurpose.UpgradeRollback,
            PolicyGenerationJournalV2RecordPurpose.LegacyMigration => PolicyGenerationJournalV2RecordPurpose.LegacyMigrationRollback,
            PolicyGenerationJournalV2RecordPurpose.FreshInstall => PolicyGenerationJournalV2RecordPurpose.FreshInstallRollback,
            _ => throw InvalidRecord()
        };
        var expectedEffective = pending.RecordPurpose == PolicyGenerationJournalV2RecordPurpose.Upgrade
            ? pending.PriorPolicyGeneration
            : null;
        if (record.RecordPurpose != expectedPurpose || record.EffectivePolicyGeneration != expectedEffective)
            throw InvalidRecord();

        state.EffectivePolicyGeneration = expectedEffective;
        state.PolicyGenerationHighWater = pending.PolicyGenerationHighWater;
        state.ActivePolicy = pending.RecordPurpose == PolicyGenerationJournalV2RecordPurpose.Upgrade
            ? state.PendingPriorActivePolicy ?? committed?.PriorActivePolicy
            : null;
        if (pending.RecordPurpose == PolicyGenerationJournalV2RecordPurpose.Upgrade && state.ActivePolicy is null)
            throw InvalidRecord();
        state.PendingRecord = null;
        state.PendingPriorActivePolicy = null;
        state.LastInstallerCommit = null;
    }

    private static void ValidateNewInstallerReservation(
        ChainState state,
        PolicyGenerationJournalV2Record record,
        bool requirePriorProjections)
    {
        if (state.ActivePolicy is not null || state.EffectivePolicyGeneration is not null ||
            record.PriorPolicyGeneration is not null || record.EffectivePolicyGeneration is not null ||
            record.TargetPolicyGeneration != NextGeneration(state.PolicyGenerationHighWater) ||
            record.PolicyGenerationHighWater != record.TargetPolicyGeneration ||
            requirePriorProjections != (record.PriorServiceProjectionSha256 is not null) ||
            requirePriorProjections != (record.PriorHelperProjectionSha256 is not null))
            throw InvalidRecord();
    }

    private static void ValidatePreflightAgainstState(ChainState state, PolicyGenerationJournalV2Record record)
    {
        var snapshot = record.PreflightSnapshot ?? throw InvalidRecord();
        if (snapshot.PriorJournalSequence != (state.JournalSequence == 0 ? null : state.JournalSequence) ||
            snapshot.PriorJournalTailSha256 != state.FinalRecordSha256 ||
            snapshot.PriorEffectivePolicyGeneration != state.EffectivePolicyGeneration ||
            snapshot.PriorPolicyGenerationHighWater != state.PolicyGenerationHighWater ||
            snapshot.PriorActiveJournalSequence != state.ActivePolicy?.JournalSequence ||
            snapshot.PriorActiveRecordSha256 != state.ActivePolicy?.RecordSha256 ||
            snapshot.PriorJournalState != (state.JournalSequence == 0
                ? InstallerPriorJournalState.Absent
                : InstallerPriorJournalState.VerifiedV2))
            throw InvalidRecord();

        switch (record.RecordPurpose)
        {
            case PolicyGenerationJournalV2RecordPurpose.Upgrade:
                if (state.ActivePolicy is null || state.EffectivePolicyGeneration is null ||
                    snapshot.Projections.State != InstallerProjectionPairState.BothPresentValidated ||
                    snapshot.Projections.Service!.RawFileSha256 != record.PriorServiceProjectionSha256 ||
                    snapshot.Projections.Helper!.RawFileSha256 != record.PriorHelperProjectionSha256 ||
                    snapshot.Projections.Service.CanonicalPolicyPayloadSha256 != record.CanonicalPolicyPayloadSha256 ||
                    snapshot.Projections.Helper.CanonicalPolicyPayloadSha256 != record.CanonicalPolicyPayloadSha256 ||
                    snapshot.Projections.Service.PolicyGeneration != state.EffectivePolicyGeneration ||
                    snapshot.Projections.Helper.PolicyGeneration != state.EffectivePolicyGeneration)
                    throw InvalidRecord();
                break;
            case PolicyGenerationJournalV2RecordPurpose.LegacyMigration:
                if (state.JournalSequence != 0 || state.ActivePolicy is not null ||
                    snapshot.Projections.State != InstallerProjectionPairState.BothPresentValidated ||
                    snapshot.Projections.Service!.RawFileSha256 != record.PriorServiceProjectionSha256 ||
                    snapshot.Projections.Helper!.RawFileSha256 != record.PriorHelperProjectionSha256 ||
                    snapshot.Projections.Service.CanonicalPolicyPayloadSha256 != record.CanonicalPolicyPayloadSha256 ||
                    snapshot.Projections.Helper.CanonicalPolicyPayloadSha256 != record.CanonicalPolicyPayloadSha256)
                    throw InvalidRecord();
                break;
            case PolicyGenerationJournalV2RecordPurpose.FreshInstall:
                if (state.ActivePolicy is not null || state.EffectivePolicyGeneration is not null ||
                    snapshot.Projections.State != InstallerProjectionPairState.BothAbsent ||
                    state.JournalSequence != 0 && state.LastRecord?.RecordPurpose != PolicyGenerationJournalV2RecordPurpose.FreshInstallRollback)
                    throw InvalidRecord();
                break;
            default:
                throw InvalidRecord();
        }
    }

    private static void RequireStable(ChainState state)
    {
        if (state.PendingRecord is not null)
            throw InvalidRecord();
    }

    private static bool ReferencesExactly(PolicyGenerationJournalV2Record record, PolicyGenerationJournalV2Record target, ChainState state) =>
        record.ReferencedRecordKind == target.RecordKind &&
        record.ReferencedJournalSequence == target.JournalSequence &&
        state.RecordHashes.TryGetValue(target.JournalSequence, out var hash) &&
        string.Equals(record.ReferencedRecordSha256, hash, StringComparison.Ordinal);

    private static bool ReferencesRelatedExactly(
        ulong? sequence, string? hash, PolicyGenerationJournalV2Record target, ChainState state) =>
        sequence == target.JournalSequence && state.RecordHashes.TryGetValue(target.JournalSequence, out var expectedHash) &&
        string.Equals(hash, expectedHash, StringComparison.Ordinal);

    private static bool RelatedActiveExactly(PolicyGenerationJournalV2Record rollback, InstallerCommit? committed, ChainState state)
    {
        if (committed is null)
            return rollback.RelatedActiveJournalSequence is null && rollback.RelatedActiveRecordSha256 is null;
        return rollback.RelatedActiveJournalSequence == committed.Active.JournalSequence &&
            state.RecordHashes.TryGetValue(committed.Active.JournalSequence, out var expectedHash) &&
            string.Equals(rollback.RelatedActiveRecordSha256, expectedHash, StringComparison.Ordinal);
    }

    private static bool SamePolicyContent(PolicyGenerationJournalV2Record left, PolicyGenerationJournalV2Record right) =>
        left.CanonicalPolicyPayloadSha256 == right.CanonicalPolicyPayloadSha256 &&
        left.CanonicalPolicyPayload.AsSpan().SequenceEqual(right.CanonicalPolicyPayload.AsSpan()) &&
        left.ServiceProjectionSha256 == right.ServiceProjectionSha256 &&
        left.HelperProjectionSha256 == right.HelperProjectionSha256;

    private static bool SamePolicyPayload(PolicyGenerationJournalV2Record record, PolicyGenerationJournalV2ActivePolicy policy) =>
        record.CanonicalPolicyPayloadSha256 == policy.CanonicalPolicyPayloadSha256 &&
        record.CanonicalPolicyPayload.AsSpan().SequenceEqual(policy.CanonicalPolicyPayload.AsSpan());

    private static bool SamePolicyContent(PolicyGenerationJournalV2Record record, PolicyGenerationJournalV2ActivePolicy policy) =>
        record.CanonicalPolicyPayloadSha256 == policy.CanonicalPolicyPayloadSha256 &&
        record.CanonicalPolicyPayload.AsSpan().SequenceEqual(policy.CanonicalPolicyPayload.AsSpan()) &&
        record.ServiceProjectionSha256 == policy.ServiceProjectionSha256 &&
        record.HelperProjectionSha256 == policy.HelperProjectionSha256;

    private static bool HasAnyReferences(PolicyGenerationJournalV2Record record) =>
        record.ReferencedRecordKind is not null || record.ReferencedJournalSequence is not null ||
        record.ReferencedRecordSha256 is not null || record.RelatedPendingJournalSequence is not null ||
        record.RelatedPendingRecordSha256 is not null || record.RelatedActiveJournalSequence is not null ||
        record.RelatedActiveRecordSha256 is not null;

    private static bool ReferenceShape(PolicyGenerationJournalV2RecordKind? kind, ulong? sequence, string? hash) =>
        (kind is null && sequence is null && hash is null) ||
        (sequence is > 0 && IsSha256(hash) && (kind is null || Enum.IsDefined(kind.Value)));

    private static bool OptionalSha256(string? value) => value is null || IsSha256(value);

    private static bool IsRollbackPurpose(PolicyGenerationJournalV2RecordPurpose purpose) => purpose is
        PolicyGenerationJournalV2RecordPurpose.UpgradeRollback or
        PolicyGenerationJournalV2RecordPurpose.LegacyMigrationRollback or
        PolicyGenerationJournalV2RecordPurpose.FreshInstallRollback;

    private static ulong NextGeneration(ulong highWater)
    {
        if (highWater == ulong.MaxValue)
            throw InvalidRecord();
        return highWater + 1;
    }

    private static InvalidDataException InvalidRecord() => new("policy_generation_record_invalid");

    private sealed class ChainState
    {
        public ulong JournalSequence { get; set; }
        public string? FinalRecordSha256 { get; set; }
        public ulong? EffectivePolicyGeneration { get; set; }
        public ulong PolicyGenerationHighWater { get; set; }
        public PolicyGenerationJournalV2Record? LastRecord { get; set; }
        public PolicyGenerationJournalV2ActivePolicy? ActivePolicy { get; set; }
        public PolicyGenerationJournalV2Record? PendingRecord { get; set; }
        public PolicyGenerationJournalV2ActivePolicy? PendingPriorActivePolicy { get; set; }
        public InstallerCommit? LastInstallerCommit { get; set; }
        public Dictionary<ulong, string> RecordHashes { get; } = [];
    }

    private sealed record InstallerCommit(
        PolicyGenerationJournalV2Record Pending,
        PolicyGenerationJournalV2Record Active,
        PolicyGenerationJournalV2ActivePolicy? PriorActivePolicy);
}
