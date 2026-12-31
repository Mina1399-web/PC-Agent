using System.Collections.Immutable;
using System.IO;

namespace HostAgent.Infrastructure.Administration;

// Internal observations from a read-only handle provider. No path, ACL principals or
// content are exposed by the result. The observations themselves are not authority.
internal sealed record PolicyDiagnosticObjectStamp(
    uint VolumeSerial, ulong FileId, FileAttributes Attributes,
    ulong Length, long LastWriteTicks, string? SecurityDescriptorSha256);

internal sealed record PolicyDiagnosticHandleSet(
    ImmutableArray<PolicyDiagnosticObjectStamp> Ancestors,
    PolicyDiagnosticObjectStamp ServiceDirectory, PolicyDiagnosticObjectStamp HelperDirectory,
    PolicyDiagnosticObjectStamp Service, PolicyDiagnosticObjectStamp Helper,
    PolicyDiagnosticObjectStamp Identity, PolicyDiagnosticObjectStamp Journal);

internal sealed record PolicyDiagnosticHandleCapture(
    PolicyDiagnosticHandleSet Before, PolicyDiagnosticHandleSet After,
    PolicyDiagnosticCapturedContent Content);

// Marker metadata is available only from the dedicated native capture. A null marker
// means proven absent; a null capture means unavailable. No credential or policy authority.
internal sealed record HelperProtectedPolicyCapture(PolicyDiagnosticHandleCapture Capture,
    PolicyDiagnosticObjectStamp? Marker);

internal enum PolicyDiagnosticStableContentStatus { CaptureUnverified, ContentRejected, StableContent }

internal sealed record PolicyDiagnosticStableContentResult(
    PolicyDiagnosticStableContentStatus Status, PolicyDiagnosticContentResult? Content = null);

// Pure second-stage validation. The native provider must still establish exact path,
// trusted ACL/owner, no-follow handles and independent installed identity/quiescence.
// This result never authorizes a live action.
internal static class PolicyDiagnosticStableCaptureValidator
{
    internal static PolicyDiagnosticStableContentResult ValidateFresh(
        PolicyDiagnosticHandleCapture first, PolicyDiagnosticHandleCapture second,
        InstallerBinaryIdentity expectedInstalledIdentity) =>
        Validate(first, second, expectedInstalledIdentity, expectedActiveGeneration: null);

    internal static PolicyDiagnosticStableContentResult ValidateActive(
        PolicyDiagnosticHandleCapture first, PolicyDiagnosticHandleCapture second,
        InstallerBinaryIdentity expectedInstalledIdentity, ulong expectedActiveGeneration) =>
        Validate(first, second, expectedInstalledIdentity, expectedActiveGeneration);

    internal static PolicyDiagnosticStableContentResult ValidateUpgraded(
        PolicyDiagnosticHandleCapture first, PolicyDiagnosticHandleCapture second,
        InstallerBinaryIdentity expectedInstalledIdentity, InstallerBinaryIdentity expectedPriorIdentity) =>
        Validate(first, second, expectedInstalledIdentity, expectedActiveGeneration: null, expectedPriorIdentity: expectedPriorIdentity);

    private static PolicyDiagnosticStableContentResult Validate(
        PolicyDiagnosticHandleCapture first, PolicyDiagnosticHandleCapture second,
        InstallerBinaryIdentity expectedInstalledIdentity, ulong? expectedActiveGeneration,
        InstallerBinaryIdentity? expectedPriorIdentity = null)
    {
        if (!Valid(first) || !Valid(second) || !Same(first.Before, second.Before))
            return new(PolicyDiagnosticStableContentStatus.CaptureUnverified);
        var content = expectedPriorIdentity is not null
            ? PolicyDiagnosticContentValidator.ValidateUpgraded(first.Content, second.Content,
                expectedInstalledIdentity, expectedPriorIdentity)
            : expectedActiveGeneration is ulong generation
            ? PolicyDiagnosticContentValidator.ValidateActive(first.Content, second.Content,
                expectedInstalledIdentity, generation)
            : PolicyDiagnosticContentValidator.ValidateFresh(first.Content, second.Content, expectedInstalledIdentity);
        var accepted = expectedPriorIdentity is not null ? PolicyDiagnosticContentStatus.ValidUpgradedContent
            : expectedActiveGeneration is null
            ? PolicyDiagnosticContentStatus.ValidFreshContent : PolicyDiagnosticContentStatus.ValidActiveContent;
        return new(content.Status == accepted
            ? PolicyDiagnosticStableContentStatus.StableContent
            : PolicyDiagnosticStableContentStatus.ContentRejected, content);
    }

    // Same native evidence contract as existing diagnostic validation, plus exact byte equality.
    internal static bool CapturesMatch(PolicyDiagnosticHandleCapture first, PolicyDiagnosticHandleCapture second) =>
        Valid(first) && Valid(second) && Same(first.Before, second.Before) &&
        first.Content.Service.AsSpan().SequenceEqual(second.Content.Service.AsSpan()) &&
        first.Content.Helper.AsSpan().SequenceEqual(second.Content.Helper.AsSpan()) &&
        first.Content.Identity.AsSpan().SequenceEqual(second.Content.Identity.AsSpan()) &&
        first.Content.Journal.AsSpan().SequenceEqual(second.Content.Journal.AsSpan());
    internal static bool HelperCapturesMatch(HelperProtectedPolicyCapture first, HelperProtectedPolicyCapture second) =>
        first is not null && second is not null &&
        Valid(first.Capture, PolicyGenerationJournalV2Codec.MaximumJournalBytes) &&
        Valid(second.Capture, PolicyGenerationJournalV2Codec.MaximumJournalBytes) &&
        Same(first.Capture.Before, second.Capture.Before) &&
        first.Capture.Content.Service.AsSpan().SequenceEqual(second.Capture.Content.Service.AsSpan()) &&
        first.Capture.Content.Helper.AsSpan().SequenceEqual(second.Capture.Content.Helper.AsSpan()) &&
        first.Capture.Content.Identity.AsSpan().SequenceEqual(second.Capture.Content.Identity.AsSpan()) &&
        first.Capture.Content.Journal.AsSpan().SequenceEqual(second.Capture.Content.Journal.AsSpan()) &&
        ValidMarker(first) && ValidMarker(second) && first.Marker == second.Marker;

    private static bool ValidMarker(HelperProtectedPolicyCapture value)
    {
        if (value.Marker is not { } marker) return true;
        var set = value.Capture.Before;
        return ValidStamp(marker, directory:false, requireAcl:true) &&
            marker.VolumeSerial == set.HelperDirectory.VolumeSerial &&
            !set.Ancestors.Add(set.ServiceDirectory).Add(set.HelperDirectory)
                .Add(set.Service).Add(set.Helper).Add(set.Identity).Add(set.Journal)
                .Any(x => x.VolumeSerial == marker.VolumeSerial && x.FileId == marker.FileId);
    }

    private static bool Valid(PolicyDiagnosticHandleCapture capture, int journalLimit = 16_384)
    {
        var set = capture.Before;
        if (set.Ancestors.IsDefaultOrEmpty || set.Ancestors.Length > 16 ||
            !Same(set, capture.After) ||
            !set.Ancestors.All(stamp => ValidStamp(stamp, directory: true, requireAcl: false)) ||
            !ValidStamp(set.ServiceDirectory, directory: true, requireAcl: true) ||
            !ValidStamp(set.HelperDirectory, directory: true, requireAcl: true))
            return false;

        var objects = set.Ancestors.Add(set.ServiceDirectory).Add(set.HelperDirectory)
            .Add(set.Service).Add(set.Helper).Add(set.Identity).Add(set.Journal);
        if (objects.Select(x => (x.VolumeSerial, x.FileId)).Distinct().Count() != objects.Length ||
            objects.Any(x => x.VolumeSerial != set.ServiceDirectory.VolumeSerial))
            return false;

        return ValidFile(set.Service, capture.Content.Service, 16_384) &&
            ValidFile(set.Helper, capture.Content.Helper, 16_384) &&
            ValidFile(set.Identity, capture.Content.Identity, 2048) &&
            ValidFile(set.Journal, capture.Content.Journal, journalLimit);
    }

    private static bool ValidStamp(PolicyDiagnosticObjectStamp stamp, bool directory, bool requireAcl) =>
        stamp.FileId != 0 && stamp.VolumeSerial != 0 &&
        (stamp.Attributes & FileAttributes.ReparsePoint) == 0 &&
        ((stamp.Attributes & FileAttributes.Directory) != 0) == directory &&
        (!requireAcl || PolicyGenerationJournalV2Validator.IsSha256(stamp.SecurityDescriptorSha256));

    private static bool ValidFile(PolicyDiagnosticObjectStamp stamp, ImmutableArray<byte> bytes, int limit) =>
        ValidStamp(stamp, directory: false, requireAcl: true) && !bytes.IsDefaultOrEmpty &&
        bytes.Length <= limit && stamp.Length == (ulong)bytes.Length;

    private static bool Same(PolicyDiagnosticHandleSet first, PolicyDiagnosticHandleSet second) =>
        !first.Ancestors.IsDefault && !second.Ancestors.IsDefault &&
        first.Ancestors.AsSpan().SequenceEqual(second.Ancestors.AsSpan()) &&
        first.ServiceDirectory == second.ServiceDirectory && first.HelperDirectory == second.HelperDirectory &&
        first.Service == second.Service && first.Helper == second.Helper &&
        first.Identity == second.Identity && first.Journal == second.Journal;
}
