using System;
using HostAgent.AutomationCenter;

namespace HostAgent.Desktop;

public partial class MainWindow
{
    private AutomationSimulationWindow? _automationSimulationWindow;

    private void OpenAutomationSimulation()
    {
        if (_automationSimulationWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }

        var localization = new AutomationLocalization(Localization.Culture);
        var window = new AutomationSimulationWindow(
            localization,
            () => new LocalCpuGuidanceSource(_controller.Snapshot, _controller.State),
            _utcNow) { Owner = this };
        _automationSimulationWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_automationSimulationWindow, window)) _automationSimulationWindow = null;
        };
        window.Show();
    }
}
