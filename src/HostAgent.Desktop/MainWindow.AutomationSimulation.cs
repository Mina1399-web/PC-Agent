using System;
using System.IO;
using HostAgent.AutomationCenter;
using HostAgent.Infrastructure.Maintenance;
using System.Threading.Tasks;

namespace HostAgent.Desktop;

public partial class MainWindow
{
    private AutomationSimulationWindow? _automationSimulationWindow;
    private readonly AutomationMaintenanceSession _automationMaintenanceSession = new();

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
            reviewRoute: null,
            diskSourceProvider: () =>
            {
                var context = _controller.CurrentContext;
                return new LocalDiskSpaceSource(context.Snapshot, context.State);
            },
            scopedReviewRoute: request => _ = OpenAutomationMaintenance(request),
            maintenanceSession: _automationMaintenanceSession)
        { Owner = this };
        OrbitTheme.ApplyToDialog(window, this);
        _automationSimulationWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_automationSimulationWindow, window)) _automationSimulationWindow = null;
        };
        window.Show();
    }

    private async Task OpenAutomationMaintenance(AutomationMaintenanceReviewRequest request)
    {
        if (_maintenanceWindowOpen || !RequireDeveloperMode() || !MaintenanceWindow.MatchesDefaultVolume(request.Volume)) return;
        AutomationMaintenanceReview? review=null;
        try
        {
            // Explicit rule entrypoint: only the current-user default Temp instance;
            // this origin never inherits the general Developer folder picker.
            var maintenance=UserMaintenance.CreateForCurrentUser(_controller);
            review=_automationMaintenanceSession.TryOpen(request,maintenance.ScopePath,_utcNow());
            if (review is null) return;
            _maintenanceWindowOpen=true;
            var window=new MaintenanceWindow(_controller,maintenance,Localization,request.Volume,
                ()=>DeveloperFeaturesEnabled,automationSession:_automationMaintenanceSession,
                automationReview:review,automationNow:_utcNow){Owner=this};
            OrbitTheme.ApplyToDialog(window,this);
            window.ShowDialog();
            _maintenanceWindowOpen=false;
            await Refresh();
            if(WindowsAdministrationTab.IsSelected&&DeveloperFeaturesEnabled)await ReadWindowsInventory();
        }
        catch (Exception) { SetWindowsActionStatus("SelectedFolderUnavailable"); }
        finally
        {
            if(review is not null)_automationMaintenanceSession.Close(review,_utcNow());
            _maintenanceWindowOpen=false;
        }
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
