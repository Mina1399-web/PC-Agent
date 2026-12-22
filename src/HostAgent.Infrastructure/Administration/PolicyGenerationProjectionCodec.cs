using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using HostAgent.Core.Models.Remediation;
using HostAgent.Infrastructure.Security;

namespace HostAgent.Infrastructure.Administration;

internal sealed record PolicyGenerationProjectionBytes(
    ImmutableArray<byte> ServiceBytes,
    ImmutableArray<byte> HelperBytes,
    ImmutableArray<InstallerProjectionKind> WriteOrder);

/// <summary>Encodes and validates a planned projection pair without performing I/O.</summary>
internal static class PolicyGenerationProjectionCodec
{
    private static readonly JsonSerializerOptions ProjectionOptions = CreateOptions();

    internal static bool TryEncode(PolicyGenerationTransitionPlan plan, out PolicyGenerationProjectionBytes? projections) =>
        TryEncode(plan, existingHelperBytes: null, out projections);

    internal static bool TryEncode(
        PolicyGenerationTransitionPlan plan,
        byte[]? existingHelperBytes,
        out PolicyGenerationProjectionBytes? projections)
    {
        projections = null;
        if (plan is null || plan.Status != PolicyGenerationTransitionPlanStatus.Planned
            || plan.TargetGeneration is not > 0 || plan.Service is not { ConfigurationAvailable: true } service
            || plan.Helper is not { ConfigurationAvailable: true } helper)
            return false;

        if (!Enum.IsDefined(service.Mode) || !IsValidModePair(service, helper)) return false;
        var expectedOrder = service.Mode == OperatingMode.Shadow
            ? ImmutableArray.Create(InstallerProjectionKind.Helper, InstallerProjectionKind.Service)
            : ImmutableArray.Create(InstallerProjectionKind.Service, InstallerProjectionKind.Helper);
        var serviceOnly = plan.WriteOrder is not null &&
            plan.WriteOrder.SequenceEqual(new[] { InstallerProjectionKind.Service });
        if (plan.WriteOrder is null ||
            (!serviceOnly && !plan.WriteOrder.SequenceEqual(expectedOrder))) return false;

        try
        {
            if (serviceOnly && (existingHelperBytes is null ||
                !SameHelper(helper, HelperConfiguration.Parse(existingHelperBytes))))
                return false;
            var serviceBytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                mode = service.Mode.ToString(), service.ReadOnly, service.KillSwitch,
                service.CollectionIntervalSeconds, service.HeartbeatIntervalSeconds, service.RequestTimeoutSeconds,
                service.EnablePushover, service.EnableHeartbeat, service.EnableNetworkProbes
            }, ProjectionOptions);
            var helperBytes = serviceOnly
                ? existingHelperBytes!.ToArray()
                : JsonSerializer.SerializeToUtf8Bytes(new
                {
                    helper.ReadOnly, helper.Shadow, helper.KillSwitch, helper.ExecutionTimeoutSeconds,
                    helper.Services, helper.Processes, helper.ApproverSids
                }, ProjectionOptions);

            var parsedService = ServiceConfiguration.Parse(serviceBytes);
            var parsedHelper = HelperConfiguration.Parse(helperBytes);
            if (!SameService(service, parsedService) || !SameHelper(helper, parsedHelper)) return false;

            projections = new(serviceBytes.ToImmutableArray(), helperBytes.ToImmutableArray(), plan.WriteOrder.ToImmutableArray());
            return true;
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or JsonException or
            InvalidOperationException or NotSupportedException or NullReferenceException)
        {
            return false;
        }
    }

    private static bool IsValidModePair(ServiceConfiguration service, HelperConfiguration helper)
    {
        var shadow = service.Mode == OperatingMode.Shadow;
        return service.ReadOnly == shadow && helper.Shadow == shadow && helper.ReadOnly == shadow
            && service.KillSwitch == helper.KillSwitch;
    }

    private static bool SameService(ServiceConfiguration expected, ServiceConfiguration actual) =>
        actual.ConfigurationAvailable && expected.Mode == actual.Mode && expected.ReadOnly == actual.ReadOnly
        && expected.KillSwitch == actual.KillSwitch && expected.CollectionIntervalSeconds == actual.CollectionIntervalSeconds
        && expected.HeartbeatIntervalSeconds == actual.HeartbeatIntervalSeconds
        && expected.RequestTimeoutSeconds == actual.RequestTimeoutSeconds && expected.EnablePushover == actual.EnablePushover
        && expected.EnableHeartbeat == actual.EnableHeartbeat && expected.EnableNetworkProbes == actual.EnableNetworkProbes;

    private static bool SameHelper(HelperConfiguration expected, HelperConfiguration actual) =>
        actual.ConfigurationAvailable && expected.ReadOnly == actual.ReadOnly && expected.Shadow == actual.Shadow
        && expected.KillSwitch == actual.KillSwitch && expected.ExecutionTimeoutSeconds == actual.ExecutionTimeoutSeconds
        && expected.Services.Length == actual.Services.Length && expected.Services.Zip(actual.Services).All(pair =>
            pair.First.Id == pair.Second.Id && pair.First.ServiceName == pair.Second.ServiceName
            && pair.First.EnabledOperations.SequenceEqual(pair.Second.EnabledOperations))
        && expected.Processes.SequenceEqual(actual.Processes)
        && expected.ApproverSids.SequenceEqual(actual.ApproverSids, StringComparer.Ordinal);

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
        options.Converters.Add(new JsonStringEnumConverter<HelperOperation>(allowIntegerValues: false));
        return options;
    }
}
