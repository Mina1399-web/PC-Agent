namespace HostAgent.Core.Models.Security;

/// <summary>A bounded, timestamped projection of the existing Windows Defender WMI sample.</summary>
public sealed record DefenderStatusEvidence(
    string Source,
    string State,
    DateTimeOffset? ObservedAtUtc,
    string? Reason,
    string? RunningMode,
    bool? AntimalwareServiceEnabled,
    bool? RealTimeProtectionEnabled,
    bool? OnAccessProtectionEnabled)
{
    public const string WindowsWmiSource = @"WMI root\Microsoft\Windows\Defender:MSFT_MpComputerStatus";
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(15);
}
