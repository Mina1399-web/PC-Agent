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

    private void UpdateIncidentReportPreview() =>
        IncidentReportCenterView.SetSelectedIncident(SelectedEventIncident?.Id,
            IsCurrentIncidentExportContext(SelectedEventIncident?.Id, _selectedDetail) ? _selectedDetail : null);
}