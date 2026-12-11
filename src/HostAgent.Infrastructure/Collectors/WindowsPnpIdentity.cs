using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace HostAgent.Infrastructure.Collectors;

internal static class WindowsPnpIdentity
{
    private const int KeyLength = 32;
    private const int DisplayedDigestLength = 16;
    private static readonly byte[] Domain = Encoding.UTF8.GetBytes("HostAgent.PnP.DeviceIdentity.v1\0");
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static string? SelectName(string? friendlyName, string? deviceDescription) =>
        SanitizeName(friendlyName) ?? SanitizeName(deviceDescription);

    internal static string? SanitizeName(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;

        var result = new StringBuilder(Math.Min(value.Length, 128));
        var pendingSpace = false;
        var runeCount = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            var separator = Rune.IsWhiteSpace(rune) || category is UnicodeCategory.Control or
                UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
            if (separator)
            {
                if (result.Length > 0) pendingSpace = true;
                continue;
            }

            if (pendingSpace && runeCount < 128)
            {
                result.Append(' ');
                runeCount++;
            }
            pendingSpace = false;
            if (runeCount >= 128) break;
            result.Append(rune.ToString());
            runeCount++;
        }

        return result.Length == 0 ? null : result.ToString();
    }

    internal static string? CreateReference(ReadOnlySpan<byte> key, string? instanceId)
    {
        if (key.Length != KeyLength || string.IsNullOrEmpty(instanceId)) return null;

        byte[]? idBytes = null;
        byte[]? input = null;
        byte[]? digest = null;
        try
        {
            idBytes = StrictUtf8.GetBytes(instanceId);
            input = new byte[Domain.Length + idBytes.Length];
            Domain.CopyTo(input, 0);
            idBytes.CopyTo(input, Domain.Length);
            digest = HMACSHA256.HashData(key, input);
            return "pnp-" + Convert.ToHexString(digest.AsSpan(0, DisplayedDigestLength)).ToLowerInvariant();
        }
        catch (EncoderFallbackException)
        {
            return null;
        }
        finally
        {
            if (idBytes is not null) CryptographicOperations.ZeroMemory(idBytes);
            if (input is not null) CryptographicOperations.ZeroMemory(input);
            if (digest is not null) CryptographicOperations.ZeroMemory(digest);
        }
    }
}
