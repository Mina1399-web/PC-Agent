using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Services;

namespace HostAgent.Desktop;

public partial class DeviceCenterWindow
{
    private long _printerSelectionGeneration;
    private sealed record PrinterJobRow(PrinterJobControlTarget Target, string Label);

    private void RenderPrinterJobChoices(PrinterSnapshot snapshot)
    {
        ++_printerSelectionGeneration;
        PrinterJobSelector.ItemsSource = snapshot.Printers.Take(PrinterJobControlPreview.MaxPrinters)
            .SelectMany(printer => (printer.NativeControlJobs ?? []).Take(PrinterJobDisplayLimit).Select(job => new PrinterJobRow(
                new PrinterJobControlTarget(printer.Identity.StableId, printer.IdentityFingerprint, job.JobId,
                    job.IdentityFingerprint, job.SubmittedAt),
                $"{printer.DisplayName} [{printer.Identity.StableId}] / {T("PrintersJobId")}: {job.JobId} / {T(PrintJobStateKey(job.State))} / " +
                    (job.SubmittedAt is { } time ? FormatTime(time) : T("PrintersUnknown")))))
            .ToArray();
        PrinterJobSelector.SelectedItem = null;
        UpdatePrinterJobActionEnabled();
    }

    private void PrinterJobSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ++_printerSelectionGeneration;
        UpdatePrinterJobActionEnabled();
    }

    private void UpdatePrinterJobActionEnabled(bool actionsEnabled = true)
    {
        if (PrinterPauseJobButton is null || PrinterResumeJobButton is null || PrinterJobSelector is null) return;
        var eligible = actionsEnabled && !_operationInProgress && !_refreshInProgress && !_showingStale &&
            _actions?.PreparePrinterJob is not null && _actions.ConfirmPrinterJob is not null && _snapshot is not null;
        var row = PrinterJobSelector.SelectedItem as PrinterJobRow;
        PrinterPauseJobButton.IsEnabled = eligible && row is not null && PrinterJobControl.CanRequest(_snapshot!.Printers,
            row.Target, PrinterJobControlAction.Pause, DateTimeOffset.UtcNow);
        PrinterResumeJobButton.IsEnabled = eligible && row is not null && PrinterJobControl.CanRequest(_snapshot!.Printers,
            row.Target, PrinterJobControlAction.Resume, DateTimeOffset.UtcNow);
        PrinterJobSelector.IsEnabled = !_operationInProgress && !_refreshInProgress;
    }

    private async void PrinterPauseJobButton_Click(object sender, RoutedEventArgs e) =>
        await RunPrinterJobAsync(PrinterJobControlAction.Pause);
    private async void PrinterResumeJobButton_Click(object sender, RoutedEventArgs e) =>
        await RunPrinterJobAsync(PrinterJobControlAction.Resume);

    private async Task RunPrinterJobAsync(PrinterJobControlAction action)
    {
        if (_operationInProgress) return;
        if (_actions?.PreparePrinterJob is null || _actions.ConfirmPrinterJob is null || !IsLoaded ||
            _refreshInProgress || _showingStale || _snapshot is not { } snapshot ||
            PrinterJobSelector.SelectedItem is not PrinterJobRow row ||
            !PrinterJobControl.CanRequest(snapshot.Printers, row.Target, action, DateTimeOffset.UtcNow))
        {
            if (IsLoaded) { PrintersOperationStatusText.Text = T("OpStaleIdentity"); UpdatePrinterJobActionEnabled(); }
            return;
        }

        var viewGeneration = _viewGeneration;
        var selectionGeneration = _printerSelectionGeneration;
        bool IsExactSelection() => IsLoaded && !_windowLifetime.IsCancellationRequested && !_refreshInProgress && !_showingStale &&
            viewGeneration == _viewGeneration && selectionGeneration == _printerSelectionGeneration &&
            ReferenceEquals(snapshot, _snapshot) && ReferenceEquals(row, PrinterJobSelector.SelectedItem) &&
            PrinterJobControl.CanRequest(snapshot.Printers, row.Target, action, DateTimeOffset.UtcNow);
        _operationInProgress = true;
        SetOperationButtonsEnabled(false);
        try
        {
            PrintersOperationStatusText.Text = T("OpInProgress");
            var preparation = await _actions.PreparePrinterJob(snapshot.Printers, row.Target, action, _windowLifetime.Token);
            await using var prepared = preparation.Prepared;
            if (!IsLoaded) return;
            if (prepared is null)
            {
                PrintersOperationStatusText.Text = DeviceCenterViewLogic.DescribeOperationResult(_localization, preparation.Result);
                return;
            }
            if (prepared.Target != row.Target || prepared.Action != action ||
                preparation.Result.Outcome != OperationOutcome.ConfirmationRequired || !IsExactSelection() ||
                prepared.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            {
                PrintersOperationStatusText.Text = T("OpStaleIdentity");
                return;
            }
            var question = T(action == PrinterJobControlAction.Pause ? "ConfirmPrinterPauseJob" : "ConfirmPrinterResumeJob") +
                Environment.NewLine + row.Label;
            if (!_actions.ConfirmPrinterJob(question))
            {
                PrintersOperationStatusText.Text = T("OpCancelled");
                return;
            }
            if (!IsExactSelection() || prepared.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            {
                if (IsLoaded) PrintersOperationStatusText.Text = T("OpStaleIdentity");
                return;
            }
            var result = await prepared.CompleteAsync(true, _windowLifetime.Token);
            if (!IsLoaded) return;
            PrintersOperationStatusText.Text = DeviceCenterViewLogic.DescribeOperationResult(_localization, result);
            if (DeviceCenterViewLogic.RequiresRefreshAfterOperation(result)) await RefreshAsync();
        }
        catch (OperationCanceledException) { if (IsLoaded) PrintersOperationStatusText.Text = T("OpCancelled"); }
        catch (Exception) { if (IsLoaded) PrintersOperationStatusText.Text = T("OpFailed") + " / " + T("ErrApiFailure"); }
        finally
        {
            _operationInProgress = false;
            if (IsLoaded) SetOperationButtonsEnabled(_actions is not null);
        }
    }
}
