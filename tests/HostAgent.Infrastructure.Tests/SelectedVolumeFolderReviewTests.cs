using Xunit;
using Review = HostAgent.Infrastructure.Maintenance.SelectedVolumeFolderReview;

namespace HostAgent.Infrastructure.Tests;

public sealed class SelectedVolumeFolderReviewTests
{
    // Fixed synthetic IDs only. Nothing here resolves a path, reads a provider
    // or acts as a maintenance authorization.
    private static readonly Guid Session = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Volume = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly Guid Folder = Guid.Parse("00000000-0000-0000-0000-000000000003");
    private static readonly Guid Foreign = Guid.Parse("00000000-0000-0000-0000-000000000004");
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Review.ReviewContext Current = new(Session, 7, 9, 8, Volume, Folder,
        Now, Now.AddSeconds(-1), TimeSpan.FromMinutes(1));
    private static readonly Review.VolumeEvidence VolumeObservation = new(Session, 7, Volume,
        Now.AddSeconds(-10), Review.RequiredVolumeTraits);
    private static readonly Review.FolderEvidence FolderObservation = new(Session, 7, 9, Volume, Folder,
        Now.AddSeconds(-5), Review.RequiredFolderTraits);

    [Fact]
    public void Exact_current_evidence_for_one_folder_is_consistent_for_review_only()
    {
        Assert.Equal(Review.Result.ConsistentForReviewOnly,
            Review.Evaluate(Current, VolumeObservation, [FolderObservation]));
    }

    [Fact]
    public void Missing_or_duplicate_or_multiple_folder_selections_are_rejected()
    {
        Reject(null, VolumeObservation, [FolderObservation]);
        Reject(Current, null, [FolderObservation]);
        Reject(Current, VolumeObservation, null);
        Reject(Current, VolumeObservation, []);
        Reject(Current, VolumeObservation, [null]);
        Reject(Current, VolumeObservation, [FolderObservation, FolderObservation]);
        Reject(Current, VolumeObservation, [FolderObservation, FolderObservation with { FolderIdentity = Foreign }]);
    }

    [Fact]
    public void Both_volume_and_folder_must_match_the_current_session_identity_and_generation()
    {
        Reject(Current with { SessionId = Guid.Empty }, VolumeObservation, [FolderObservation]);
        Reject(Current with { ExpectedVolumeIdentity = Guid.Empty }, VolumeObservation, [FolderObservation]);
        Reject(Current with { ExpectedFolderIdentity = Guid.Empty }, VolumeObservation, [FolderObservation]);
        Reject(Current with { EvidenceGeneration = 0 }, VolumeObservation, [FolderObservation]);
        Reject(Current, VolumeObservation with { SessionId = Foreign }, [FolderObservation]);
        Reject(Current, VolumeObservation, [FolderObservation with { SessionId = Foreign }]);
        Reject(Current, VolumeObservation with { VolumeIdentity = Guid.Empty }, [FolderObservation]);
        Reject(Current, VolumeObservation, [FolderObservation with { VolumeIdentity = Guid.Empty }]);
        Reject(Current, VolumeObservation, [FolderObservation with { FolderIdentity = Guid.Empty }]);
        Reject(Current, VolumeObservation with { EvidenceGeneration = 6 }, [FolderObservation]);
        Reject(Current, VolumeObservation, [FolderObservation with { EvidenceGeneration = 8 }]);
        Reject(Current, VolumeObservation with { VolumeIdentity = Foreign }, [FolderObservation]);
        Reject(Current, VolumeObservation, [FolderObservation with { VolumeIdentity = Foreign }]);
        Reject(Current, VolumeObservation with { VolumeIdentity = Foreign }, [FolderObservation with { VolumeIdentity = Foreign }]);
        Reject(Current, VolumeObservation, [FolderObservation with { FolderIdentity = Foreign }]);
    }

    [Fact]
    public void Foreign_or_replayed_selection_generations_are_rejected()
    {
        Reject(Current with { SelectionGeneration = 0 }, VolumeObservation, [FolderObservation]);
        Reject(Current with { LastReviewedSelectionGeneration = -1 }, VolumeObservation, [FolderObservation]);
        Reject(Current with { LastReviewedSelectionGeneration = 9 }, VolumeObservation, [FolderObservation]);
        Reject(Current with { LastReviewedSelectionGeneration = 10 }, VolumeObservation, [FolderObservation]);
        Reject(Current, VolumeObservation, [FolderObservation with { SelectionGeneration = 8 }]);
        Reject(Current, VolumeObservation, [FolderObservation with { SelectionGeneration = 10 }]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    public void Every_volume_trait_must_be_known_and_supported(int missingTrait)
    {
        var retained = missingTrait == 0 ? 0 : (int)Review.RequiredVolumeTraits & ~missingTrait;
        Reject(Current, VolumeObservation with { Traits = (Review.VolumeTraits)retained }, [FolderObservation]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(64)]
    public void Every_folder_trait_must_be_known_and_supported(int missingTrait)
    {
        var retained = missingTrait == 0 ? 0 : (int)Review.RequiredFolderTraits & ~missingTrait;
        Reject(Current, VolumeObservation, [FolderObservation with { Traits = (Review.FolderTraits)retained }]);
    }

    [Fact]
    public void Unexpected_traits_are_not_ignored()
    {
        Reject(Current, VolumeObservation with { Traits = Review.RequiredVolumeTraits | (Review.VolumeTraits)128 }, [FolderObservation]);
        Reject(Current, VolumeObservation, [FolderObservation with { Traits = Review.RequiredFolderTraits | (Review.FolderTraits)128 }]);
    }

    [Fact]
    public void Unknown_future_expired_and_disordered_evidence_is_rejected()
    {
        Reject(Current, VolumeObservation with { ObservedAtUtc = default }, [FolderObservation]);
        Reject(Current, VolumeObservation, [FolderObservation with { ObservedAtUtc = default }]);
        Reject(Current, VolumeObservation with { ObservedAtUtc = Now.AddTicks(1) }, [FolderObservation]);
        Reject(Current, VolumeObservation, [FolderObservation with { ObservedAtUtc = Now.AddTicks(1) }]);
        Reject(Current, VolumeObservation with { ObservedAtUtc = Now.AddMinutes(-1) }, [FolderObservation]);
        Reject(Current, VolumeObservation with { ObservedAtUtc = Now.AddMinutes(-2) }, [FolderObservation with { ObservedAtUtc = Now.AddMinutes(-1) }]);
        Reject(Current, VolumeObservation, [FolderObservation with { ObservedAtUtc = Now.AddSeconds(-11) }]);
        Reject(Current, VolumeObservation with { ObservedAtUtc = VolumeObservation.ObservedAtUtc.ToOffset(TimeSpan.FromHours(1)) }, [FolderObservation]);
        Reject(Current, VolumeObservation, [FolderObservation with { ObservedAtUtc = FolderObservation.ObservedAtUtc.ToOffset(TimeSpan.FromHours(1)) }]);
    }

    [Fact]
    public void Unknown_rollback_clock_and_invalid_age_horizon_are_rejected()
    {
        Reject(Current with { NowUtc = default }, VolumeObservation, [FolderObservation]);
        Reject(Current with { LastClockUtc = default }, VolumeObservation, [FolderObservation]);
        Reject(Current with { LastClockUtc = Now.AddTicks(1) }, VolumeObservation, [FolderObservation]);
        Reject(Current with { NowUtc = Now.ToOffset(TimeSpan.FromHours(1)) }, VolumeObservation, [FolderObservation]);
        Reject(Current with { LastClockUtc = Now.ToOffset(TimeSpan.FromHours(1)) }, VolumeObservation, [FolderObservation]);
        Reject(Current with { MaximumEvidenceAge = TimeSpan.Zero }, VolumeObservation, [FolderObservation]);
        Reject(Current with { MaximumEvidenceAge = TimeSpan.FromTicks(-1) }, VolumeObservation, [FolderObservation]);
        Reject(Current with { MaximumEvidenceAge = TimeSpan.FromMinutes(10).Add(TimeSpan.FromTicks(1)) }, VolumeObservation, [FolderObservation]);
    }

    private static void Reject(Review.ReviewContext? context, Review.VolumeEvidence? volume,
        IReadOnlyList<Review.FolderEvidence?>? folders) => Assert.Equal(Review.Result.Rejected, Review.Evaluate(context, volume, folders));
}
