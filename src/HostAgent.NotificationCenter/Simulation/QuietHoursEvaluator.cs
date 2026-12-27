using HostAgent.NotificationCenter.Models;

namespace HostAgent.NotificationCenter.Simulation;

public sealed record QuietHoursCandidate(
    TimeOnly StartLocal,
    TimeOnly EndLocal,
    string TimeZoneId)
{
    public bool IsLive => false;
}

public sealed record QuietHoursEvaluation(
    bool IsWithinQuietHours,
    bool IsLive,
    DateTimeOffset LocalInstant,
    string TimeZoneId,
    string Code);

public static class QuietHoursEvaluator
{
    public const string InsideCode = "quiet_hours_inside";
    public const string OutsideCode = "quiet_hours_outside";

    public static QuietHoursEvaluation Evaluate(
        DateTimeOffset utcNow,
        QuietHoursCandidate candidate,
        TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(timeZone);
        var local = TimeZoneInfo.ConvertTime(utcNow, timeZone);
        if (candidate.StartLocal == candidate.EndLocal)
        {
            return new(
                IsWithinQuietHours: false,
                IsLive: false,
                LocalInstant: local,
                candidate.TimeZoneId,
                SimulationCodes.QuietHoursEmpty);
        }

        var localTime = TimeOnly.FromDateTime(local.DateTime);
        var inside = candidate.StartLocal < candidate.EndLocal
            ? localTime >= candidate.StartLocal && localTime < candidate.EndLocal
            : localTime >= candidate.StartLocal || localTime < candidate.EndLocal;
        return new(
            IsWithinQuietHours: inside,
            IsLive: false,
            LocalInstant: local,
            candidate.TimeZoneId,
            inside ? InsideCode : OutsideCode);
    }

    public static bool TryResolveTimeZone(string? timeZoneId, out TimeZoneInfo? timeZone)
    {
        timeZone = null;
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            return false;
        }

        try
        {
            timeZone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
            return true;
        }
        catch (TimeZoneNotFoundException)
        {
            return false;
        }
        catch (InvalidTimeZoneException)
        {
            return false;
        }
    }
}

public static class CooldownEvaluator
{
    public static bool IsSuppressed(
        DateTimeOffset nowUtc,
        DateTimeOffset? lastAttemptUtc,
        TimeSpan cooldown)
    {
        if (!lastAttemptUtc.HasValue || cooldown <= TimeSpan.Zero)
        {
            return false;
        }

        if (nowUtc < lastAttemptUtc.Value)
        {
            return true;
        }

        return nowUtc < lastAttemptUtc.Value + cooldown;
    }
}
