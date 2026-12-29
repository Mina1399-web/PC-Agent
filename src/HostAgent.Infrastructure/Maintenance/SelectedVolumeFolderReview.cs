namespace HostAgent.Infrastructure.Maintenance;

// This is an isolated consistency check for a review, not a proof issuer or an
// operation/consent boundary. All opaque identities and observations must come
// from a separately reviewed, session-bound source. No path is accepted here.
internal static class SelectedVolumeFolderReview
{
    [Flags]
    internal enum VolumeTraits
    {
        HandleResolved = 1,
        Fixed = 2,
        Local = 4,
        Ntfs = 8,
        NotSubstituted = 16,
        NotReparse = 32
    }

    [Flags]
    internal enum FolderTraits
    {
        ExplicitUserSelection = 1,
        HandleResolved = 2,
        NonRoot = 4,
        NotReparse = 8,
        NotSubstituted = 16,
        NotProtected = 32,
        Private = 64
    }

    internal const VolumeTraits RequiredVolumeTraits = VolumeTraits.HandleResolved | VolumeTraits.Fixed |
        VolumeTraits.Local | VolumeTraits.Ntfs | VolumeTraits.NotSubstituted | VolumeTraits.NotReparse;
    internal const FolderTraits RequiredFolderTraits = FolderTraits.ExplicitUserSelection | FolderTraits.HandleResolved |
        FolderTraits.NonRoot | FolderTraits.NotReparse | FolderTraits.NotSubstituted | FolderTraits.NotProtected | FolderTraits.Private;

    // Identities are opaque, session-scoped tokens, not drive letters, paths,
    // raw system identifiers or capabilities. A future caller must obtain and
    // compare the actual handle identities before creating these observations.
    internal sealed record VolumeEvidence(Guid SessionId, long EvidenceGeneration, Guid VolumeIdentity,
        DateTimeOffset ObservedAtUtc, VolumeTraits Traits);

    internal sealed record FolderEvidence(Guid SessionId, long EvidenceGeneration, long SelectionGeneration,
        Guid VolumeIdentity, Guid FolderIdentity, DateTimeOffset ObservedAtUtc, FolderTraits Traits);

    internal sealed record ReviewContext(Guid SessionId, long EvidenceGeneration, long SelectionGeneration,
        long LastReviewedSelectionGeneration, Guid ExpectedVolumeIdentity, Guid ExpectedFolderIdentity,
        DateTimeOffset NowUtc, DateTimeOffset LastClockUtc, TimeSpan MaximumEvidenceAge);

    internal enum Result
    {
        Rejected = 0,
        ConsistentForReviewOnly = 1
    }

    // Snapshot-only check: no state is advanced, no proof or grant is issued,
    // no picker or operation is invoked. A future owner must track the last
    // selection generation/clock watermark and separately authorize dispatch.
    internal static Result Evaluate(ReviewContext? context, VolumeEvidence? volume,
        IReadOnlyList<FolderEvidence?>? pickedFolders)
    {
        if (context is null || volume is null || pickedFolders is null || pickedFolders.Count != 1 ||
            pickedFolders[0] is not { } folder)
            return Result.Rejected;

        if (context.SessionId == Guid.Empty || context.ExpectedVolumeIdentity == Guid.Empty ||
            context.ExpectedFolderIdentity == Guid.Empty || context.EvidenceGeneration <= 0 ||
            context.SelectionGeneration <= 0 || context.LastReviewedSelectionGeneration < 0 ||
            context.SelectionGeneration <= context.LastReviewedSelectionGeneration)
            return Result.Rejected;

        // Unknown/extra trait bits are rejected, not silently ignored.
        if (volume.Traits != RequiredVolumeTraits || folder.Traits != RequiredFolderTraits ||
            volume.SessionId != context.SessionId || folder.SessionId != context.SessionId ||
            volume.EvidenceGeneration != context.EvidenceGeneration || folder.EvidenceGeneration != context.EvidenceGeneration ||
            folder.SelectionGeneration != context.SelectionGeneration ||
            volume.VolumeIdentity != context.ExpectedVolumeIdentity || folder.VolumeIdentity != context.ExpectedVolumeIdentity ||
            folder.FolderIdentity != context.ExpectedFolderIdentity)
            return Result.Rejected;

        // The review horizon is supplied explicitly by the eventual owner;
        // never allow an unlimited horizon or one beyond the existing ten-minute
        // maintenance preview validity bound. A clock rollback invalidates it.
        if (!IsKnownUtc(context.NowUtc) || !IsKnownUtc(context.LastClockUtc) ||
            context.NowUtc < context.LastClockUtc || context.MaximumEvidenceAge <= TimeSpan.Zero ||
            context.MaximumEvidenceAge > TimeSpan.FromMinutes(10) ||
            !IsFresh(volume.ObservedAtUtc, context) || !IsFresh(folder.ObservedAtUtc, context) ||
            folder.ObservedAtUtc < volume.ObservedAtUtc)
            return Result.Rejected;

        return Result.ConsistentForReviewOnly;
    }

    private static bool IsKnownUtc(DateTimeOffset value) => value != default && value.Offset == TimeSpan.Zero;

    private static bool IsFresh(DateTimeOffset observed, ReviewContext context) =>
        IsKnownUtc(observed) && observed <= context.NowUtc && context.NowUtc - observed < context.MaximumEvidenceAge;
}
