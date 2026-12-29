using System;

namespace HostAgent.Desktop;

internal enum LocalIncidentPresentationAckOutcome
{
    Presented,
    Rejected,
    NotVisible,
    Unavailable,
    Conflicted
}

internal sealed record LocalIncidentPresentationRequest(
    LocalIncidentNotificationCandidate Candidate,
    long Sequence);

internal sealed record LocalIncidentPresentationAcknowledgement(
    LocalIncidentPresentationAckOutcome Outcome,
    LocalIncidentNotificationCandidate? AcknowledgedCandidate,
    string? DedupIdentity,
    long AttemptSequence)
{
    internal const int MaximumDedupIdentityLength = 32;

    // Only canonical opaque nonzero GUIDs may enter session receipt history. A sink cannot
    // accidentally persist arbitrary text, paths, account identifiers or message content.
    internal static bool IsValidDedupIdentity(string? value) =>
        value is { Length: MaximumDedupIdentityLength } &&
        Guid.TryParseExact(value, "N", out var parsed) && parsed != Guid.Empty &&
        string.Equals(parsed.ToString("N"), value, StringComparison.Ordinal);

    internal bool IsExactAttemptOf(LocalIncidentPresentationRequest request) =>
        AttemptSequence == request.Sequence && AcknowledgedCandidate == request.Candidate;

    internal bool IsExactAcknowledgementOf(LocalIncidentPresentationRequest request) =>
        Outcome == LocalIncidentPresentationAckOutcome.Presented &&
        IsExactAttemptOf(request) && IsValidDedupIdentity(DedupIdentity);
}

internal interface ILocalIncidentPresentationSink
{
    LocalIncidentPresentationAcknowledgement? Present(LocalIncidentPresentationRequest request);
}

internal interface ILocalIncidentPresentationClock
{
    DateTimeOffset UtcNow { get; }
}
