using System.Text;
using HostAgent.NotificationCenter.Models;

namespace HostAgent.NotificationCenter.Persistence;

public sealed record NotificationPreferenceTarget(string TargetId)
{
    public const int MaxTargetIdUtf8Bytes = 256;

    public static bool IsValid(string? targetId) =>
        !string.IsNullOrWhiteSpace(targetId) &&
        targetId.Length <= MaxTargetIdUtf8Bytes &&
        !targetId.Any(char.IsControl) &&
        IsStrictUtf8WithinLimit(targetId);

    private static bool IsStrictUtf8WithinLimit(string value)
    {
        try { return new UTF8Encoding(false, true).GetByteCount(value) <= MaxTargetIdUtf8Bytes; }
        catch (EncoderFallbackException) { return false; }
    }
}

public enum NotificationPreferenceStoreReadStatus
{
    Available,
    Missing,
    Corrupt,
    Denied,
    Uncertain,
    Unavailable
}

public enum NotificationPreferenceStoreCasStatus
{
    Committed,
    Conflict,
    Missing,
    Denied,
    Unavailable,
    Uncertain
}

public sealed record NotificationPreferenceRecord(
    NotificationPreferenceTarget Target,
    long Revision,
    ReadOnlyMemory<byte> Bytes);

public sealed record NotificationPreferenceStoreReadResult(
    NotificationPreferenceStoreReadStatus Status,
    NotificationPreferenceRecord? Record,
    string Code);

public sealed record NotificationPreferenceStoreCasResult(
    NotificationPreferenceStoreCasStatus Status,
    NotificationPreferenceRecord? Current,
    string Code);

public interface INotificationPreferenceStore
{
    Task<NotificationPreferenceStoreReadResult> ReadAsync(
        NotificationPreferenceTarget target,
        CancellationToken cancellationToken = default);

    Task<NotificationPreferenceStoreCasResult> CompareExchangeAsync(
        NotificationPreferenceTarget target,
        long expectedRevision,
        ReadOnlyMemory<byte> proposedBytes,
        CancellationToken cancellationToken = default);
}

public sealed record NotificationPreferenceLoadResult(
    bool Succeeded,
    string Code,
    NotificationPreferenceTarget? Target,
    long? Revision,
    NotificationPreferences? Preferences,
    NotificationPreferences EffectivePreferences);

public sealed record NotificationPreferenceCommitResult(
    bool Succeeded,
    string Code,
    NotificationPreferences EffectivePreferences);

public sealed record NotificationPreferencesEncodeResult(
    bool Succeeded,
    string Code,
    ReadOnlyMemory<byte> Bytes,
    IReadOnlyList<string> Issues);

public sealed record NotificationPreferencesDecodeResult(
    bool Succeeded,
    string Code,
    NotificationPreferences? Preferences,
    IReadOnlyList<string> Issues);

public sealed record NotificationPreferencesCommitRequest(
    NotificationPreferenceTarget Target,
    long ExpectedRevision,
    NotificationPreferences ProposedPreferences);

public sealed record NotificationPreferencesCommitConfirmation(
    NotificationPreferenceTarget Target,
    long ExpectedRevision,
    ReadOnlyMemory<byte> ProposedBytes,
    bool Confirmed);
