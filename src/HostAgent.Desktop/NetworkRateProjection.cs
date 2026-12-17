using System;
using System.Collections.Generic;
using System.Linq;
using HostAgent.Core.Dashboard;

namespace HostAgent.Desktop;

internal static class NetworkRateProjection
{
    private const string Source = "NetworkInterface.GetIPStatistics";
    private const string IdentityScope = "managed_windows_adapter_guid_and_ipv4_index";

    internal static ViewNetworkDiagnostics Attach(ViewNetworkDiagnostics diagnostics,
        ViewNetworkRatesReport? batch, DateTimeOffset now)
    {
        var validBatch = batch is { Rows.Count: <= ViewNetworkDiagnostics.MaximumAdapterCount, OmittedCount: >= 0 }
            && batch.Source == Source && batch.IdentityScope == IdentityScope
            && batch.Status is "available" or "partial" or "unavailable" or "unknown"
            && batch.Rows.All(IsValidRow);
        var rows = validBatch ? batch!.Rows : [];
        var adapterKeys = diagnostics.Adapters.Select(AdapterKey).ToArray();
        var rateKeys = rows.Select(RateKey).ToArray();
        var adapterGuidCounts = adapterKeys.Where(key => key.HasValue).GroupBy(key => key!.Value.Id)
            .ToDictionary(group => group.Key, group => group.Count());
        var adapterIndexCounts = adapterKeys.Where(key => key.HasValue).GroupBy(key => key!.Value.Index)
            .ToDictionary(group => group.Key, group => group.Count());
        var rateGuidCounts = rateKeys.Where(key => key.HasValue).GroupBy(key => key!.Value.Id)
            .ToDictionary(group => group.Key, group => group.Count());
        var rateIndexCounts = rateKeys.Where(key => key.HasValue).GroupBy(key => key!.Value.Index)
            .ToDictionary(group => group.Key, group => group.Count());
        var projected = new List<ViewNetworkInterfaceRate>(diagnostics.Adapters.Count);
        var unavailableReason = validBatch
            ? batch!.Status == "unavailable" ? batch.Reason ?? "collector_unavailable" : "interface_identity_unavailable"
            : batch is null ? "collector_unavailable" : "invalid_sample";
        var unmatched = validBatch && rows.Count != diagnostics.Adapters.Count;

        for (var index = 0; index < diagnostics.Adapters.Count; index++)
        {
            var adapter = diagnostics.Adapters[index];
            var key = adapterKeys[index];
            var match = key is { } exact && adapterGuidCounts.GetValueOrDefault(exact.Id) == 1
                && adapterIndexCounts.GetValueOrDefault(exact.Index) == 1
                ? rows.Select((row, rowIndex) => (row, rowIndex))
                    .Where(item => rateKeys[item.rowIndex] == exact).Take(2).ToArray()
                : [];
            if (match is [{ } found] && rateGuidCounts.GetValueOrDefault(key!.Value.Id) == 1
                && rateIndexCounts.GetValueOrDefault(key.Value.Index) == 1)
            {
                var rate = found.row;
                projected.Add(new(rate.Name, rate.Status, rate.AtUtc, rate.Interval,
                    rate.ReceivedBytesPerSecond, rate.SentBytesPerSecond, rate.Reason)
                {
                    AdapterId = rate.AdapterId,
                    InterfaceIndex = rate.InterfaceIndex
                });
            }
            else
            {
                unmatched = true;
                projected.Add(new(null, adapter.Status, validBatch ? batch!.ObservedAtUtc : now,
                    null, null, null, unavailableReason)
                {
                    AdapterId = adapter.AdapterId,
                    InterfaceIndex = adapter.InterfaceIndex
                });
            }
        }

        var state = validBatch
            ? new ViewDataState(Source, batch!.ObservedAtUtc,
                unmatched && batch.Status == "available" ? "partial" : batch.Status,
                batch.Reason ?? (unmatched ? "interface_identity_unavailable" : null))
            : new ViewDataState(Source, now, "unavailable", unavailableReason);

        return diagnostics with
        {
            RateState = state,
            Rates = projected,
            RateIdentityScope = IdentityScope,
            RateTruncated = validBatch && batch!.Truncated,
            RateOmittedCount = validBatch ? batch!.OmittedCount : 0
        };
    }

    private static bool IsValidRow(ViewNetworkRateRow row)
    {
        if (row is null || !Enum.TryParse<System.Net.NetworkInformation.OperationalStatus>(row.Status, out var status)
            || !Enum.IsDefined(status)
            || row.ReceivedBytesPerSecond is not (null or (>= 0 and < double.PositiveInfinity))
            || row.SentBytesPerSecond is not (null or (>= 0 and < double.PositiveInfinity)))
            return false;
        return CanonicalKey(row.AdapterId, row.InterfaceIndex).HasValue
            || row.Reason is not null && row.ReceivedBytesPerSecond is null && row.SentBytesPerSecond is null;
    }

    private static (Guid Id, int Index)? AdapterKey(ViewNetworkAdapter adapter) =>
        CanonicalKey(adapter.AdapterId, adapter.InterfaceIndex);

    private static (Guid Id, int Index)? RateKey(ViewNetworkRateRow row) =>
        CanonicalKey(row.AdapterId, row.InterfaceIndex);

    private static (Guid Id, int Index)? CanonicalKey(string? id, int? index)
    {
        if (index is not > 0 || !Guid.TryParseExact(id, "D", out var guid) || guid == Guid.Empty)
            return null;
        return (guid, index.Value);
    }
}
