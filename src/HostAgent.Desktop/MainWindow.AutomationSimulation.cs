using System;
using System.IO;
using HostAgent.AutomationCenter;
using HostAgent.Infrastructure.Maintenance;
using HostAgent.Infrastructure.Dashboard;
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
            var window=TryCreateAutomationMaintenanceWindow(_controller,maintenance,Localization,
                _automationMaintenanceSession,request,()=>DeveloperFeaturesEnabled,_utcNow,out review);
            if (window is null) return;
            _maintenanceWindowOpen=true;
            window.Owner=this;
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

    // Shared typed review construction: production supplies the controller-bound current-user Temp
    // backend above. Tests can supply the existing isolated maintenance fixture, never the real Temp.
    internal static MaintenanceWindow? TryCreateAutomationMaintenanceWindow(DashboardController controller,
        UserMaintenance maintenance,DesktopLocalization localization,AutomationMaintenanceSession session,
        AutomationMaintenanceReviewRequest request,Func<bool> developerMode,Func<DateTimeOffset> utcNow,
        out AutomationMaintenanceReview? review)
    {
        review=null;
        if (!developerMode() || maintenance.IsSelectedDirectory ||
            !MaintenanceWindow.MatchesDefaultVolume(request.Volume)) return null;
        review=session.TryOpen(request,maintenance.ScopePath,utcNow());
        if (review is null) return null;
        try
        {
            return new MaintenanceWindow(controller,maintenance,localization,request.Volume,developerMode,
                automationSession:session,automationReview:review,automationNow:utcNow);
        }
        catch
        {
            session.Close(review,utcNow());
            review=null;
            throw;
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
