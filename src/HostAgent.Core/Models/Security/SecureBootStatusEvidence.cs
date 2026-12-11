namespace HostAgent.Core.Models.Security;

/// <summary>A bounded, timestamped projection of the existing Secure Boot status snapshot.</summary>
public sealed record SecureBootStatusEvidence(
    string Source,
    string State,
    DateTimeOffset? ObservedAtUtc,
    string? Reason,
    bool? Enabled,
    bool? Capable)
{
    public const string RegistrySource = @"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State";
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(15);
}
