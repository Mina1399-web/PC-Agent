using HostAgent.Core.Models.Security;
using Microsoft.Win32;

namespace HostAgent.Infrastructure.Collectors;

public sealed record SecureBootStatus(
    string Source, DateTimeOffset ObservedAtUtc, string State, string? Reason,
    bool? Enabled, bool? Capable);

public sealed class WindowsSecureBootStatusReader
{
    public const string Source = SecureBootStatusEvidence.RegistrySource;
    private const string StatePath = @"SYSTEM\CurrentControlSet\Control\SecureBoot\State";

    public SecureBootStatus Read(DateTimeOffset observedAtUtc)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(StatePath, writable: false);
            if (key is null)
                return Unavailable(observedAtUtc, "status_source_missing");

            var enabled = ReadBoolean(key.GetValue("UEFISecureBootEnabled"));
            var capable = ReadBoolean(key.GetValue("UEFISecureBootCapable"));
            if (enabled is null && capable is null)
                return Unavailable(observedAtUtc, "status_value_missing");

            return new(Source, observedAtUtc, "available", null, enabled, capable);
        }
        catch (UnauthorizedAccessException)
        {
            return Unavailable(observedAtUtc, "access_denied");
        }
        catch (System.Security.SecurityException)
        {
            return Unavailable(observedAtUtc, "access_denied");
        }
        catch (IOException)
        {
            return Unavailable(observedAtUtc, "status_query_failed");
        }
        catch (InvalidDataException error)
        {
            return Unavailable(observedAtUtc, error.Message);
        }
    }

    internal static SecureBootStatus Project(
        object? enabledValue, object? capableValue, DateTimeOffset observedAtUtc)
    {
        var enabled = ReadBoolean(enabledValue);
        var capable = ReadBoolean(capableValue);
        return enabled is null && capable is null
            ? Unavailable(observedAtUtc, "status_value_missing")
            : new(Source, observedAtUtc, "available", null, enabled, capable);
    }

    private static bool? ReadBoolean(object? value) => value switch
    {
        int number when number is 0 or 1 => number == 1,
        long number when number is 0 or 1 => number == 1,
        byte number when number is 0 or 1 => number == 1,
        string text when text is "0" or "1" => text == "1",
        _ => null
    };

    private static SecureBootStatus Unavailable(DateTimeOffset observedAtUtc, string reason) =>
        new(Source, observedAtUtc, "unavailable", reason, null, null);
}
