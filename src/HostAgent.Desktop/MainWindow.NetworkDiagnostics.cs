using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using HostAgent.Core.Dashboard;

namespace HostAgent.Desktop;

public partial class MainWindow
{
    private ViewNetworkDiagnostics? _networkDiagnostic;
    private int _networkDiagnosticVersion;
    private bool _networkDiagnosticRequested, _networkDiagnosticLoading;
    private DateTimeOffset? _networkDiagnosticCompletedAtUtc;
    private string? _networkDiagnosticOutcome;

    private async void NetworkDiagnosticsClick(object sender, RoutedEventArgs e) => await LoadNetworkDiagnostics();

    private async Task LoadNetworkDiagnostics()
    {
        var version = ++_networkDiagnosticVersion;
        _networkDiagnosticRequested = _networkDiagnosticLoading = true;
        _networkDiagnostic = null;
        _networkDiagnosticCompletedAtUtc = null;
        _networkDiagnosticOutcome = "loading";
        RenderNetworkDiagnostics();
        ViewNetworkDiagnostics? response = null;
        try
        {
            response = await ReadNetworkDiagnosticsForSnapshot(null);
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { return; }
        catch
        {
            if (_closing.IsCancellationRequested || version != _networkDiagnosticVersion) return;
            _networkDiagnostic = null;
            _networkDiagnosticLoading = false;
            _networkDiagnosticCompletedAtUtc = DateTimeOffset.UtcNow;
            _networkDiagnosticOutcome = "failed";
            RenderNetworkDiagnostics();
            return;
        }
        if (_closing.IsCancellationRequested || version != _networkDiagnosticVersion) return;
        _networkDiagnostic = response;
        _networkDiagnosticLoading = false;
        _networkDiagnosticCompletedAtUtc = DateTimeOffset.UtcNow;
        _networkDiagnosticOutcome = response is null ? "unavailable" : "completed";
        RenderNetworkDiagnostics();
    }

    private async Task<ViewNetworkDiagnostics?> ReadNetworkDiagnosticsForSnapshot(DashboardSnapshot? expectedSnapshot)
    {
        if (_closing.IsCancellationRequested || expectedSnapshot is not null
            && !ReferenceEquals(expectedSnapshot, _controller.Snapshot)) return null;
        var response = await _controller.ReadAsync<ViewNetworkDiagnostics>("network-diagnostics", new { includeRates = false }, _closing.Token);
        if (_closing.IsCancellationRequested || expectedSnapshot is not null
            && !ReferenceEquals(expectedSnapshot, _controller.Snapshot)) return null;
        if (response is not { Configuration: not null, Adapters.Count: <= ViewNetworkDiagnostics.MaximumAdapterCount, Probes.Count: 3 }
            || response.Adapters.Any(row => row is null)
            || response.Probes.Any(probe => probe is not { State: not null })) return null;

        var batch = await _controller.ReadAsync<ViewNetworkRatesReport>("network-rates", new { }, _closing.Token);
        return !_closing.IsCancellationRequested && (expectedSnapshot is null
            || ReferenceEquals(expectedSnapshot, _controller.Snapshot))
                ? NetworkRateProjection.Attach(response, batch, DateTimeOffset.UtcNow) : null;
    }

    private void ClearNetworkDiagnostics()
    {
        _networkDiagnosticVersion++;
        _networkDiagnostic = null;
        _networkDiagnosticLoading = false;
        _networkDiagnosticRequested = false;
        _networkDiagnosticCompletedAtUtc = null;
        _networkDiagnosticOutcome = null;
    }

    private void RenderNetworkDiagnostics()
    {
        if (_networkDiagnostic is not { } report)
        {
            if (!_networkDiagnosticRequested) { NetworkDiagnosticsText.Text = ""; return; }
            var statusKey = _networkDiagnosticLoading ? "NetDetailLoading" :
                _networkDiagnosticOutcome == "failed" ? "NetDetailFailed" : "NetDetailUnavailable";
            NetworkDiagnosticsText.Text = T(statusKey) + CompletionTime();
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var state = SituationSubsystemView.CurrentState(report.Configuration, now);
        var lines = new List<string> { T("NetDetailPassive"), CompletionTime().TrimStart('\n'), DataTrustDisplay.Describe(Localization, state), SampleTime(state, now) };
        if (state?.Status is "available" or "partial")
        {
            lines.Add(T("NetDetailAdapterCount", report.Adapters.Count));
            if (report.Adapters.Count == 0 && state.Status == "available") lines.Add(T("NetDetailEmpty"));
            for (var i = 0; i < report.Adapters.Count; i++)
            {
                var row = report.Adapters[i];
                var status = row.Status switch
                {
                    "Up" => "NetDetailUp", "Down" or "LowerLayerDown" => "NetDetailDown",
                    "Dormant" => "NetDetailDormant", "Testing" => "NetDetailTesting",
                    "NotPresent" => "NetDetailAbsent", _ => "DataTrustUnknown"
                };
                lines.Add(T("NetDetailAdapter", i + 1, T(status), Count(row.GatewayCount), Count(row.DnsCount)));
                lines.Add(T("NetDetailAddressFamilies", Count(row.Ipv4GatewayCount), Count(row.Ipv6GatewayCount),
                    Count(row.Ipv4DnsCount), Count(row.Ipv6DnsCount)));
            }
            if (report.AdapterLimitReached) lines.Add(T("NetDetailLimited"));
        }

        lines.Add("");
        lines.Add(T("NetDetailProbes"));
        lines.Add(T("NetDetailGatewayScope"));
        foreach (var probe in report.Probes)
        {
            var label = probe.Kind switch
            {
                "Gateway" => "NetDetailGateway", "InternetIp" => "NetDetailInternet", "DnsResolution" => "NetDetailDns", _ => null
            };
            if (label is null) continue;
            var current = SituationSubsystemView.CurrentState(probe.State, now);
            lines.Add(T(label));
            lines.Add(DataTrustDisplay.Describe(Localization, current));
            lines.Add(SampleTime(current, now));
            var reason = current?.Reason switch
            {
                "probe_disabled" => "NetDetailDisabled", "gateway_missing" => "NetDetailNoGateway",
                "response_loss" => "NetDetailPartialResponse", "read_timeout" => "NetDetailTimeout", _ => null
            };
            if (reason is not null) lines.Add(T(reason));
            if (current?.Status is ("available" or "partial") && probe.Milliseconds is { } milliseconds)
                lines.Add(T(probe.Kind == "DnsResolution" ? "NetDetailElapsed" : "NetDetailRtt", milliseconds));
            if (current?.AtUtc is { } at && ViewFreshness.IsFresh(at, now) &&
                probe.Kind != "DnsResolution" && probe.PacketLossPercent is { } loss)
                lines.Add(T("NetDetailLoss", loss));
        }

        NetworkDiagnosticsText.Text = string.Join("\n", lines);
        string Count(int? count) => count?.ToString(Localization.Culture) ?? T("DataTrustUnknown");
        string CompletionTime() => _networkDiagnosticCompletedAtUtc is { } completed
            ? "\n" + T("NetDetailQueryCompleted", LocalTime(completed)) : "";
        string SampleTime(ViewDataState? sample, DateTimeOffset at) => sample?.AtUtc is { } sampled
            ? T("NetDetailSampleTime", LocalTime(sampled), AgeText(sampled, at))
            : T("NetDetailSampleTimeUnknown");
        string LocalTime(DateTimeOffset at) => DesktopLocalization.FormatLocalTimestamp(at, Localization.Culture);
        string AgeText(DateTimeOffset sampled, DateTimeOffset at) => sampled > at
            ? T("DataTrustUnknown")
            : T("NetDetailSampleAge", (at - sampled).TotalMinutes.ToString("0.#", Localization.Culture));
    }
}
