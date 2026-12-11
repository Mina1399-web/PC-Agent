namespace HostAgent.Core.Models.Security;

/// <summary>A bounded, timestamped row from the existing cached local firewall posture sample.</summary>
public sealed record FirewallPostureEvidence(
    string Source,
    string Scope,
    string State,
    string? Reason,
    DateTimeOffset? ObservedAtUtc,
    int? ActiveProfileMask,
    string Profile,
    string ProfileState,
    string? ProfileReason,
    bool? LocalEnabled)
{
    public const string LocalSettingsSource = "windows_firewall_inetfwpolicy2";
    public const string LocalSettingsScope = "local_settings";
    public const int KnownProfileMask = 0x7;
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(15);

    public static int? ProfileFlag(string? profile) => profile switch
    {
        "domain" => 0x1,
        "private" => 0x2,
        "public" => 0x4,
        _ => null
    };
}
