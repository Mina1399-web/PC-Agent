using System.Security.Cryptography;
using System.Text.Json;
using HostAgent.Infrastructure.Security;

namespace HostAgent.Infrastructure.Administration;

/// <summary>
/// Parses the closed preflight projection envelope from the exact captured Service/Helper bytes. The envelope
/// carries the source identity and canonical policy binding that the legacy configuration payloads do not contain.
/// </summary>
internal static class InstallerProjectionPairParser
{
    private static readonly string[] PropertyNames =
    [
        "schemaVersion", "sourceProductCode", "serviceBinarySha256", "helperBinarySha256",
        "policyGeneration", "canonicalPolicyPayloadSha256", "configuration"
    ];

    public static InstallerProjectionPairSnapshot Capture(
        ReadOnlyMemory<byte> serviceBytes,
        ReadOnlyMemory<byte> helperBytes)
    {
        var service = Parse(serviceBytes.Span, isService: true);
        var helper = Parse(helperBytes.Span, isService: false);
        if (service.SchemaVersion != helper.SchemaVersion || service.SourceIdentity != helper.SourceIdentity ||
            service.PolicyGeneration != helper.PolicyGeneration ||
            service.CanonicalPolicyPayloadSha256 != helper.CanonicalPolicyPayloadSha256 ||
            service.Mode != helper.Mode || service.ReadOnly != helper.ReadOnly || service.KillSwitch != helper.KillSwitch)
            throw InvalidProjection();

        return InstallerProjectionPairSnapshot.BothPresentValidated(service, helper);
    }

    private static InstallerParsedProjection Parse(ReadOnlySpan<byte> bytes, bool isService)
    {
        if (bytes.Length is < 2 or > 16_384)
            throw InvalidProjection();

        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 10 });
            var root = document.RootElement;
            var properties = root.EnumerateObject().ToArray();
            if (root.ValueKind != JsonValueKind.Object || properties.Length != PropertyNames.Length ||
                !properties.Select(static property => property.Name).SequenceEqual(PropertyNames, StringComparer.Ordinal))
                throw InvalidProjection();

            var schema = root.GetProperty("schemaVersion");
            if (schema.ValueKind != JsonValueKind.Number || !schema.TryGetByte(out var schemaVersion) || schemaVersion != 1)
                throw InvalidProjection();
            var productCodeText = root.GetProperty("sourceProductCode").GetString();
            if (productCodeText is null || !Guid.TryParseExact(productCodeText, "D", out var productCode) ||
                productCode == Guid.Empty || productCode.ToString("D").ToUpperInvariant() != productCodeText)
                throw InvalidProjection();
            var identity = new InstallerBinaryIdentity(productCode,
                RequiredHash(root, "serviceBinarySha256"), RequiredHash(root, "helperBinarySha256"));
            if (!PolicyGenerationJournalV2PreflightCodec.ValidIdentity(identity))
                throw InvalidProjection();

            ulong? generation = root.GetProperty("policyGeneration").ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.Number when root.GetProperty("policyGeneration").TryGetUInt64(out var value) && value > 0 => value,
                _ => throw InvalidProjection()
            };
            var payloadHash = RequiredHash(root, "canonicalPolicyPayloadSha256");
            var configuration = root.GetProperty("configuration");
            if (configuration.ValueKind != JsonValueKind.Object)
                throw InvalidProjection();

            var configurationBytes = System.Text.Encoding.UTF8.GetBytes(configuration.GetRawText());
            OperatingMode mode;
            bool readOnly;
            bool killSwitch;
            if (isService)
            {
                var parsed = ServiceConfiguration.Parse(configurationBytes);
                mode = parsed.Mode;
                readOnly = parsed.ReadOnly;
                killSwitch = parsed.KillSwitch;
            }
            else
            {
                var parsed = HelperConfiguration.Parse(configurationBytes);
                mode = parsed.Shadow ? OperatingMode.Shadow : OperatingMode.Confirmation;
                readOnly = parsed.ReadOnly;
                killSwitch = parsed.KillSwitch;
            }

            return new InstallerParsedProjection(schemaVersion, identity, generation, payloadHash,
                mode, readOnly, killSwitch, Convert.ToHexString(SHA256.HashData(bytes)));
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or ArgumentException or InvalidDataException)
        {
            throw InvalidProjection();
        }
    }

    private static string RequiredHash(JsonElement root, string name)
    {
        var value = root.GetProperty(name);
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return PolicyGenerationJournalV2Validator.IsSha256(text) ? text! : throw InvalidProjection();
    }

    private static InvalidDataException InvalidProjection() => new("policy_generation_projection_pair_invalid");
}
