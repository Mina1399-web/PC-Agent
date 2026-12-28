using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using HostAgent.PowerDiagnostics;
using HostAgent.PowerDiagnostics.Models;

namespace HostAgent.Desktop;

internal enum OrbitPowerPreviewConfirmationKind { Plan, Timeout }
internal enum OrbitPowerControlAvailability { Ready, Expired, Stale, Unavailable, InvalidSelection, Disconnected, KillSwitchActive }
internal enum OrbitPowerControlState { Idle, InFlight, Denied, Canceled, Succeeded, Partial, Uncertain, Failed, Unsupported }

internal sealed class OrbitPowerControlOutcome
{
    public OrbitPowerControlState State { get; set; }
    public string Detail { get; set; } = string.Empty;
    public void Reset() { State = OrbitPowerControlState.Idle; Detail = string.Empty; }
}

public partial class SituationSubsystemView
{
    private PowerControlConfirmationCoordinator? _powerConfirmationCoordinator;
    private PowerControlConfirmationPreparation<PowerPlanChangePreview>? _powerPlanConfirmation;
    private PowerControlConfirmationPreparation<PowerTimeoutChangePreview>? _powerTimeoutConfirmation;
    private CancellationTokenSource? _powerConfirmationCancellation;
    private bool _powerConfirmationInFlight;
    private readonly OrbitPowerControlOutcome _powerControlOutcome = new();
    private long _powerControlEpoch;
    private Window? _orbitPowerWindow;
    private Guid? _powerReadbackPlanGuid;
    private string? _powerReadbackPlanName;
    private PowerSettingTarget? _powerReadbackTarget;
    private PowerTimeout? _powerReadbackTimeout;
    private DateTimeOffset? _powerControlHighWater;

    internal Func<bool>? OrbitPowerControlConnected { get; set; }
    internal Func<bool>? OrbitPowerKillSwitchActive { get; set; }
    internal bool IsOrbitPowerControlInFlight => _powerConfirmationInFlight;
    private PowerControlConfirmationCoordinator PowerConfirmationCoordinator =>
        _powerConfirmationCoordinator ??= new PowerControlConfirmationCoordinator(() => OrbitPowerPreviewClock());

    private bool IsPowerControlPresentationAvailable() =>
        IsLoaded && IsVisible && OrbitPowerDiagnosticsExpander.IsExpanded &&
        OrbitPowerDiagnosticsExpander.IsVisible && _orbitPowerWindow is { IsVisible: true, WindowState: not WindowState.Minimized };

    private bool IsPowerControlConnected()
    {
        try { return OrbitPowerControlConnected?.Invoke() == true; }
        catch (Exception error) when (error is not OutOfMemoryException) { return false; }
    }

    private bool IsPowerKillSwitchActive()
    {
        try { return OrbitPowerKillSwitchActive?.Invoke() == true; }
        catch (Exception error) when (error is not OutOfMemoryException) { return true; }
    }

    private void AttachOrbitPowerWindow()
    {
        DetachOrbitPowerWindow();
        _orbitPowerWindow = Window.GetWindow(this);
        if (_orbitPowerWindow is not null) _orbitPowerWindow.StateChanged += OrbitPowerWindowStateChanged;
    }

    private void DetachOrbitPowerWindow()
    {
        if (_orbitPowerWindow is not null) _orbitPowerWindow.StateChanged -= OrbitPowerWindowStateChanged;
        _orbitPowerWindow = null;
    }

    private void OrbitPowerWindowStateChanged(object? sender, EventArgs e) => ObserveOrbitPowerControlContext();
    private void OrbitPowerPanelCollapsed(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(e.Source, OrbitPowerDiagnosticsExpander)) ObserveOrbitPowerControlContext();
    }

    private void ObserveOrbitPowerControlContext()
    {
        if (PowerDiagnosticsService is null || (_powerDiagnostics is null && !_powerDiagnosticsLoading &&
            _powerPlanPreview is null && _powerTimeoutPreview is null && !_powerConfirmationInFlight)) return;
        var connected = IsPowerControlConnected();
        var killSwitchActive = IsPowerKillSwitchActive();
        var presented = IsPowerControlPresentationAvailable();
        if (presented && connected && !killSwitchActive) return;
        var hadPreview = _powerPlanPreview is not null || _powerTimeoutPreview is not null;
        InvalidateOrbitPowerControlForPresentation();
        if (presented && !connected && hadPreview && !_powerConfirmationInFlight)
            DenyOrbitPowerControl(OrbitPowerControlAvailability.Disconnected);
        else if (presented && connected && killSwitchActive && hadPreview && !_powerConfirmationInFlight)
            DenyOrbitPowerControl(OrbitPowerControlAvailability.KillSwitchActive);
        InvalidateOrbitPowerPreview();
    }

    // Only the explicit click reaches this entry point. The exact already-displayed
    // preview, not a reconstruction, becomes the coordinator's one-use grant.
    internal void ConfirmOrbitPowerPreviewAction(object sender, RoutedEventArgs e) => _ = ConfirmOrbitPowerPreviewAsync();

    internal async Task ConfirmOrbitPowerPreviewAsync()
    {
        Dispatcher.VerifyAccess();
        if (_powerConfirmationInFlight) return;
        var loc = _localization ?? DesktopLocalization.ForCurrentUser();
        var plan = _powerPlanPreview;
        var timeout = _powerTimeoutPreview;
        if (plan is null && timeout is null)
        {
            // A stale click must not overwrite an existing terminal outcome.
            if (_powerControlOutcome.State == OrbitPowerControlState.Idle)
                DenyOrbitPowerControl(OrbitPowerControlAvailability.InvalidSelection);
            RenderOrbitPowerPreview(loc);
            return;
        }
        var service = PowerDiagnosticsService;
        var availability = CurrentPowerAvailability(plan, timeout, OrbitPowerPreviewClock());
        if (availability != OrbitPowerControlAvailability.Ready || service is null)
        {
            DenyOrbitPowerControl(availability);
            DiscardOrbitPowerEvidence();
            RenderOrbitPowerDiagnostics(loc);
            return;
        }

        _powerConfirmationInFlight = true;
        _powerControlOutcome.State = OrbitPowerControlState.InFlight;
        _powerControlOutcome.Detail = string.Empty;
        ClearOrbitPowerReadback();
        var epoch = _powerControlEpoch;
        var cancellation = new CancellationTokenSource();
        _powerConfirmationCancellation = cancellation;
        bool dispatched = false;
        try
        {
            RenderOrbitPowerDiagnostics(loc);
            PowerGuardedExecutionResult? result = null;
            if (plan is not null)
            {
                var preparation = PowerConfirmationCoordinator.PreparePlanChange(plan);
                if (!preparation.IsReady)
                {
                    ApplyPowerDenial(preparation.DenialReason);
                    return;
                }
                _powerPlanConfirmation = preparation;
                if (!MayDispatchPower(service, epoch, cancellation, plan, null)) return;
                dispatched = true;
                result = await service.ExecuteConfirmedPlanChangeAsync(PowerConfirmationCoordinator, preparation, cancellation.Token);
            }
            else if (timeout is not null)
            {
                var preparation = PowerConfirmationCoordinator.PrepareTimeoutChange(timeout);
                if (!preparation.IsReady)
                {
                    ApplyPowerDenial(preparation.DenialReason);
                    return;
                }
                _powerTimeoutConfirmation = preparation;
                if (!MayDispatchPower(service, epoch, cancellation, null, timeout)) return;
                dispatched = true;
                result = await service.ExecuteConfirmedTimeoutChangeAsync(PowerConfirmationCoordinator, preparation, cancellation.Token);
            }

            // Context may be invalidated while the service is awaiting native work.
            // A late successful readback must never restore a hidden/replaced context.
            if (epoch != _powerControlEpoch || cancellation.IsCancellationRequested ||
                !ReferenceEquals(service, PowerDiagnosticsService) || !IsPowerControlPresentationAvailable() ||
                !IsPowerControlConnected() || !SelectionMatches(plan, timeout) || !ClockStillValid())
            {
                _powerControlOutcome.State = result is { ExecutionAttempted: false, Canceled: true }
                    ? OrbitPowerControlState.Canceled : OrbitPowerControlState.Uncertain;
                _powerControlOutcome.Detail = string.Empty;
                ClearOrbitPowerReadback();
                return;
            }

            bool exact = result is { Succeeded: true, ExecutionAttempted: true } &&
                result.CompletedAtUtc >= (plan?.Evidence ?? timeout!.Evidence).PreparedAtUtc &&
                result.CompletedAtUtc <= OrbitPowerPreviewClock().ToUniversalTime() &&
                (plan is not null
                    ? result.Operation == "guarded_set_active_plan" &&
                      result.ActualActiveSchemeGuid == plan.SelectedSchemeGuid && result.ReadBackTimeout is null
                    : result.Operation == "guarded_set_timeout" &&
                      result.ActualActiveSchemeGuid == timeout!.Evidence.ActiveSchemeGuid &&
                      result.ReadBackTimeout == timeout.RequestedTimeout);
            ApplyOrbitPowerControlResult(result, exact);
            CaptureOrbitPowerReadback(plan, timeout, result, exact);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (epoch == _powerControlEpoch)
            {
                _powerControlOutcome.State = dispatched ? OrbitPowerControlState.Uncertain : OrbitPowerControlState.Denied;
                _powerControlOutcome.Detail = dispatched ? string.Empty : "unavailable";
            }
        }
        finally
        {
            RevokeOrbitPowerGrant();
            if (ReferenceEquals(_powerConfirmationCancellation, cancellation))
            {
                _powerConfirmationCancellation = null;
                _powerConfirmationInFlight = false;
            }
            cancellation.Dispose();
            // The one-use attempt is terminal on every outcome. No second grant or
            // retry can be created from the old sample; the user must explicitly read.
            DiscardOrbitPowerEvidence();
            RenderOrbitPowerDiagnostics(_localization ?? loc);
        }
    }

    private bool MayDispatchPower(PowerDiagnosticsService service, long epoch, CancellationTokenSource cancellation,
        PowerPlanChangePreview? plan, PowerTimeoutChangePreview? timeout)
    {
        if (epoch == _powerControlEpoch && !cancellation.IsCancellationRequested &&
            ReferenceEquals(service, PowerDiagnosticsService) &&
            CurrentPowerAvailability(plan, timeout, OrbitPowerPreviewClock()) == OrbitPowerControlAvailability.Ready)
            return true;
        _powerControlOutcome.State = OrbitPowerControlState.Canceled;
        _powerControlOutcome.Detail = string.Empty;
        return false;
    }

    private bool ClockStillValid()
    {
        var now = OrbitPowerPreviewClock().ToUniversalTime();
        if (now == default || (_powerControlHighWater is { } high && now < high)) return false;
        _powerControlHighWater = now;
        return true;
    }

    private void ApplyPowerDenial(PowerControlConfirmationDenialReason reason)
    {
        _powerControlOutcome.State = OrbitPowerControlState.Denied;
        _powerControlOutcome.Detail = reason switch
        {
            PowerControlConfirmationDenialReason.Expired or PowerControlConfirmationDenialReason.EvidenceStale => "stale",
            PowerControlConfirmationDenialReason.ClockInvalid => "clock",
            PowerControlConfirmationDenialReason.Canceled => "canceled",
            PowerControlConfirmationDenialReason.SimulatedEvidence => "simulated",
            PowerControlConfirmationDenialReason.ConflictingProvenance or PowerControlConfirmationDenialReason.MissingProvenance => "provenance",
            PowerControlConfirmationDenialReason.ReplacedPreview or PowerControlConfirmationDenialReason.AlreadyConsumed => "superseded",
            PowerControlConfirmationDenialReason.EvidenceTimestampInvalid => "timestamp",
            PowerControlConfirmationDenialReason.EvidenceChanged => "changed",
            _ => "grant"
        };
    }

    private void ApplyOrbitPowerControlResult(PowerGuardedExecutionResult? result, bool exact)
    {
        _powerControlOutcome.Detail = string.Empty;
        if (result is null || (result.Succeeded && !exact))
        {
            _powerControlOutcome.State = OrbitPowerControlState.Uncertain;
            return;
        }
        _powerControlOutcome.State = exact ? OrbitPowerControlState.Succeeded : result.Outcome switch
        {
            PowerGuardedExecutionOutcome.Canceled => OrbitPowerControlState.Canceled,
            PowerGuardedExecutionOutcome.Denied => OrbitPowerControlState.Denied,
            PowerGuardedExecutionOutcome.Partial => OrbitPowerControlState.Partial,
            PowerGuardedExecutionOutcome.Uncertain => OrbitPowerControlState.Uncertain,
            PowerGuardedExecutionOutcome.Unsupported => OrbitPowerControlState.Unsupported,
            _ => OrbitPowerControlState.Failed
        };
        if (_powerControlOutcome.State == OrbitPowerControlState.Denied)
            _powerControlOutcome.Detail = DenialDetailKey(result.DenialReason);
    }

    private static string DenialDetailKey(PowerGuardedExecutionDenialReason reason) => reason switch
    {
        PowerGuardedExecutionDenialReason.Expired or PowerGuardedExecutionDenialReason.EvidenceStale => "stale",
        PowerGuardedExecutionDenialReason.Canceled => "canceled",
        PowerGuardedExecutionDenialReason.ReplacedPreview or PowerGuardedExecutionDenialReason.AlreadyConsumed => "superseded",
        PowerGuardedExecutionDenialReason.EvidenceChanged => "changed",
        PowerGuardedExecutionDenialReason.SimulatedEvidence => "simulated",
        PowerGuardedExecutionDenialReason.GrantMismatch or PowerGuardedExecutionDenialReason.GrantNotIssued
            or PowerGuardedExecutionDenialReason.GrantRequired or PowerGuardedExecutionDenialReason.PreviewNotIssued => "grant",
        PowerGuardedExecutionDenialReason.ClockInvalid => "clock",
        PowerGuardedExecutionDenialReason.ConflictingProvenance or PowerGuardedExecutionDenialReason.MissingProvenance => "provenance",
        PowerGuardedExecutionDenialReason.EvidenceTimestampInvalid => "timestamp",
        PowerGuardedExecutionDenialReason.WrongOperation => "wrong",
        _ => "unavailable"
    };

    private void CaptureOrbitPowerReadback(PowerPlanChangePreview? plan, PowerTimeoutChangePreview? timeout,
        PowerGuardedExecutionResult? result, bool exact)
    {
        ClearOrbitPowerReadback();
        if (plan is not null && result?.ActualActiveSchemeGuid is { } guid && guid != Guid.Empty)
        {
            _powerReadbackPlanGuid = guid;
            _powerReadbackPlanName = guid == plan.SelectedSchemeGuid ? plan.SelectedPlanName :
                guid == plan.Evidence.ActiveSchemeGuid ? plan.Evidence.ActivePlanName : null;
        }
        // A stored timeout on a partial apply is not proof of the active timeout.
        // Only a verified exact readback is labeled as the setting now in use.
        if (exact && timeout is not null && result?.ReadBackTimeout is { } value)
        {
            _powerReadbackTarget = timeout.Target;
            _powerReadbackTimeout = value;
        }
    }

    internal void CancelOrbitPowerPreviewAction(object sender, RoutedEventArgs e) => CancelOrbitPowerConfirmation();
    internal void CancelOrbitPowerConfirmation()
    {
        if (!_powerConfirmationInFlight && _powerPlanPreview is null && _powerTimeoutPreview is null) return;
        var inFlight = _powerConfirmationInFlight;
        InvalidateOrbitPowerControlForPresentation();
        if (!inFlight) _powerControlOutcome.State = OrbitPowerControlState.Canceled;
        DiscardOrbitPowerEvidence();
        RenderOrbitPowerDiagnostics(_localization ?? DesktopLocalization.ForCurrentUser());
    }

    internal void InvalidateOrbitPowerControlForSelection()
    {
        if (_powerConfirmationInFlight)
        {
            InvalidateOrbitPowerControlForPresentation();
            DiscardOrbitPowerEvidence();
            return;
        }
        RevokeOrbitPowerGrant();
        _powerControlOutcome.Reset();
        ClearOrbitPowerReadback();
    }

    internal void InvalidateOrbitPowerControlForPresentation()
    {
        ++_powerControlEpoch;
        RevokeOrbitPowerGrant();
        try { _powerConfirmationCancellation?.Cancel(); }
        catch (AggregateException) { }
        // Retain single-flight ownership until the original task actually returns.
        if (_powerConfirmationInFlight)
        {
            _powerControlOutcome.State = OrbitPowerControlState.Uncertain;
            _powerControlOutcome.Detail = string.Empty;
        }
        else if (_powerControlOutcome.State is not (OrbitPowerControlState.Partial or OrbitPowerControlState.Uncertain))
            _powerControlOutcome.Reset();
        ClearOrbitPowerReadback();
    }

    private void RevokeOrbitPowerGrant()
    {
        if (_powerPlanConfirmation is { } plan) PowerConfirmationCoordinator.Cancel(plan);
        if (_powerTimeoutConfirmation is { } timeout) PowerConfirmationCoordinator.Cancel(timeout);
        _powerPlanConfirmation = null;
        _powerTimeoutConfirmation = null;
    }

    private void DiscardOrbitPowerEvidence()
    {
        _powerDiagnosticsLoadVersion++;
        _powerDiagnosticsLoading = false;
        _powerDiagnostics = null;
        _powerPlanCatalog = null;
        _powerPlanPreview = null;
        _powerTimeoutPreview = null;
        _powerPreviewDenial = null;
        _powerPreviewExpired = false;
        ClearOrbitPowerPreviewChoices();
    }

    private void ClearOrbitPowerReadback()
    {
        _powerReadbackPlanGuid = null;
        _powerReadbackPlanName = null;
        _powerReadbackTarget = null;
        _powerReadbackTimeout = null;
    }

    private void DenyOrbitPowerControl(OrbitPowerControlAvailability availability)
    {
        _powerControlOutcome.State = OrbitPowerControlState.Denied;
        _powerControlOutcome.Detail = availability switch
        {
            OrbitPowerControlAvailability.Expired or OrbitPowerControlAvailability.Stale => "stale",
            OrbitPowerControlAvailability.Disconnected => "disconnected",
            OrbitPowerControlAvailability.KillSwitchActive => "kill_switch",
            OrbitPowerControlAvailability.Unavailable => "unavailable",
            _ => "invalid"
        };
    }

    internal void RenderOrbitPowerControlOutcome(DesktopLocalization loc)
    {
        OrbitPowerPreviewOutcomeText.Text = OrbitPowerControlOutcomeText(loc, _powerControlOutcome);
        OrbitPowerPreviewReadbackText.Text = _powerReadbackPlanGuid is { } guid
            ? loc.Text("OrbitPowerPreviewReadbackPlan", _powerReadbackPlanName is { } name ? FormatPlanName(name, guid) : guid.ToString("D"))
            : _powerReadbackTarget is { } target && _powerReadbackTimeout is { } value
                ? loc.Text("OrbitPowerPreviewReadbackTimeout", loc.Text(TimeoutTargetKey(target)), FormatExactTimeout(value, loc.LanguageCode))
                : string.Empty;
    }

    internal void RenderOrbitPowerControlTargets(DesktopLocalization loc)
    {
        OrbitPowerPreviewConfirmAction.Content = loc.Text("OrbitPowerPreviewConfirm");
        OrbitPowerPreviewCancelAction.Content = loc.Text(_powerConfirmationInFlight ? "OrbitPowerControlCancelPending" : "OrbitPowerPreviewCancel");
        AutomationProperties.SetName(OrbitPowerPreviewConfirmAction, (string)OrbitPowerPreviewConfirmAction.Content);
        AutomationProperties.SetName(OrbitPowerPreviewCancelAction, (string)OrbitPowerPreviewCancelAction.Content);
        var plan = _powerPlanPreview;
        var timeout = _powerTimeoutPreview;
        var availability = CurrentPowerAvailability(plan, timeout, OrbitPowerPreviewClock());
        var hasPreview = plan is not null || timeout is not null;
        var evidence = plan?.Evidence ?? timeout?.Evidence;
        OrbitPowerPreviewPlanNameText.Text = plan is not null
            ? loc.Text("OrbitPowerPreviewPlanName", plan.SelectedPlanName)
            : timeout is not null ? loc.Text("OrbitPowerPreviewActivePlan", timeout.Evidence.ActivePlanName) : string.Empty;
        OrbitPowerPreviewPlanGuidText.Text = evidence is null ? string.Empty :
            loc.Text("OrbitPowerPreviewPlanGuid", (plan?.SelectedSchemeGuid ?? evidence.ActiveSchemeGuid).ToString("D"));
        OrbitPowerPreviewTimeoutText.Text = timeout is null ? string.Empty
            : loc.Text("OrbitPowerPreviewTargetValue", loc.Text(TimeoutTargetKey(timeout.Target)));
        OrbitPowerPreviewTargetText.Text = timeout is null ? string.Empty
            : loc.Text("OrbitPowerPreviewCurrentRequested", FormatExactTimeout(timeout.CurrentTimeout, loc.LanguageCode),
                FormatExactTimeout(timeout.RequestedTimeout, loc.LanguageCode));
        OrbitPowerPreviewPlanNameText.Visibility = hasPreview ? Visibility.Visible : Visibility.Collapsed;
        OrbitPowerPreviewPlanGuidText.Visibility = hasPreview ? Visibility.Visible : Visibility.Collapsed;
        OrbitPowerPreviewTimeoutText.Visibility = timeout is null ? Visibility.Collapsed : Visibility.Visible;
        OrbitPowerPreviewTargetText.Visibility = timeout is null ? Visibility.Collapsed : Visibility.Visible;
        OrbitPowerPreviewConfirmAction.Visibility = availability == OrbitPowerControlAvailability.Ready && !_powerConfirmationInFlight
            ? Visibility.Visible : Visibility.Collapsed;
        OrbitPowerPreviewConfirmAction.IsEnabled = availability == OrbitPowerControlAvailability.Ready && !_powerConfirmationInFlight;
        OrbitPowerPreviewCancelAction.Visibility = hasPreview || _powerConfirmationInFlight ? Visibility.Visible : Visibility.Collapsed;
        OrbitPowerPreviewCancelAction.IsEnabled = (hasPreview || _powerConfirmationInFlight) && _powerConfirmationCancellation?.IsCancellationRequested != true;
        RenderOrbitPowerControlOutcome(loc);
    }

    private OrbitPowerControlAvailability CurrentPowerAvailability(PowerPlanChangePreview? plan, PowerTimeoutChangePreview? timeout, DateTimeOffset now)
    {
        if (PowerDiagnosticsService is null || PowerDiagnosticsService.IsSimulated || !IsPowerControlPresentationAvailable())
            return OrbitPowerControlAvailability.Unavailable;
        if (!IsPowerControlConnected()) return OrbitPowerControlAvailability.Disconnected;
        if (IsPowerKillSwitchActive()) return OrbitPowerControlAvailability.KillSwitchActive;
        if (_powerControlHighWater is { } high && now.ToUniversalTime() < high)
            return OrbitPowerControlAvailability.Stale;
        if (!SelectionMatches(plan, timeout)) return OrbitPowerControlAvailability.InvalidSelection;
        var available = OrbitPowerControlAvailabilityOf(_powerDiagnostics, _powerPlanCatalog,
            plan is not null ? OrbitPowerPreviewConfirmationKind.Plan : timeout is not null ? OrbitPowerPreviewConfirmationKind.Timeout : null,
            plan, timeout, now);
        if (available == OrbitPowerControlAvailability.Ready) _powerControlHighWater = now.ToUniversalTime();
        return available;
    }

    private bool SelectionMatches(PowerPlanChangePreview? plan, PowerTimeoutChangePreview? timeout)
    {
        if (OrbitPowerPreviewChoice.SelectedItem is not OrbitPowerPreviewOption choice) return false;
        if (plan is not null)
            return ReferenceEquals(plan, _powerPlanPreview) && _powerTimeoutPreview is null &&
                choice.Kind == OrbitPowerPreviewKind.Plan && choice.PlanGuid == plan.SelectedSchemeGuid;
        return timeout is not null && ReferenceEquals(timeout, _powerTimeoutPreview) && _powerPlanPreview is null &&
            choice.Target == timeout.Target && choice.TimeoutOption == timeout.RequestedChoice;
    }

    internal static string OrbitPowerControlOutcomeText(DesktopLocalization loc, OrbitPowerControlOutcome outcome) =>
        outcome.State switch
        {
            OrbitPowerControlState.Idle => string.Empty,
            OrbitPowerControlState.InFlight => loc.Text("OrbitPowerControlInFlight"),
            OrbitPowerControlState.Canceled => loc.Text("OrbitPowerControlCanceled"),
            OrbitPowerControlState.Succeeded => loc.Text("OrbitPowerControlSucceeded"),
            OrbitPowerControlState.Partial => loc.Text("OrbitPowerControlPartial"),
            OrbitPowerControlState.Uncertain => loc.Text("OrbitPowerControlUncertain"),
            OrbitPowerControlState.Failed => loc.Text("OrbitPowerControlFailed"),
            OrbitPowerControlState.Unsupported => loc.Text("OrbitPowerControlUnsupported"),
            OrbitPowerControlState.Denied => loc.Text(outcome.Detail switch
            {
                "stale" => "OrbitPowerControlDeniedStale",
                "canceled" => "OrbitPowerControlDeniedCancelled",
                "superseded" => "OrbitPowerControlDeniedSuperseded",
                "changed" => "OrbitPowerControlDeniedChangedEvidence",
                "simulated" => "OrbitPowerControlDeniedSimulated",
                "grant" => "OrbitPowerControlDeniedGrant",
                "clock" => "OrbitPowerControlDeniedClock",
                "provenance" => "OrbitPowerControlDeniedProvenance",
                "timestamp" => "OrbitPowerControlDeniedTimestamp",
                "wrong" => "OrbitPowerControlDeniedWrongOperation",
                "disconnected" => "OrbitPowerControlDeniedDisconnected",
                "kill_switch" => "OrbitPowerControlDeniedKillSwitch",
                "unavailable" => "OrbitPowerControlDeniedUnavailable",
                "invalid" => "OrbitPowerControlDeniedInvalidSelection",
                _ => "OrbitPowerControlDenied"
            }),
            _ => string.Empty
        };

    internal static OrbitPowerControlAvailability OrbitPowerControlAvailabilityOf(
        PowerDiagnosticsSnapshot? diagnostics, PowerPlanCatalogRead? catalog,
        OrbitPowerPreviewConfirmationKind? kind, PowerPlanChangePreview? plan, PowerTimeoutChangePreview? timeout,
        DateTimeOffset now)
    {
        if (diagnostics is null || catalog is null || diagnostics.IsSimulated ||
            diagnostics.RunState != DiagnosticsRunState.Succeeded)
            return OrbitPowerControlAvailability.Unavailable;
        var evidence = kind == OrbitPowerPreviewConfirmationKind.Plan ? plan?.Evidence :
            kind == OrbitPowerPreviewConfirmationKind.Timeout ? timeout?.Evidence : null;
        if (evidence is null) return OrbitPowerControlAvailability.InvalidSelection;
        if (now < evidence.PreparedAtUtc || now >= evidence.ExpiresAtUtc) return OrbitPowerControlAvailability.Expired;
        if (diagnostics.MeasuredAtUtc != evidence.DiagnosticsMeasuredAtUtc || catalog.CapturedAtUtc != evidence.CatalogCapturedAtUtc ||
            diagnostics.PowerPlan?.SchemeGuid != evidence.ActiveSchemeGuid || catalog.Catalog.ActiveSchemeGuid != evidence.ActiveSchemeGuid)
            return OrbitPowerControlAvailability.Stale;
        if (diagnostics.MeasuredAtUtc == default || diagnostics.MeasuredAtUtc > now ||
            now - diagnostics.MeasuredAtUtc >= PowerControlPreviewBuilder.PreviewLifetime ||
            catalog.CapturedAtUtc == default || catalog.CapturedAtUtc > now ||
            now - catalog.CapturedAtUtc >= PowerControlPreviewBuilder.PreviewLifetime)
            return OrbitPowerControlAvailability.Stale;
        if (plan is not null && (plan.SelectedSchemeGuid == Guid.Empty || plan.SelectedSchemeGuid == evidence.ActiveSchemeGuid))
            return OrbitPowerControlAvailability.InvalidSelection;
        if (timeout is not null && timeout.CurrentTimeout == timeout.RequestedTimeout)
            return OrbitPowerControlAvailability.InvalidSelection;
        return OrbitPowerControlAvailability.Ready;
    }
}
