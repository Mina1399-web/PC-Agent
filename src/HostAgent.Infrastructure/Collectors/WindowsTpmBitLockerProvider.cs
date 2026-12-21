using System.Management;

namespace HostAgent.Infrastructure.Collectors;

internal interface IWindowsTpmBitLockerProvider
{
    IReadOnlyList<TpmStatusProperties> ReadTpm();
    (IReadOnlyList<BitLockerVolumeProperties> Volumes, bool Truncated) ReadBitLocker(int maximumVolumes);
}

internal sealed class WindowsTpmBitLockerProvider : IWindowsTpmBitLockerProvider
{
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(3);

    public IReadOnlyList<TpmStatusProperties> ReadTpm()
    {
        using var search = new ManagementObjectSearcher(
            @"\\.\root\CIMV2\Security\MicrosoftTpm",
            "SELECT IsEnabled_InitialValue, IsActivated_InitialValue, IsOwned_InitialValue, SpecVersion FROM Win32_Tpm",
            new System.Management.EnumerationOptions { Timeout = QueryTimeout, ReturnImmediately = true, Rewindable = false });
        using var results = search.Get();
        var rows = new List<TpmStatusProperties>(2);
        foreach (ManagementObject item in results)
        {
            using (item)
            {
                rows.Add(new(item["IsEnabled_InitialValue"], item["IsActivated_InitialValue"],
                    item["IsOwned_InitialValue"], item["SpecVersion"]));
                if (rows.Count == 2) break;
            }
        }
        return rows;
    }

    public (IReadOnlyList<BitLockerVolumeProperties> Volumes, bool Truncated) ReadBitLocker(int maximumVolumes)
    {
        using var search = new ManagementObjectSearcher(
            @"\\.\root\CIMV2\Security\MicrosoftVolumeEncryption",
            "SELECT DriveLetter FROM Win32_EncryptableVolume",
            new System.Management.EnumerationOptions { Timeout = QueryTimeout, ReturnImmediately = true, Rewindable = false });
        using var results = search.Get();
        var rows = new List<BitLockerVolumeProperties>();
        var truncated = false;
        foreach (ManagementObject volume in results)
        {
            using (volume)
            {
                if (rows.Count >= maximumVolumes) { truncated = true; break; }
                var driveLetter = ReadDriveLetter(volume["DriveLetter"]);
                try
                {
                    using var protection = volume.InvokeMethod("GetProtectionStatus", null,
                        new InvokeMethodOptions { Timeout = QueryTimeout });
                    using var conversionInput = volume.GetMethodParameters("GetConversionStatus");
                    conversionInput["PrecisionFactor"] = 0u;
                    using var conversion = volume.InvokeMethod("GetConversionStatus", conversionInput,
                        new InvokeMethodOptions { Timeout = QueryTimeout });
                    rows.Add(new(driveLetter, ReadUInt32(protection?["ReturnValue"]),
                        ReadUInt32(protection?["ProtectionStatus"]), ReadUInt32(conversion?["ReturnValue"]),
                        ReadUInt32(conversion?["ConversionStatus"]), ReadUInt32(conversion?["EncryptionPercentage"])));
                }
                catch (Exception error) when (WindowsTpmBitLockerStatusReader.IsReadFailure(error))
                {
                    rows.Add(new(driveLetter, null, null, null, null, null,
                        WindowsTpmBitLockerStatusReader.FailureReason(error)));
                }
            }
        }
        return (rows, truncated);
    }

    private static uint? ReadUInt32(object? value) => value switch
    {
        uint number => number,
        ushort number => number,
        byte number => number,
        int number when number >= 0 => (uint)number,
        long number when number is >= 0 and <= uint.MaxValue => (uint)number,
        _ => null
    };

    private static string? ReadDriveLetter(object? value) => value is string text && text.Length == 2
        && char.IsAsciiLetter(text[0]) && text[1] == ':' ? char.ToUpperInvariant(text[0]) + ":" : null;
}
