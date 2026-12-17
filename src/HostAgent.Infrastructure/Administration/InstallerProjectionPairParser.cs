using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using HostAgent.Core.Models.Remediation;
using HostAgent.Infrastructure.Pipes;
using HostAgent.Infrastructure.Security;

namespace HostAgent.Infrastructure.Administration;

/// <summary>
/// Parses the exact flat service.json/helper.json configuration formats. Source product and binary identity is
/// supplied separately from the captured files. The resulting canonical policy payload is derived from every
/// policy-bearing parsed value; raw hashes always cover the original file bytes.
/// </summary>
internal static class InstallerProjectionPairParser
{
    private const byte FlatConfigurationSchemaVersion = 1;

    public static InstallerProjectionPairSnapshot Capture(
        ReadOnlyMemory<byte> serviceBytes,
        ReadOnlyMemory<byte> helperBytes,
        InstallerBinaryIdentity sourceIdentity)
    {
        ArgumentNullException.ThrowIfNull(sourceIdentity);
        if (serviceBytes.Length is < 1 or > 16_384 ||
            helperBytes.Length is < 1 or > HelperProtocol.MaximumFrameBytes ||
            !PolicyGenerationJournalV2PreflightCodec.ValidIdentity(sourceIdentity))
            throw InvalidProjection();

        try
        {
            var service = ServiceConfiguration.Parse(serviceBytes.ToArray());
            var helper = HelperConfiguration.Parse(helperBytes.ToArray());
            var serviceProjection = new InstallerParsedProjection(
                FlatConfigurationSchemaVersion,
                InstallerProjectionKind.Service,
                sourceIdentity,
                new InstallerServicePolicyProjection(
                    service.Mode,
                    service.ReadOnly,
                    service.KillSwitch,
                    service.CollectionIntervalSeconds,
                    service.HeartbeatIntervalSeconds,
                    service.RequestTimeoutSeconds,
                    service.EnablePushover,
                    service.EnableHeartbeat,
                    service.EnableNetworkProbes),
                null,
                Convert.ToHexString(SHA256.HashData(serviceBytes.Span)));
            var helperProjection = new InstallerParsedProjection(
                FlatConfigurationSchemaVersion,
                InstallerProjectionKind.Helper,
                sourceIdentity,
                null,
                new InstallerHelperPolicyProjection(
                    helper.ReadOnly,
                    helper.Shadow,
                    helper.KillSwitch,
                    helper.ExecutionTimeoutSeconds,
                    helper.Services.Select(static item => new InstallerHelperServiceRegistration(
                        item.Id,
                        item.ServiceName,
                        item.EnabledOperations.Distinct().Select(static operation => operation.ToString())
                            .Order(StringComparer.Ordinal).ToImmutableArray()))
                        .OrderBy(static item => item.Id, StringComparer.Ordinal).ToImmutableArray(),
                    helper.Processes.Select(static item => new InstallerHelperProcessRegistration(
                        item.Id,
                        item.ExecutablePath,
                        item.Sha256.ToUpperInvariant(),
                        item.Enabled))
                        .OrderBy(static item => item.Id, StringComparer.Ordinal).ToImmutableArray(),
                    helper.ApproverSids.Select(static sid => new System.Security.Principal.SecurityIdentifier(sid).Value)
                        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray()),
                Convert.ToHexString(SHA256.HashData(helperBytes.Span)));

            return ValidateAndCreate(serviceProjection, helperProjection);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or
            ArgumentException or InvalidDataException or NullReferenceException)
        {
            throw InvalidProjection();
        }
    }

    internal static InstallerProjectionPairSnapshot ValidateAndCreate(
        InstallerParsedProjection service,
        InstallerParsedProjection helper)
    {
        if (service.SchemaVersion != FlatConfigurationSchemaVersion ||
            helper.SchemaVersion != FlatConfigurationSchemaVersion ||
            service.Kind != InstallerProjectionKind.Service || helper.Kind != InstallerProjectionKind.Helper ||
            service.SourceIdentity != helper.SourceIdentity ||
            !PolicyGenerationJournalV2PreflightCodec.ValidIdentity(service.SourceIdentity) ||
            service.Service is not { } servicePolicy || service.Helper is not null ||
            helper.Helper is not { } helperPolicy || helper.Service is not null ||
            !PolicyGenerationJournalV2Validator.IsSha256(service.RawFileSha256) ||
            !PolicyGenerationJournalV2Validator.IsSha256(helper.RawFileSha256) ||
            !IsValidProjection(service) || !IsValidProjection(helper) ||
            !ValidModePair(servicePolicy, helperPolicy))
            throw InvalidProjection();

        return InstallerProjectionPairSnapshot.BothPresentValidated(
            service,
            helper,
            WriteCanonicalPolicy(servicePolicy, helperPolicy));
    }

    internal static bool IsValidProjection(InstallerParsedProjection projection)
    {
        if (projection.SchemaVersion != FlatConfigurationSchemaVersion ||
            !PolicyGenerationJournalV2PreflightCodec.ValidIdentity(projection.SourceIdentity) ||
            !PolicyGenerationJournalV2Validator.IsSha256(projection.RawFileSha256))
            return false;

        if (projection.Kind == InstallerProjectionKind.Service)
        {
            return projection.Service is { } service && projection.Helper is null &&
                Enum.IsDefined(service.Mode) &&
                service.CollectionIntervalSeconds is >= 5 and <= 3600 &&
                service.HeartbeatIntervalSeconds is >= 30 and <= 3600 &&
                service.RequestTimeoutSeconds is >= 1 and <= 30;
        }

        if (projection.Kind != InstallerProjectionKind.Helper || projection.Helper is not { } helper || projection.Service is not null ||
            helper.ExecutionTimeoutSeconds is < 1 or > 30 || helper.Services.IsDefault || helper.Services.Length > 64 ||
            helper.Processes.IsDefault || helper.Processes.Length > 64 || helper.ApproverSids.IsDefault || helper.ApproverSids.Length > 16)
            return false;

        try
        {
            var serviceRegistrations = helper.Services.Select(static registration => new ServiceRegistration(
                registration.Id,
                registration.ServiceName,
                registration.EnabledOperations.Select(static operation =>
                {
                    if (!Enum.TryParse<HelperOperation>(operation, false, out var parsed) ||
                        !Enum.IsDefined(parsed) || parsed == HelperOperation.TerminateProcess || parsed.ToString() != operation)
                        throw InvalidProjection();
                    return parsed;
                }).ToArray())).ToArray();
            var processRegistrations = helper.Processes.Select(static registration => new ProcessRegistration(
                registration.Id, registration.ExecutablePath, registration.Sha256, registration.Enabled)).ToArray();
            _ = new HelperAllowlist(serviceRegistrations, processRegistrations);
            foreach (var sid in helper.ApproverSids)
                _ = new System.Security.Principal.SecurityIdentifier(sid);
            return true;
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or FormatException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool ValidModePair(
        InstallerServicePolicyProjection service,
        InstallerHelperPolicyProjection helper) =>
        service.KillSwitch == helper.KillSwitch &&
        (service.Mode, service.ReadOnly, helper.Shadow, helper.ReadOnly) switch
        {
            (OperatingMode.Shadow, true, true, true) => true,
            (OperatingMode.Confirmation, false, false, false) => true,
            _ => false
        };

    private static byte[] WriteCanonicalPolicy(
        InstallerServicePolicyProjection service,
        InstallerHelperPolicyProjection helper)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", FlatConfigurationSchemaVersion);
            writer.WriteStartObject("service");
            writer.WriteString("mode", service.Mode.ToString());
            writer.WriteBoolean("readOnly", service.ReadOnly);
            writer.WriteBoolean("killSwitch", service.KillSwitch);
            writer.WriteNumber("collectionIntervalSeconds", service.CollectionIntervalSeconds);
            writer.WriteNumber("heartbeatIntervalSeconds", service.HeartbeatIntervalSeconds);
            writer.WriteNumber("requestTimeoutSeconds", service.RequestTimeoutSeconds);
            writer.WriteBoolean("enablePushover", service.EnablePushover);
            writer.WriteBoolean("enableHeartbeat", service.EnableHeartbeat);
            writer.WriteBoolean("enableNetworkProbes", service.EnableNetworkProbes);
            writer.WriteEndObject();

            writer.WriteStartObject("helper");
            writer.WriteBoolean("readOnly", helper.ReadOnly);
            writer.WriteBoolean("shadow", helper.Shadow);
            writer.WriteBoolean("killSwitch", helper.KillSwitch);
            writer.WriteNumber("executionTimeoutSeconds", helper.ExecutionTimeoutSeconds);
            writer.WriteStartArray("services");
            foreach (var registration in helper.Services)
            {
                writer.WriteStartObject();
                writer.WriteString("id", registration.Id);
                writer.WriteString("serviceName", registration.ServiceName);
                writer.WriteStartArray("enabledOperations");
                foreach (var operation in registration.EnabledOperations.Order(StringComparer.Ordinal))
                    writer.WriteStringValue(operation);
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartArray("processes");
            foreach (var registration in helper.Processes)
            {
                writer.WriteStartObject();
                writer.WriteString("id", registration.Id);
                writer.WriteString("executablePath", registration.ExecutablePath);
                writer.WriteString("sha256", registration.Sha256);
                writer.WriteBoolean("enabled", registration.Enabled);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartArray("approverSids");
            foreach (var sid in helper.ApproverSids.Order(StringComparer.Ordinal))
                writer.WriteStringValue(sid);
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    private static InvalidDataException InvalidProjection() => new("policy_generation_projection_pair_invalid");
}
