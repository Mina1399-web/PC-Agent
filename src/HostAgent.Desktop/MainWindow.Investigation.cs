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
    private string? _windowsInvestigationAnnouncementState;
    private DateTimeOffset? _windowsInvestigationReceivedAtUtc;

    private async Task LoadWindowsInvestigation()
    {
        _windowsInvestigationRequested = true;
        _windowsInvestigationLoading = true;
        _windowsInvestigationFailed = false;
        _windowsInvestigation = null;
        _windowsInvestigationAnnouncementState = null;
        _windowsInvestigationReceivedAtUtc = null;
        RenderWindowsInvestigation();
        try
        {
            var outcome = await _controller.ReadOutcomeAsync<ViewInvestigation>("investigate", new { }, _closing.Token);
            _windowsInvestigationReceivedAtUtc = _utcNow();
            _windowsInvestigation = outcome.Value;
            _windowsInvestigationFailed = outcome.Failed;
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { return; }
        catch (OperationCanceledException)
        {
            _windowsInvestigationReceivedAtUtc = _utcNow();
            _windowsInvestigationFailed = true;
        }
        catch
        {
            _windowsInvestigationReceivedAtUtc = _utcNow();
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
            _windowsInvestigationAnnouncementState = null;
            WindowsInvestigationStatus.Text = "";
            WindowsInvestigationDetails.Text = "";
            WindowsInvestigationDetailsExpander.Visibility = Visibility.Collapsed;
            return;
        }

        if (_windowsInvestigationLoading)
        {
            _windowsInvestigationAnnouncementState = "loading";
            WindowsInvestigationStatus.Text = T("InvestigationLoading");
            WindowsInvestigationDetails.Text = "";
            WindowsInvestigationDetailsExpander.Visibility = Visibility.Collapsed;
            return;
        }

        if (_windowsInvestigationFailed)
        {
            _windowsInvestigationAnnouncementState = "failed";
            WindowsInvestigationStatus.Text = InvestigationAttemptStatus("InvestigationFailed");
            WindowsInvestigationDetails.Text = "";
            WindowsInvestigationDetailsExpander.Visibility = Visibility.Collapsed;
            return;
        }

        if (_windowsInvestigation is not { } result)
        {
            _windowsInvestigationAnnouncementState = "unavailable";
            WindowsInvestigationStatus.Text = InvestigationAttemptStatus("InvestigationUnavailable");
            WindowsInvestigationDetails.Text = T("InvestigationUnavailableNextStep");
            WindowsInvestigationDetailsExpander.Visibility = Visibility.Visible;
            return;
        }

        var now = _utcNow();
        var eventState = InvestigationStateAt(result.EventData, now);
        var systemState = result.SystemData is { } system ? InvestigationStateAt(system, now) : null;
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

        var queryTime = LocalTime(result.AtUtc);
        var announcementState = $"{outcomeKey}|{eventState?.Status}|{systemState?.Status}|{result.Events.Count}|{queryTime}";
        if (!string.Equals(_windowsInvestigationAnnouncementState, announcementState, StringComparison.Ordinal))
        {
            WindowsInvestigationStatus.Text = result.Events.Count == 0
                ? T(outcomeKey, queryTime, CoverageText(eventState))
                : T(outcomeKey, result.Events.Count, queryTime, CoverageText(eventState));
            _windowsInvestigationAnnouncementState = announcementState;
        }
        var detailLines = new System.Collections.Generic.List<string>
        {
            T("InvestigationQueryTime", LocalTime(result.AtUtc)),
            T("InvestigationEventCoverage", CoverageText(eventState)),
            eventState?.AtUtc is { } eventSample ? T("InvestigationEventSampleTime", LocalTime(eventSample), AgeText(eventSample, now))
                : T("InvestigationEventSampleTimeUnknown"),
            systemState is { } currentSystemState
                ? T("InvestigationSystemEvidence", DataTrustDisplay.Describe(Localization, currentSystemState))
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
            : T("InvestigationLifecycleUnavailable", systemState is { } currentLifecycleState
                ? DataTrustDisplay.Describe(Localization, currentLifecycleState)
                : T("DataTrustUnknown"))));
        detailLines.Add(T("InvestigationLimitations"));
        WindowsInvestigationDetails.Text = string.Join(Environment.NewLine, detailLines);
        WindowsInvestigationDetailsExpander.Visibility = Visibility.Visible;
    }

    private string CoverageText(ViewDataState? state) =>
        DataTrustDisplay.Describe(Localization, state);

    private string InvestigationAttemptStatus(string key) =>
        _windowsInvestigationReceivedAtUtc is { } completedAt
            ? T(key) + Environment.NewLine + T("InvestigationAttemptCompletedAt", LocalTime(completedAt))
            : T(key);

    private ViewDataState? InvestigationStateAt(ViewDataState? state, DateTimeOffset now)
    {
        if (state?.AtUtc is { } sampledAt && _windowsInvestigationReceivedAtUtc is { } receivedAt && sampledAt > receivedAt)
            return state with { Status = "unknown", Reason = "future_timestamp" };
        return SituationSubsystemView.CurrentState(state, now);
    }

    private string LocalTime(DateTimeOffset at) => DesktopLocalization.FormatLocalTimestamp(at, Localization.Culture);

    private string AgeText(DateTimeOffset sampled, DateTimeOffset now) => sampled > now
        ? T("DataTrustUnknown")
        : T("NetDetailSampleAge", (now - sampled).TotalMinutes.ToString("0.#", Localization.Culture));
}
