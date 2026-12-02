namespace HostAgent.Core.Models.Telemetry;

public enum EvidenceFreshness
{
    Unknown,
    Current,
    Stale,
    Future
}

public sealed record EvidenceProvenance(
    string Source,
    DateTimeOffset? ObservedAtUtc,
    string Status,
    string? InvalidityReason)
{
    public TimeSpan? AgeAt(DateTimeOffset nowUtc)
    {
        if (ObservedAtUtc is not { } observedAt)
        {
            return null;
        }

        return nowUtc.ToUniversalTime() - observedAt.ToUniversalTime();
    }

    public EvidenceFreshness FreshnessAt(
        DateTimeOffset nowUtc,
        TimeSpan maximumAge)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumAge, TimeSpan.Zero);
        var age = AgeAt(nowUtc);
        if (age is null)
        {
            return EvidenceFreshness.Unknown;
        }

        if (Status is not ("available" or "partial"))
        {
            return EvidenceFreshness.Unknown;
        }

        if (age.Value < TimeSpan.Zero)
        {
            return EvidenceFreshness.Future;
        }

        return age.Value <= maximumAge
            ? EvidenceFreshness.Current
            : EvidenceFreshness.Stale;
    }
}
