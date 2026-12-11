using System;
using System.Linq;
using System.Windows;
using HostAgent.Core.Models.Inventory;

namespace HostAgent.Desktop;

public partial class MainWindow
{
    private DeviceHealthReport? _deviceHealth;
    private int _deviceHealthVersion;

    private async void ReadDeviceHealthClick(object sender, RoutedEventArgs e)
    {
        var version = ++_deviceHealthVersion;
        DeviceHealthRead.IsEnabled = false;
        try
        {
            var result = await _controller.ReadAsync<DeviceHealthReport>("device-health", new { }, _closing.Token);
            if (_closing.IsCancellationRequested || version != _deviceHealthVersion) return;
            _deviceHealth = result is { Coverage: not null, Findings.Count: <= 32 } ? result : null;
            RenderDeviceHealth();
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
        finally { if (!_closing.IsCancellationRequested) DeviceHealthRead.IsEnabled = true; }
    }

    private void RenderDeviceHealth()
    {
        if (DeviceHealthSummary is null) return;
        var report = _deviceHealth?.At(DateTimeOffset.UtcNow);
        var outcome = T(report?.Outcome switch
        {
            "healthy" => "DeviceHealthNoPnPProblem",
            "unhealthy" => "DeviceHealthPnPProblem",
            "access_denied" => "DeviceHealthDenied",
            "unavailable" => "DeviceHealthUnavailable",
            _ => "DeviceHealthUnknown"
        });
        DeviceHealthSummary.Text = report is null ? outcome :
            outcome + "\n" + T("DeviceHealthChecked", report.Checked, report.Enumerated) + "\n" +
            DataTrustDisplay.Describe(Localization, report.Coverage);
        if (report?.Coverage.Reason is "enumeration_limit" or "finding_limit")
            DeviceHealthSummary.Text += "\n" + T("DeviceHealthLimit");
        var findings = report?.Findings ?? [];
        var duplicateNames = findings
            .GroupBy(finding => finding.DeviceName ?? T("DeviceHealthNameUnavailable"), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        DeviceHealthFindings.ItemsSource = findings.Select(finding =>
        {
            var name = finding.DeviceName ?? T("DeviceHealthNameUnavailable");
            var reference = IsPseudonymousDeviceReference(finding.DeviceReference) ? finding.DeviceReference : null;
            var state = T(finding.Description switch
            {
                "disabled" => "DeviceHealthDisabled",
                "unhealthy" => "DeviceHealthPnPProblem",
                "access_denied" => "DeviceHealthDenied",
                "unavailable" => "DeviceHealthUnavailable",
                _ => "DeviceHealthUnknown"
            });
            return new DeviceHealthFindingView(
                T("DeviceHealthFindingSummary", name, state),
                duplicateNames.Contains(name)
                    ? reference is null ? T("DeviceHealthIdentityUnknown") : T("DeviceHealthReferenceForDuplicate", reference)
                    : string.Empty,
                T("DeviceHealthTechnicalClass", finding.DeviceClass?.ToString("D") ?? "—"),
                T("DeviceHealthTechnicalProblem", finding.ProblemCode?.ToString(Localization.Culture) ?? "—"),
                reference is null ? T("DeviceHealthIdentityUnknown") : T("DeviceHealthIdentityPseudonymous"),
                T("DeviceHealthTechnicalReference", reference ?? T("DeviceHealthIdentityUnknown")));
        }).ToArray();
    }

    private static bool IsPseudonymousDeviceReference(string? value) => value is { Length: 36 } &&
        value.StartsWith("pnp-", StringComparison.Ordinal) &&
        value.AsSpan(4).IndexOfAnyExcept("0123456789abcdef") < 0;
}

internal sealed record DeviceHealthFindingView(string Summary, string DuplicateReferenceLabel,
    string DeviceClass, string ProblemCode, string Identity, string DeviceReference);
