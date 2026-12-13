using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using HostAgent.Core.Dashboard;

namespace HostAgent.Desktop;

public partial class MainWindow
{
    private ViewInvestigation? _windowsInvestigation;
    private bool _windowsInvestigationRequested;
    private bool _windowsInvestigationLoading;
    private bool _windowsInvestigationFailed;

    private async Task LoadWindowsInvestigation()
    {
        _windowsInvestigationRequested = true;
        _windowsInvestigationLoading = true;
        _windowsInvestigationFailed = false;
        _windowsInvestigation = null;
        RenderWindowsInvestigation();
        try
        {
            var outcome = await _controller.ReadOutcomeAsync<ViewInvestigation>("investigate", new { }, _closing.Token);
            _windowsInvestigation = outcome.Value;
            _windowsInvestigationFailed = outcome.Failed;
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { return; }
        catch (OperationCanceledException)
        {
            _windowsInvestigationFailed = true;
        }
        catch
        {
            _windowsInvestigationFailed = true;
        }
        if (_closing.IsCancellationRequested) return;
        _windowsInvestigationLoading = false;
        RenderWindowsInvestigation();
    }

    private void RenderWindowsInvestigation()
    {
        if (!_windowsInvestigationRequested)
        {
            WindowsInvestigationStatus.Text = "";
            WindowsInvestigationDetails.Text = "";
            WindowsInvestigationDetailsExpander.Visibility = Visibility.Collapsed;
            return;
        }

        if (_windowsInvestigationLoading)
        {
            WindowsInvestigationStatus.Text = T("InvestigationLoading");
            WindowsInvestigationDetails.Text = "";
            WindowsInvestigationDetailsExpander.Visibility = Visibility.Collapsed;
            return;
        }

        if (_windowsInvestigationFailed)
        {
            WindowsInvestigationStatus.Text = T("InvestigationFailed");
            WindowsInvestigationDetails.Text = "";
            WindowsInvestigationDetailsExpander.Visibility = Visibility.Collapsed;
            return;
        }

        if (_windowsInvestigation is not { } result)
        {
            WindowsInvestigationStatus.Text = T("InvestigationUnavailable");
            WindowsInvestigationDetails.Text = T("InvestigationUnavailableNextStep");
            WindowsInvestigationDetailsExpander.Visibility = Visibility.Visible;
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var eventState = SituationSubsystemView.CurrentState(result.EventData, now);
        string outcomeKey;
        if (result.Events.Count > 0)
        {
            outcomeKey = eventState?.Status switch
            {
                "available" => "InvestigationRecordsFound",
                "partial" => "InvestigationRecordsFoundPartial",
                _ => "InvestigationRecordsFoundCoverageUnknown"
            };
        }
        else
        {
            outcomeKey = eventState?.Status switch
            {
                "available" => "InvestigationNoMatchesComplete",
                "partial" => "InvestigationNoMatchesPartial",
                "stale" => "InvestigationNoMatchesStale",
                "unavailable" => "InvestigationNoMatchesUnavailable",
                _ => "InvestigationNoMatchesUnknown"
            };
        }

        WindowsInvestigationStatus.Text = T(outcomeKey, result.Events.Count,
            LocalTime(result.AtUtc), CoverageText(eventState, now));
        var detailLines = new System.Collections.Generic.List<string>
        {
            T("InvestigationQueryTime", LocalTime(result.AtUtc)),
            T("InvestigationEventCoverage", CoverageText(eventState, now)),
            eventState?.AtUtc is { } eventSample ? T("InvestigationEventSampleTime", LocalTime(eventSample), AgeText(eventSample, now))
                : T("InvestigationEventSampleTimeUnknown"),
            result.SystemData is { } systemData
                ? T("InvestigationSystemEvidence", DataTrustDisplay.Describe(Localization,
                    SituationSubsystemView.CurrentState(systemData, now)))
                : T("InvestigationSystemEvidenceUnknown"),
            ""
        };
        detailLines.AddRange(result.Events.Select(item => T("InvestigationSavedEvent",
            item.EventId, item.RecordId?.ToString(Localization.Culture) ?? T("DataTrustUnknown"),
            LocalTime(item.AtUtc), item.BugCheckCode is { } code ? "0x" + code.ToString("X", Localization.Culture) : T("DataTrustUnknown"))));
        if (result.Events.Count == 0)
            detailLines.Add(T("InvestigationNoSavedEventRows"));
        detailLines.Add(T("InvestigationLastLifecycleEvent", result.LastSystemLifecycleEvent is { } lifecycle
            ? T("InvestigationLifecycleAvailable", lifecycle.EventId, lifecycle.Provider,
                lifecycle.OccurredAtUtc is { } occurred ? LocalTime(occurred) : T("DataTrustUnknown"))
            : T("InvestigationLifecycleUnavailable", result.SystemData is { } state
                ? DataTrustDisplay.Describe(Localization, SituationSubsystemView.CurrentState(state, now))
                : T("DataTrustUnknown"))));
        detailLines.Add(T("InvestigationLimitations"));
        WindowsInvestigationDetails.Text = string.Join(Environment.NewLine, detailLines);
        WindowsInvestigationDetailsExpander.Visibility = Visibility.Visible;
    }

    private string CoverageText(ViewDataState? state, DateTimeOffset now) =>
        DataTrustDisplay.Describe(Localization, state is null ? null : SituationSubsystemView.CurrentState(state, now));

    private string LocalTime(DateTimeOffset at) => at.ToLocalTime().ToString("G zzz", Localization.Culture);

    private string AgeText(DateTimeOffset sampled, DateTimeOffset now) => sampled > now
        ? T("DataTrustUnknown")
        : T("NetDetailSampleAge", (now - sampled).TotalMinutes.ToString("0.#", Localization.Culture));
}
