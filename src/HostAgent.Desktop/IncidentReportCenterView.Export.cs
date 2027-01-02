using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using HostAgent.Core.Dashboard;
using HostAgent.IncidentReportCenter;
using HostAgent.IncidentReportCenter.Dashboard;

namespace HostAgent.Desktop;

public partial class IncidentReportCenterView
{
    private sealed record ExportContext(long Generation, string IncidentId, ViewIncidentDetail Detail,
        IncidentReportPreview Preview, ReportLanguage Language, Func<bool> AuthorityCurrent);
    private sealed record PendingExport(ExportContext Context, IncidentExportPreparation Preparation,
        IncidentExportDestination Destination, DateTimeOffset ExpiresAtUtc);

    private IIncidentExportController? _exportController;
    private IIncidentExportDestinationDialog? _destinationDialog;
    private Func<string?, ViewIncidentDetail?, bool>? _exportSourceCurrent;
    private Func<bool>? _exportHostActive;
    private Func<string, ViewIncidentDetail, Func<bool>?>? _captureExportAuthority;
    private Func<DateTimeOffset> _exportClock = static () => DateTimeOffset.UtcNow;
    private DateTimeOffset? _lastExportClock;
    private long _exportGeneration;
    private string? _lastExportStatusKey;
    private bool _exportDialogInFlight, _exportResolveInFlight, _exportWriteInFlight;
    private PendingExport? _pendingConfirmation, _visibleWrite;
    private CancellationTokenSource? _exportResolveCancellation, _exportWriteCancellation;
    private DispatcherTimer? _exportTimer;

    internal IIncidentExportController? ExportController => _exportController;
    internal IIncidentExportDestinationDialog? ExportDestinationDialogForTests() => _destinationDialog;

    internal void BindExportController(IIncidentExportController controller,
        IIncidentExportDestinationDialog destinationDialog,
        Func<string?, ViewIncidentDetail?, bool> sourceCurrent,
        Func<bool> hostActive, Func<DateTimeOffset> clock,
        Func<string, ViewIncidentDetail, Func<bool>?> captureAuthority)
    {
        InvalidatePendingExport();
        _exportController = controller;
        _destinationDialog = destinationDialog;
        _exportSourceCurrent = sourceCurrent;
        _exportHostActive = hostActive;
        _exportClock = clock;
        _captureExportAuthority = captureAuthority;
        _lastExportClock = null;
        RenderExport();
    }

    private bool ExportContextAvailable() => _preview is not null && ExportSelectionAvailable();

    private bool ExportSelectionAvailable()
    {
        try
        {
            return _exportController is not null && _destinationDialog is not null && Visibility == Visibility.Visible &&
                _exportHostActive?.Invoke() == true && _selectedIncidentId is not null &&
                _selectedDetail is not null && _exportSourceCurrent?.Invoke(_selectedIncidentId, _selectedDetail) == true;
        }
        catch { return false; }
    }

    private ExportContext? CaptureExportContext() => ExportContextAvailable() && _preview is { } preview &&
        _selectedDetail is { } detail && _selectedIncidentId is { } incidentId &&
        _captureExportAuthority?.Invoke(incidentId, detail) is { } authority && authority()
        ? new(_exportGeneration, incidentId, detail, preview, ReportLanguage, authority) : null;

    private bool ContextUnchanged(ExportContext context) => ExportContextAvailable() && context.AuthorityCurrent() &&
        context.Generation == _exportGeneration && string.Equals(context.IncidentId, _selectedIncidentId, StringComparison.Ordinal) &&
        ReferenceEquals(context.Detail, _selectedDetail) && ReferenceEquals(context.Preview, _preview) && context.Language == ReportLanguage;

    private bool ExportWriteBusy => _exportWriteInFlight || _exportController?.IsWriteInFlight == true;

    private bool TryExportClock(DateTimeOffset nowUtc, out DateTimeOffset now)
    {
        now = nowUtc.ToUniversalTime();
        if (now == default || (_lastExportClock is { } last && now < last)) return false;
        _lastExportClock = now;
        return true;
    }

    private bool TryExportClock(out DateTimeOffset now)
    {
        try { return TryExportClock(_exportClock(), out now); }
        catch { now = default; return false; }
    }

    internal async Task<bool> ChooseExportDestinationAsync(string directoryPath, string fileName, DateTimeOffset nowUtc)
    {
        if (ExportWriteBusy || _exportResolveInFlight || _exportDialogInFlight) return false;
        if (!TryExportClock(nowUtc, out _))
        {
            InvalidatePendingExport();
            _lastExportStatusKey = "StatusExportExpired";
            RenderExport();
            return false;
        }
        InvalidatePendingExport();
        if (CaptureExportContext() is not { } context || _exportController is not { } controller) return false;
        var cts = new CancellationTokenSource();
        _exportResolveCancellation = cts;
        _exportResolveInFlight = true;
        RenderExport();
        try
        {
            var resolution = await controller.ResolveAsync(directoryPath, fileName, cts.Token);
            if (cts.IsCancellationRequested || !ContextUnchanged(context)) return false;
            if (resolution.Destination is not { } destination || resolution.DenialReason != IncidentExportUiDestinationDenialReason.None)
            {
                _lastExportStatusKey = DestinationDenialStatus(resolution.DenialReason);
                return false;
            }
            if (!TryExportClock(out var now) || now < destination.IssuedAtUtc || now >= destination.ExpiresAtUtc ||
                IncidentDetailReportSourceAdapter.TryAdapt(context.IncidentId, context.Detail, now) is not { } source)
            {
                _lastExportStatusKey = "StatusExportIncidentInvalid";
                return false;
            }
            // Prepare from the exact selected detail with the coordinator's clock. Display
            // the authoritative preparation, not a prior read-only preview evaluated earlier.
            var preparation = controller.Prepare(source, context.Language, destination);
            if (!TryExportClock(out now) || !ContextUnchanged(context) ||
                preparation.PreparedAtUtc < destination.IssuedAtUtc || preparation.PreparedAtUtc > now ||
                preparation.ExpiresAtUtc <= now || preparation.Display.Language != context.Language ||
                !preparation.Display.ConfirmationRequired || !DisplayDigestMatches(preparation))
            {
                controller.CancelPending();
                _lastExportStatusKey = "StatusExportIncidentInvalid";
                return false;
            }
            var expires = preparation.ExpiresAtUtc < destination.ExpiresAtUtc
                ? preparation.ExpiresAtUtc : destination.ExpiresAtUtc;
            _pendingConfirmation = new(context, preparation, destination, expires);
            _lastExportStatusKey = "StatusExportPending";
            return true;
        }
        catch
        {
            controller.CancelPending();
            if (ContextUnchanged(context))
                _lastExportStatusKey = cts.IsCancellationRequested ? "StatusExportCanceled" : "StatusExportDestinationInvalid";
            return false;
        }
        finally
        {
            _exportResolveInFlight = false;
            _exportResolveCancellation = null;
            var reveal = !cts.IsCancellationRequested && _exportGeneration == context.Generation;
            cts.Dispose();
            RenderExport();
            if (reveal) RevealExportReview();
        }
    }

    private static string DestinationDenialStatus(IncidentExportUiDestinationDenialReason reason) => reason switch
    {
        IncidentExportUiDestinationDenialReason.DirectoryNotTrusted => "StatusExportDestinationPrivateRequired",
        IncidentExportUiDestinationDenialReason.ReparsePointLeaf or IncidentExportUiDestinationDenialReason.ReparsePointAncestor
            or IncidentExportUiDestinationDenialReason.DirectoryPathNotLocalFixed => "StatusExportDestinationLocalRequired",
        IncidentExportUiDestinationDenialReason.LeafAlreadyExists => "StatusExportDestinationAlreadyExists",
        IncidentExportUiDestinationDenialReason.DirectoryMissing => "StatusExportDestinationFolderMissing",
        IncidentExportUiDestinationDenialReason.FileNameInvalid or IncidentExportUiDestinationDenialReason.FileNameTooLong
            or IncidentExportUiDestinationDenialReason.FileNameReserved or IncidentExportUiDestinationDenialReason.FileNameHasAds
            or IncidentExportUiDestinationDenialReason.FileNameNotCanonical or IncidentExportUiDestinationDenialReason.FileNameNotJson
            => "StatusExportDestinationFilenameInvalid",
        IncidentExportUiDestinationDenialReason.EvidenceChanged or IncidentExportUiDestinationDenialReason.EvidenceStale
            or IncidentExportUiDestinationDenialReason.EvidenceFromFuture or IncidentExportUiDestinationDenialReason.LifetimeInvalid
            => "StatusExportDestinationRecheck",
        _ => "StatusExportDestinationInvalid"
    };

    private static bool DisplayDigestMatches(IncidentExportPreparation preparation) =>
        string.Equals(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(preparation.Display.JsonPreview))),
            preparation.PayloadSha256, StringComparison.Ordinal);

    private static bool PayloadMatches(IncidentExportApprovedPayload payload, PendingExport pending, DateTimeOffset now) =>
        string.Equals(payload.PreparationId, pending.Preparation.PreparationId, StringComparison.Ordinal) &&
        string.Equals(payload.PayloadSha256, pending.Preparation.PayloadSha256, StringComparison.Ordinal) &&
        payload.Display.Language == pending.Context.Language && payload.PreparedAtUtc == pending.Preparation.PreparedAtUtc &&
        payload.ApprovedAtUtc >= payload.PreparedAtUtc && payload.ApprovedAtUtc <= now &&
        payload.ExpiresAtUtc == pending.Preparation.ExpiresAtUtc && now < pending.ExpiresAtUtc &&
        payload.Utf8Bytes.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(pending.Preparation.Display.JsonPreview));

    internal async Task<bool> ConfirmExportAsync(DateTimeOffset nowUtc)
    {
        if (ExportWriteBusy || _exportResolveInFlight || _exportDialogInFlight ||
            _pendingConfirmation is not { } pending || _exportController is not { } controller) return false;
        if (!TryExportClock(nowUtc, out var now) || !IsPendingCurrent(pending, now))
        {
            InvalidatePendingExport();
            _lastExportStatusKey = "StatusExportExpired";
            RenderExport();
            return false;
        }

        // Consume pending UI consent before yielding or calling any writer. No reentrant confirmation.
        _pendingConfirmation = null;
        IncidentExportApprovedPayload? payload;
        try
        {
            var grant = controller.GrantConsent(pending.Preparation, pending.Destination);
            var approved = controller.Confirm(pending.Preparation, grant, pending.Destination);
            payload = approved.Status == IncidentExportConfirmationStatus.Approved &&
                approved.DenialReason == IncidentExportDenialReason.None ? approved.Payload : null;
            if (payload is null || !TryExportClock(out now) || !IsPendingCurrent(pending, now) || !PayloadMatches(payload, pending, now))
                throw new InvalidOperationException();
        }
        catch
        {
            InvalidatePendingExport();
            _lastExportStatusKey = "StatusExportDenied";
            RenderExport();
            return false;
        }

        var cts = new CancellationTokenSource();
        _exportWriteCancellation = cts;
        _exportWriteInFlight = true;
        _visibleWrite = pending;
        _lastExportStatusKey = "StatusExportWriting";
        RenderExport();
        try
        {
            if (!TryExportClock(out now) || !IsPendingCurrent(pending, now) || cts.IsCancellationRequested)
            {
                _lastExportStatusKey = "StatusExportCanceled";
                return false;
            }
            var operationToken = cts.Token;
            var authorityCurrent = pending.Context.AuthorityCurrent;
            // Captures only immutable connection authority and the cancellation
            // token. Never touch WPF objects from the native writer callback.
            var result = await controller.WriteAsync(payload, pending.Destination, operationToken,
                () => !operationToken.IsCancellationRequested && authorityCurrent());
            if (!ContextUnchanged(pending.Context) || cts.IsCancellationRequested || !TryExportClock(out now))
            {
                // The worker may have progressed before invalidation; never show a success
                // for a changed/hidden/closed context or a clean cancellation without proof.
                _lastExportStatusKey = "StatusExportUncertain";
                return false;
            }
            var receipt = result.Receipt;
            var success = result.Status == IncidentExportLocalWriteStatus.Succeeded &&
                result.Reason == IncidentExportLocalWriteDenialReason.None && !result.UnderlyingOutcomeUnknown &&
                receipt is not null && receipt.ReservationId != Guid.Empty &&
                string.Equals(receipt.PreparationId, pending.Preparation.PreparationId, StringComparison.Ordinal) &&
                string.Equals(receipt.ContentSha256, pending.Preparation.PayloadSha256, StringComparison.Ordinal) &&
                string.Equals(receipt.DestinationSha256, pending.Destination.DestinationSha256, StringComparison.Ordinal) &&
                receipt.ContentByteLength == payload.Utf8Bytes.Length && receipt.VerifiedAtUtc >= payload.ApprovedAtUtc &&
                receipt.VerifiedAtUtc < pending.ExpiresAtUtc && receipt.VerifiedAtUtc <= now;
            _lastExportStatusKey = success ? "StatusExportSucceeded" : OutcomeStatus(result);
            return success;
        }
        catch
        {
            _lastExportStatusKey = "StatusExportUncertain";
            return false;
        }
        finally
        {
            _exportWriteInFlight = false;
            _exportWriteCancellation = null;
            _visibleWrite = null;
            cts.Dispose();
            controller.CancelPending();
            RenderExport();
        }
    }

    private static string OutcomeStatus(IncidentExportUiWriteResult result)
    {
        if (result.UnderlyingOutcomeUnknown || result.Receipt is not null ||
            result.Status is IncidentExportLocalWriteStatus.Uncertain or IncidentExportLocalWriteStatus.Succeeded)
            return "StatusExportUncertain";
        if (result.Status == IncidentExportLocalWriteStatus.CanceledBeforeWrite)
            return "StatusExportCanceled";
        return result.Reason switch
        {
            IncidentExportLocalWriteDenialReason.DestinationMismatch or IncidentExportLocalWriteDenialReason.WriteNotExclusive
                => "StatusExportDestinationInvalid",
            IncidentExportLocalWriteDenialReason.WriteInFlight => "StatusExportUncertain",
            IncidentExportLocalWriteDenialReason.Expired or IncidentExportLocalWriteDenialReason.ClockInvalid
                => "StatusExportExpired",
            _ => "StatusExportDenied"
        };
    }

    internal void CancelExport()
    {
        bool possibleWrite = ExportWriteBusy;
        InvalidatePendingExport();
        _lastExportStatusKey = possibleWrite ? "StatusExportUncertain" : "StatusExportCanceled";
        RenderExport();
    }

    internal void InvalidatePendingExport()
    {
        _exportGeneration++;
        _pendingConfirmation = null;
        _visibleWrite = null;
        _exportResolveCancellation?.Cancel();
        _exportWriteCancellation?.Cancel();
        _exportController?.CancelPending();
        _lastExportStatusKey = ExportWriteBusy ? "StatusExportUncertain" : "StatusExportNotPending";
        RenderExport();
    }

    private bool IsPendingCurrent(PendingExport pending, DateTimeOffset now) => ContextUnchanged(pending.Context) &&
        now >= pending.Preparation.PreparedAtUtc && now < pending.ExpiresAtUtc &&
        now >= pending.Destination.IssuedAtUtc;

    internal void CheckExportContext()
    {
        var pending = _pendingConfirmation ?? _visibleWrite;
        if (pending is null) { RenderExport(); return; }
        if (!TryExportClock(out var now) || !IsPendingCurrent(pending, now))
        {
            bool write = ExportWriteBusy;
            InvalidatePendingExport();
            _lastExportStatusKey = write ? "StatusExportUncertain" : "StatusExportExpired";
            RenderExport();
        }
    }

    private void RenderExport()
    {
        if (ChooseDestinationButton is null) return;
        var available = ExportContextAvailable();
        var busy = _exportDialogInFlight || _exportResolveInFlight || ExportWriteBusy;
        ChooseDestinationButton.IsEnabled = ExportSelectionAvailable() && !busy;
        ConfirmExportButton.IsEnabled = available && _pendingConfirmation is not null && !busy;
        CancelExportButton.IsEnabled = _pendingConfirmation is not null || _exportResolveInFlight || _exportWriteInFlight;
        var pending = _pendingConfirmation ?? _visibleWrite;
        ExportPanel.Visibility = pending is not null || ExportWriteBusy || _exportResolveInFlight
            ? Visibility.Visible : Visibility.Collapsed;
        // A pending export has its own authoritative preparation. Do not retain
        // the earlier preview summary alongside it, especially when times differ.
        PreviewPanel.Visibility = pending is null && _preview is not null ? Visibility.Visible : Visibility.Collapsed;
        PreviewStatusText.Visibility = pending is null ? Visibility.Visible : Visibility.Collapsed;
        ExportReviewHeading.Visibility = pending is null ? Visibility.Collapsed : Visibility.Visible;
        ExportDestinationLabel.Visibility = pending is null ? Visibility.Collapsed : Visibility.Visible;
        ExportDestinationText.Text = pending?.Destination.Display ?? string.Empty;
        ExportSummaryText.Text = pending is null ? string.Empty : HumanExportSummary(pending.Preparation.Display);
        // Exact data remains open by default for each new preparation, but no
        // longer pushes consent controls below it. A user can collapse it.
        if (pending is not null && ExportDetailsExpander.Visibility != Visibility.Visible)
            ExportDetailsExpander.IsExpanded = true;
        ExportDetailsExpander.Visibility = pending is null ? Visibility.Collapsed : Visibility.Visible;
        if (pending is null) ExportDetailsExpander.IsExpanded = false;
        ExportPayloadSha256Text.Text = pending is null ? string.Empty : Text("ExportPayloadSha256") + " " + pending.Preparation.PayloadSha256;
        ExportExpiryText.Text = pending is null ? string.Empty : Text("ExportExpiry") + " " +
            DesktopLocalization.FormatLocalTimestamp(pending.ExpiresAtUtc, Culture);
        ExportJsonPreviewText.Text = pending?.Preparation.Display.JsonPreview ?? string.Empty;
        ExportIncludedFieldsText.Text = pending is null ? string.Empty : Text("IncludedFields") + " " + string.Join(Environment.NewLine,
            pending.Preparation.Display.IncludedFields.Select(field => field.Name + ": " +
                (field.Code == "privacy.destination" ? Text("PreviewDestinationValue") : field.Value)));
        ExportOmittedFieldsText.Text = pending is null ? string.Empty : Text("ExcludedFields") + " " + string.Join(Environment.NewLine,
            pending.Preparation.Display.ExcludedFields.Select(field => field.Name + ": " + field.Reason));
        ExportStatusText.Text = _lastExportStatusKey is { } status ? Text(status) : string.Empty;
        if (pending is null && !ExportWriteBusy) _exportTimer?.Stop();
        else
        {
            if (_exportTimer is null)
            {
                _exportTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
                _exportTimer.Tick += (_, _) => CheckExportContext();
            }
            _exportTimer.Start();
        }
    }

    private void RevealExportReview()
    {
        // Scroll once after a user's destination selection, without moving focus
        // or granting consent. Do not repeat this on timer/refresh or after a
        // pending context was replaced while layout was queued.
        var pending = _pendingConfirmation;
        var generation = _exportGeneration;
        if (!IsLoaded || !IsVisible || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!IsLoaded || !IsVisible || generation != _exportGeneration || !ReferenceEquals(pending, _pendingConfirmation)) return;
            if (pending is not null && ConfirmExportButton.IsEnabled)
                ExportConsentCore.BringIntoView();
            else
                ExportStatusText.BringIntoView();
        }));
    }

    internal async Task<bool> BeginCanonicalExportAsync(string? incidentId, ViewIncidentDetail? detail)
    {
        if (_exportDialogInFlight || _exportResolveInFlight || ExportWriteBusy || _destinationDialog is not { } dialog) return false;
        InvalidatePendingExport();
        // A selected current incident can enter export directly. Building the
        // same local preview here does not grant consent or authorize a write.
        if (incidentId is null || detail is null || !string.Equals(_selectedIncidentId, incidentId, StringComparison.Ordinal) ||
            !SameExportData(_selectedDetail, detail) || !ExportSelectionAvailable()) return false;
        if (_preview is null)
        {
            if (!TryExportClock(out var previewTime))
            {
                _lastExportStatusKey = "StatusExportExpired";
                RenderExport();
                return false;
            }
            BuildPreview(previewTime);
        }
        if (CaptureExportContext() is not { } context) return false;
        _exportDialogInFlight = true;
        RenderExport();
        IncidentExportDestinationRequest? selection = null;
        try { selection = dialog.ChooseDestination(); }
        catch { _lastExportStatusKey = "StatusExportDestinationInvalid"; }
        finally { _exportDialogInFlight = false; RenderExport(); }
        if (!ContextUnchanged(context)) return false;
        if (selection is null || !TryExportClock(out var now))
        {
            _lastExportStatusKey = "StatusExportCanceled";
            RenderExport();
            return false;
        }
        return await ChooseExportDestinationAsync(selection.DirectoryPath, selection.FileName, now);
    }

    private async void ChooseExportDestinationClick(object sender, RoutedEventArgs e)
        => await BeginCanonicalExportAsync(_selectedIncidentId, _selectedDetail);

    private async void ConfirmExportClick(object sender, RoutedEventArgs e)
    {
        if (TryExportClock(out var now)) await ConfirmExportAsync(now);
        else InvalidatePendingExport();
    }

    private void CancelExportClick(object sender, RoutedEventArgs e) => CancelExport();
}
