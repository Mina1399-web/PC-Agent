namespace HostAgent.Core.Models.Security;

public sealed record TpmStatusEvidence(
    string Source, string State, DateTimeOffset? ObservedAtUtc, string? Reason,
    bool? Enabled, bool? Activated, bool? Owned, string? SpecVersion)
{
    public const string WmiSource = @"root\CIMV2\Security\MicrosoftTpm\Win32_Tpm";
    public const string TbsSource = "windows.tbs_device_info";
    public const string TbsVersionOnlyReason = "version_only";
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(15);
}

public sealed record BitLockerVolumeEvidence(
    string? DriveLetter, string State, string? Reason,
    int? ProtectionStatus, int? ConversionStatus, int? EncryptionPercentage);

public sealed record BitLockerStatusEvidence(
    string Source, string State, DateTimeOffset? ObservedAtUtc, string? Reason,
    IReadOnlyList<BitLockerVolumeEvidence> Volumes)
{
    public const string WmiSource = @"root\CIMV2\Security\MicrosoftVolumeEncryption\Win32_EncryptableVolume";
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(15);
}
