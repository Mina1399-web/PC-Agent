using System;
using System.IO;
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
        // The real rule targets only the supported default volume. If it cannot be resolved safely,
        // the panel is hidden rather than inventing a target; the synthetic scenarios stay intact.
        var selectedVolume = ResolveLowFreeSpaceTarget();
        var window = new AutomationSimulationWindow(
            localization,
            () =>
            {
                var context = _controller.CurrentContext;
                return new LocalCpuGuidanceSource(context.Snapshot, context.State);
            },
            _utcNow,
            selectedVolume,
            drive => MaintenanceWindow.MatchesDefaultVolume(drive),
            () => DeveloperFeaturesEnabled,
            drive => _ = OpenDiskCleanup(drive),
            () =>
            {
                var context = _controller.CurrentContext;
                return new LocalDiskSpaceSource(context.Snapshot, context.State);
            })
        { Owner = this };
        _automationSimulationWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_automationSimulationWindow, window)) _automationSimulationWindow = null;
        };
        window.Show();
    }

    // Only the supported default volume is a valid route target; never guess another volume.
    private static string? ResolveLowFreeSpaceTarget()
    {
        try
        {
            var root = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            var volume = MaintenanceWindow.NormalizeDriveTarget(root ?? string.Empty);
            return MaintenanceWindow.MatchesDefaultVolume(volume) ? volume : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
