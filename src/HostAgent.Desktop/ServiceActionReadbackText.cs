using System;
using System.Linq;
using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Remediation;
using HostAgent.Infrastructure.Dashboard;

namespace HostAgent.Desktop;

internal static class ServiceActionReadbackText
{
    internal static string Describe(ServiceActionReceipt? receipt, DashboardSnapshot? snapshot, Guid requestId,
        HelperOperation action, string alias, DateTimeOffset requestStartedAtUtc, DateTimeOffset completedAtUtc, DateTimeOffset nowUtc,
        DesktopLocalization localization)
    {
        if (receipt is null || !receipt.Matches(requestId, action, alias, requestStartedAtUtc, nowUtc))
            return localization.Text("ServiceActionResultUnverified");
        if (receipt.Outcome == ServiceActionReceiptOutcome.NotPerformed || receipt.HelperResult == HostAgent.Core.Models.Remediation.HelperResult.Denied)
            return localization.Text("ServiceActionNotPerformed");
        if (receipt.Outcome != ServiceActionReceiptOutcome.HelperResult
            || receipt.HelperResult != HostAgent.Core.Models.Remediation.HelperResult.Succeeded
            || receipt.CompletedAtUtc is not { } actionCompletedAtUtc || actionCompletedAtUtc != completedAtUtc)
            return localization.Text("ServiceActionResultUnverified");
        if (snapshot?.DataState?.Services is not { Status: "available", AtUtc: { } sampledAt } state
            || state.Source != "System.ServiceProcess.ServiceController"
            || sampledAt <= actionCompletedAtUtc || sampledAt > nowUtc
            || nowUtc - sampledAt > TimeSpan.FromMinutes(3))
            return localization.Text("ServiceActionReadbackUnavailable");

        var service = snapshot.Services.FirstOrDefault(row => string.Equals(row.Name, receipt.ServiceName, StringComparison.OrdinalIgnoreCase));
        if (service is null || string.IsNullOrWhiteSpace(service.State))
            return localization.Text("ServiceActionReadbackUnavailable");
        if (action == HelperOperation.RestartService
            && !string.Equals(service.State, "Running", StringComparison.OrdinalIgnoreCase))
            return localization.Text("ServiceActionRestartNotRunning", localization.Text(service.State));
        return localization.Text("ServiceActionResultObserved", localization.Text(action.ToString()), localization.Text(service.State));
    }
}
