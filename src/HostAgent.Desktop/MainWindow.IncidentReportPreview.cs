namespace HostAgent.Desktop;

public partial class MainWindow
{
    private void UpdateIncidentReportPreview() =>
        IncidentReportCenterView.SetSelectedIncident(
            SelectedEventIncident?.Id,
            _controller.Snapshot is not null && _renderedView is not null &&
            !_detailLoading && (!_historySupported || _historyConnected)
                ? _selectedDetail : null);
}
