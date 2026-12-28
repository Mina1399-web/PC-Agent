using System;
using HostAgent.Core.Dashboard;

namespace HostAgent.Desktop;

public partial class MainWindow
{
    internal Func<DateTimeOffset> IncidentExportClock => _utcNow;

    internal bool IsCurrentIncidentExportContext(string? incidentId, ViewIncidentDetail? detail) =>
        !_closing.IsCancellationRequested && _controller.State == "connected" &&
        _controller.Snapshot is not null && _renderedView is not null && !_detailLoading &&
        (!_historySupported || _historyConnected) && detail is not null &&
        ReferenceEquals(_selectedDetail, detail) && string.Equals(SelectedEventIncident?.Id, incidentId, StringComparison.Ordinal) &&
        string.Equals(detail.Incident?.Id, incidentId, StringComparison.Ordinal);

    // Capture only from the UI thread after confirming that the selected detail is
    // current. The worker closure reads no DispatcherObjects or mutable UI fields.
    internal Func<bool>? CaptureIncidentExportAuthority(string incidentId, ViewIncidentDetail detail)
    {
        if (!IsCurrentIncidentExportContext(incidentId, detail)) return null;
        var captured = _controller.CurrentContext;
        if (captured.State != "connected" || captured.Snapshot is null ||
            !ReferenceEquals(captured.Snapshot, _renderedView)) return null;
        var closing = _closing.Token;
        return () =>
        {
            var current = _controller.CurrentContext;
            return !closing.IsCancellationRequested && current.State == "connected" &&
                current.Snapshot is not null && ReferenceEquals(current, captured) &&
                current.SnapshotGeneration == captured.SnapshotGeneration &&
                current.StateGeneration == captured.StateGeneration;
        };
    }

    private void UpdateIncidentReportPreview() =>
        IncidentReportCenterView.SetSelectedIncident(SelectedEventIncident?.Id,
            IsCurrentIncidentExportContext(SelectedEventIncident?.Id, _selectedDetail) ? _selectedDetail : null);
}