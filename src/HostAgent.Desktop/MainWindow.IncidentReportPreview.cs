using System;
using System.Threading;
using HostAgent.Core.Dashboard;
using HostAgent.Infrastructure.Dashboard;

namespace HostAgent.Desktop;

public partial class MainWindow
{
    private sealed record IncidentExportAuthorityContext(DashboardControllerContext Dashboard,
        string? IncidentId, ViewIncident? SelectedIncident, ViewIncidentDetail? Detail);
    private IncidentExportAuthorityContext? _incidentExportAuthorityContext;

    internal Func<DateTimeOffset> IncidentExportClock => _utcNow;

    private bool IsCurrentIncidentExportDashboard(DashboardControllerContext dashboard)
    {
        try
        {
            return dashboard.State == "connected" && dashboard.Snapshot is not null &&
                dashboard.SnapshotGeneration == dashboard.StateGeneration &&
                ViewFreshness.IsFresh(dashboard.Snapshot.GeneratedAtUtc, _utcNow());
        }
        catch { return false; }
    }

    internal bool IsCurrentIncidentExportContext(string? incidentId, ViewIncidentDetail? detail)
    {
        var dashboard = _controller.CurrentContext;
        var selectedIncident = SelectedEventIncident;
        return !_closing.IsCancellationRequested && IsCurrentIncidentExportDashboard(dashboard) &&
            _renderedView is not null && ReferenceEquals(dashboard.Snapshot, _renderedView) && !_detailLoading &&
            (!_historySupported || _historyConnected) && detail is not null &&
            IncidentReportCenterView.SameExportData(_selectedDetail, detail) &&
            string.Equals(selectedIncident?.Id, incidentId, StringComparison.Ordinal) &&
            selectedIncident == detail.Incident &&
            string.Equals(detail.Incident?.Id, incidentId, StringComparison.Ordinal);
    }

    // Capture only from the UI thread after confirming that the selected detail is
    // current. The worker closure reads no DispatcherObjects or mutable UI fields.
    internal Func<bool>? CaptureIncidentExportAuthority(string incidentId, ViewIncidentDetail detail)
    {
        if (!IsCurrentIncidentExportContext(incidentId, detail)) return null;
        var captured = _controller.CurrentContext;
        var capturedAuthority = Volatile.Read(ref _incidentExportAuthorityContext);
        if (captured.State != "connected" || captured.Snapshot is null ||
            captured.SnapshotGeneration != captured.StateGeneration || !ReferenceEquals(captured.Snapshot, _renderedView) ||
            capturedAuthority is null || !ReferenceEquals(capturedAuthority.Dashboard, captured) ||
            capturedAuthority.IncidentId != incidentId || capturedAuthority.SelectedIncident?.Id != incidentId ||
            !IncidentReportCenterView.SameExportData(capturedAuthority.Detail, detail)) return null;
        var closing = _closing.Token;
        return () =>
        {
            var current = _controller.CurrentContext;
            var authority = Volatile.Read(ref _incidentExportAuthorityContext);
            return !closing.IsCancellationRequested && authority is not null &&
                ReferenceEquals(authority.Dashboard, current) && IsCurrentIncidentExportDashboard(current) &&
                authority.IncidentId == incidentId && authority.SelectedIncident?.Id == incidentId &&
                authority.SelectedIncident == capturedAuthority.SelectedIncident &&
                IncidentReportCenterView.SameExportData(authority.Detail, detail);
        };
    }

    private void UpdateIncidentReportPreview()
    {
        var incident = SelectedEventIncident;
        var detail = IsCurrentIncidentExportContext(incident?.Id, _selectedDetail) ? _selectedDetail : null;
        var dashboard = _controller.CurrentContext;
        Volatile.Write(ref _incidentExportAuthorityContext,
            new IncidentExportAuthorityContext(dashboard, incident?.Id, incident, detail));
        IncidentReportCenterView.SetSelectedIncident(incident?.Id, detail);
    }
}
