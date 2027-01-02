using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using HostAgent.Core.Dashboard;
using HostAgent.Desktop;
using HostAgent.IncidentReportCenter;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class IncidentReportExportCenterUiTests
{
    private const string IncidentId = "0123456789abcdef0123456789abcdef";
    private const string OtherId = "fedcba9876543210fedcba9876543210";
    private const string DirectoryPath = @"C:\HostAgentTest\Directory";
    private const string FileName = "incident-synthetic.json";
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("en", "Choose a new .json destination", "Payload SHA-256: ", "Consent expires (local time): ")]
    [InlineData("cs-CZ", "Vybrat nové umístění .json", "SHA-256 datové části: ", "Souhlas vyprší (místní čas): ")]
    [InlineData("de", "Neues .json-Ziel wählen", "SHA-256 der Nutzdaten: ", "Zustimmung läuft ab (Ortszeit): ")]
    public Task Localized_confirmation_shows_authoritative_exact_preparation_and_shortest_expiry(string language, string button, string hashPrefix, string expiryPrefix) =>
        StaTest.RunTaskAsync(async () =>
        {
            var f = new Fixture(language);
            f.SelectAndBuild();
            // Prepare later than the ordinary preview. The exact preparation is independently
            // displayed; time-sensitive canonical JSON must not be inferred from earlier bytes.
            f.Clock += TimeSpan.FromSeconds(15);
            Assert.True(await f.Choose());
            var prepared = Assert.IsType<IncidentExportPreparation>(f.Controller.LastPreparation);
            Assert.Equal(button, Find<Button>(f.View, "ChooseDestinationButton").Content);
            Assert.Equal(DirectoryPath + "\\" + FileName, Find<TextBlock>(f.View, "ExportDestinationText").Text);
            Assert.Equal(hashPrefix + prepared.PayloadSha256, Find<TextBlock>(f.View, "ExportPayloadSha256Text").Text);
            Assert.Equal(expiryPrefix + DesktopLocalization.FormatLocalTimestamp(f.Clock.AddMinutes(2), CultureInfo.GetCultureInfo(language)), Find<TextBlock>(f.View, "ExportExpiryText").Text);
            Assert.Equal(prepared.Display.JsonPreview, Find<TextBox>(f.View, "ExportJsonPreviewText").Text);
            var consentCore = Find<StackPanel>(f.View, "ExportConsentCore");
            var exportPanel = Find<StackPanel>(f.View, "ExportPanel");
            var technicalDetails = Find<Expander>(f.View, "ExportDetailsExpander");
            Assert.Same(consentCore, exportPanel.Children[0]);
            Assert.Same(technicalDetails, exportPanel.Children[1]);
            Assert.True(technicalDetails.IsExpanded);
            Assert.Same(Find<WrapPanel>(f.View, "ExportConsentActions"), Find<Button>(f.View, "ConfirmExportButton").Parent);
            Assert.Same(consentCore, Find<TextBlock>(f.View, "ExportDestinationText").Parent);
            Assert.Same(consentCore, Find<TextBlock>(f.View, "ExportPayloadSha256Text").Parent);
            Assert.Same(consentCore, Find<TextBlock>(f.View, "ExportExpiryText").Parent);
            Assert.Equal(ScrollBarVisibility.Disabled, Find<TextBox>(f.View, "ExportJsonPreviewText").VerticalScrollBarVisibility);
            Assert.Equal(Visibility.Collapsed, Find<StackPanel>(f.View, "PreviewPanel").Visibility);
            var summary = Find<TextBlock>(f.View, "ExportSummaryText").Text;
            Assert.Contains(prepared.Display.Summary.WhatHappened, summary);
            Assert.Contains(DesktopLocalization.FormatLocalTimestamp(Now.AddMinutes(-5), CultureInfo.GetCultureInfo(language)), summary);
            Assert.DoesNotContain("2026-12-27T11:55:00", summary);
            Assert.DoesNotContain("SENTINEL", summary);
            if (language != "en")
            {
                Assert.DoesNotContain("Warning", summary);
                Assert.DoesNotContain("Confidence: Low", summary);
                Assert.DoesNotContain("Unknown", summary);
            }
            Assert.Equal(0, f.Controller.WriteCalls);
            Assert.True(Find<Button>(f.View, "ConfirmExportButton").IsEnabled);
            // Collapsing/expanding technical content is only presentation.
            technicalDetails.IsExpanded = false;
            Assert.Equal(prepared.Display.JsonPreview, Find<TextBox>(f.View, "ExportJsonPreviewText").Text);
            technicalDetails.IsExpanded = true;
            Assert.Equal(0, f.Controller.WriteCalls);
            f.View.CancelExport();
            Assert.Equal(string.Empty, Find<TextBlock>(f.View, "ExportSummaryText").Text);
            Assert.Equal(string.Empty, Find<TextBox>(f.View, "ExportJsonPreviewText").Text);
        });

    [Fact]
    public Task Exact_confirmation_binds_displayed_bytes_and_destination_and_writes_once() => StaTest.RunTaskAsync(async () =>
    {
        var f = new Fixture(); f.SelectAndBuild();
        Assert.True(await f.Choose());
        var displayed = Find<TextBox>(f.View, "ExportJsonPreviewText").Text;
        Assert.True(await f.Confirm());
        Assert.Equal(1, f.Controller.WriteCalls);
        Assert.Equal(displayed, Encoding.UTF8.GetString(f.Controller.LastPayload!.Utf8Bytes.AsSpan()));
        Assert.Equal(DirectoryPath + "\\" + FileName, f.Controller.LastWrittenDestination!.Display);
        Assert.False(await f.Confirm());
        Assert.Equal(1, f.Controller.WriteCalls);
        Assert.Equal("The verified receipt confirms the exact approved payload was written to the selected destination.", f.Status);
        Assert.Equal(string.Empty, Find<TextBox>(f.View, "ExportJsonPreviewText").Text);
    });

    [Theory]
    [InlineData("en", IncidentExportUiDestinationDenialReason.DirectoryNotTrusted, "StatusExportDestinationPrivateRequired")]
    [InlineData("cs-CZ", IncidentExportUiDestinationDenialReason.DirectoryNotTrusted, "StatusExportDestinationPrivateRequired")]
    [InlineData("de", IncidentExportUiDestinationDenialReason.DirectoryNotTrusted, "StatusExportDestinationPrivateRequired")]
    [InlineData("en", IncidentExportUiDestinationDenialReason.LeafAlreadyExists, "StatusExportDestinationAlreadyExists")]
    [InlineData("en", IncidentExportUiDestinationDenialReason.ReparsePointAncestor, "StatusExportDestinationLocalRequired")]
    [InlineData("en", IncidentExportUiDestinationDenialReason.DirectoryMissing, "StatusExportDestinationFolderMissing")]
    [InlineData("en", IncidentExportUiDestinationDenialReason.FileNameNotJson, "StatusExportDestinationFilenameInvalid")]
    [InlineData("en", IncidentExportUiDestinationDenialReason.EvidenceChanged, "StatusExportDestinationRecheck")]
    [InlineData("en", (IncidentExportUiDestinationDenialReason)999, "StatusExportDestinationInvalid")]
    public Task Rejected_destination_explains_safe_reason_without_consent_or_write(string language,
        IncidentExportUiDestinationDenialReason reason, string expectedKey) => StaTest.RunTaskAsync(async () =>
    {
        var f = new Fixture(language); f.SelectAndBuild(); f.Controller.ResolveDenial = reason;
        Assert.False(await f.Choose());
        var catalog = new System.Resources.ResourceManager("HostAgent.Desktop.Resources.IncidentReportText", typeof(IncidentReportCenterView).Assembly);
        Assert.Equal(catalog.GetString(expectedKey, CultureInfo.GetCultureInfo(language)), f.Status);
        Assert.DoesNotContain(DirectoryPath, f.Status);
        Assert.DoesNotContain(FileName, f.Status);
        Assert.Null(f.Controller.LastPreparation);
        Assert.False(Find<Button>(f.View, "ConfirmExportButton").IsEnabled);
        Assert.False(await f.Confirm());
        Assert.Equal(0, f.Controller.WriteCalls);
        Assert.False(f.Controller.TargetJsonCreated);
    });

    [Fact]
    public Task Canonical_entry_builds_preview_then_stops_before_write() => StaTest.RunTaskAsync(async () =>
    {
        var f = new Fixture(); f.SelectOnly(); f.Dialog.Choose = () => new(DirectoryPath, FileName);
        Assert.True(await f.View.BeginCanonicalExportAsync(IncidentId, f.SelectedDetail));
        Assert.NotNull(f.View.CurrentPreview); Assert.Equal(1, f.Dialog.Calls);
        Assert.Equal(1, f.Controller.ResolveCalls); Assert.Equal(0, f.Controller.WriteCalls);
        Assert.True(Find<Button>(f.View, "ConfirmExportButton").IsEnabled);
        Assert.Equal(f.Controller.LastPreparation!.Display.JsonPreview,
            Find<TextBox>(f.View, "ExportJsonPreviewText").Text);
        f.View.CancelExport();
    });

    [Fact]
    public Task Canonical_entry_rejects_a_different_incident_before_destination_choice() => StaTest.RunTaskAsync(async () =>
    {
        var f = new Fixture(); f.SelectOnly();
        var changed = f.SelectedDetail! with { Evidence = [] };
        Assert.False(await f.View.BeginCanonicalExportAsync(IncidentId, changed));
        Assert.Null(f.View.CurrentPreview); Assert.Equal(0, f.Dialog.Calls);
        Assert.Equal(0, f.Controller.ResolveCalls); Assert.Equal(0, f.Controller.WriteCalls);
    });

    [Theory]
    [InlineData("en", "Use a verified private local folder. New folders may inherit permissions and be refused. HostAgent creates the new .json only after final confirmation.")]
    [InlineData("cs-CZ", "Použijte ověřenou soukromou místní složku. Nová složka může zdědit oprávnění a být odmítnuta. HostAgent vytvoří nový .json až po konečném potvrzení.")]
    [InlineData("de", "Verwenden Sie einen geprüften privaten lokalen Ordner. Neue Ordner können Berechtigungen erben und abgelehnt werden. HostAgent erstellt die neue .json erst nach endgültiger Bestätigung.")]
    public Task Localized_folder_creation_contract_keeps_json_unwritten_until_confirmation(string language, string expectedGuidance) =>
        StaTest.RunTaskAsync(async () =>
        {
            var f = new Fixture(language); f.SelectAndBuild();
            Assert.Equal(expectedGuidance, Find<TextBlock>(f.View, "ExportConsentBoundaryText").Text);
            Assert.True(await f.Choose());
            Assert.Equal(0, f.Controller.WriteCalls);
            Assert.False(f.Controller.TargetJsonCreated);
            Assert.True(Find<Button>(f.View, "ConfirmExportButton").IsEnabled);
            f.View.CancelExport();
            Assert.False(f.Controller.TargetJsonCreated);
        });

    [Fact]
    public Task Same_incident_and_export_content_refresh_preserves_destination_and_consent() => StaTest.RunTaskAsync(async () =>
    {
        var f = new Fixture(); f.SelectAndBuild();
        Assert.True(await f.Choose());
        var refreshDetail = f.SelectedDetail! with { Evidence = f.SelectedDetail!.Evidence.ToArray() };
        f.View.SetSelectedIncident(IncidentId, refreshDetail);
        Assert.True(Find<Button>(f.View, "ConfirmExportButton").IsEnabled);
        Assert.Equal(DirectoryPath + "\\" + FileName, Find<TextBlock>(f.View, "ExportDestinationText").Text);
        Assert.True(await f.Confirm());
        Assert.Equal(1, f.Controller.WriteCalls);
    });

    [Fact]
    public Task Same_incident_changed_export_content_invalidates_before_writer_dispatch() => StaTest.RunTaskAsync(async () =>
    {
        var f = new Fixture(); f.SelectAndBuild();
        Assert.True(await f.Choose());
        var changedDetail = f.SelectedDetail! with { ConfidenceScope = "direct_observation" };
        f.View.SetSelectedIncident(IncidentId, changedDetail);
        Assert.False(Find<Button>(f.View, "ConfirmExportButton").IsEnabled);
        Assert.Equal(string.Empty, Find<TextBlock>(f.View, "ExportDestinationText").Text);
        Assert.False(await f.Confirm());
        Assert.Equal(0, f.Controller.WriteCalls);
        Assert.False(f.Controller.TargetJsonCreated);
    });

    [Theory]
    [InlineData("destination")]
    [InlineData("payload")]
    [InlineData("reservation")]
    [InlineData("length")]
    [InlineData("expired")]
    [InlineData("future")]
    [InlineData("missing")]
    public Task Mismatched_receipt_is_never_rendered_as_success(string corrupt) => StaTest.RunTaskAsync(async () =>
    {
        var f = new Fixture(); f.SelectAndBuild(); Assert.True(await f.Choose());
        f.Controller.MutateReceipt = r => corrupt switch
        {
            "destination" => r with { DestinationSha256 = new string('A', 64) },
            "payload" => r with { ContentSha256 = new string('A', 64) },
            "reservation" => r with { ReservationId = Guid.Empty },
            "length" => r with { ContentByteLength = r.ContentByteLength + 1 },
            "expired" => r with { VerifiedAtUtc = f.Clock.AddMinutes(2) },
            "future" => r with { VerifiedAtUtc = f.Clock.AddSeconds(1) },
            _ => null
        };
        Assert.False(await f.Confirm());
        Assert.Contains("Do not retry", f.Status, StringComparison.Ordinal);
        Assert.Equal(1, f.Controller.WriteCalls);
        Assert.False(await f.Confirm());
    });

    [Fact]
    public Task Clear_rejection_cancellation_and_uncertain_are_distinct() => StaTest.RunTaskAsync(async () =>
    {
        var f = new Fixture(); f.SelectAndBuild(); Assert.True(await f.Choose());
        f.Controller.FixedOutcome = new(IncidentExportLocalWriteStatus.Rejected, IncidentExportLocalWriteDenialReason.WriteNotExclusive, null, false);
        Assert.False(await f.Confirm());
        Assert.Equal("The destination was not accepted. Choose a new .json destination.", f.Status);
        Assert.True(await f.Choose());
        f.Controller.FixedOutcome = new(IncidentExportLocalWriteStatus.CanceledBeforeWrite, IncidentExportLocalWriteDenialReason.CanceledBeforeWrite, null, false);
        Assert.False(await f.Confirm());
        Assert.Equal("Export canceled. No write was attempted.", f.Status);
        Assert.True(await f.Choose());
        f.Controller.FixedOutcome = new(IncidentExportLocalWriteStatus.Uncertain, IncidentExportLocalWriteDenialReason.WriteTimedOut, null, true);
        Assert.False(await f.Confirm());
        Assert.Contains("Do not retry", f.Status, StringComparison.Ordinal);
    });

    [Fact]
    public Task Selection_language_disconnect_expiry_and_rollback_each_invalidate_without_write() => StaTest.RunTaskAsync(async () =>
    {
        var f = new Fixture(); f.SelectAndBuild(); Assert.True(await f.Choose());
        f.View.SetSelectedIncident(OtherId, null);
        Assert.False(await f.Confirm()); Assert.False(Find<Button>(f.View, "ChooseDestinationButton").IsEnabled);
        f.SelectAndBuild(); Assert.True(await f.Choose()); f.Localization.SelectLanguage("de");
        Assert.False(await f.Confirm());
        f.SelectAndBuild(); Assert.True(await f.Choose()); f.Connected = false; f.View.CheckExportContext();
        Assert.False(await f.Confirm()); Assert.False(Find<Button>(f.View, "ConfirmExportButton").IsEnabled);
        f.Connected = true; f.SelectAndBuild(); Assert.True(await f.Choose());
        f.Clock += TimeSpan.FromMinutes(2); f.View.CheckExportContext(); Assert.False(await f.Confirm());
        f.SelectAndBuild(); Assert.True(await f.Choose());
        f.Clock -= TimeSpan.FromSeconds(1); f.View.CheckExportContext(); Assert.False(await f.Confirm());
        Assert.Equal(0, f.Controller.WriteCalls);
    });

    [Theory]
    [InlineData("hide")]
    [InlineData("minimize")]
    [InlineData("close")]
    [InlineData("disconnect")]
    public Task Hidden_or_invalid_host_cancels_pending_and_disables_export(string change) => StaTest.RunTaskAsync(async () =>
    {
        var f = new Fixture(); f.SelectAndBuild(); Assert.True(await f.Choose());
        if (change == "hide") f.View.Visibility = Visibility.Collapsed;
        else if (change == "disconnect") f.Connected = false;
        else f.HostActive = false;
        f.View.CheckExportContext();
        Assert.False(await f.Confirm());
        Assert.False(Find<Button>(f.View, "ConfirmExportButton").IsEnabled);
        Assert.Equal(string.Empty, Find<TextBox>(f.View, "ExportJsonPreviewText").Text);
        Assert.Equal(0, f.Controller.WriteCalls);
    });

    [Fact]
    public Task Dialog_selection_change_during_modal_pump_never_resolves_old_context() => StaTest.RunTaskAsync(() =>
    {
        var f = new Fixture(); f.SelectAndBuild();
        f.Dialog.Choose = () => { f.View.SetSelectedIncident(OtherId, null); return new(DirectoryPath, FileName); };
        Find<Button>(f.View, "ChooseDestinationButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(1, f.Dialog.Calls);
        Assert.Equal(0, f.Controller.ResolveCalls);
        Assert.Equal(0, f.Controller.WriteCalls);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Late_resolution_cannot_repopulate_after_invalidation_and_no_parallel_selection() => StaTest.RunTaskAsync(async () =>
    {
        var f = new Fixture(); f.SelectAndBuild();
        f.Controller.ResolveGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolving = f.Choose();
        Assert.False(await f.Choose());
        f.View.SetSelectedIncident(OtherId, null);
        f.Controller.ResolveGate.TrySetResult();
        Assert.False(await resolving);
        Assert.False(Find<Button>(f.View, "ConfirmExportButton").IsEnabled);
        Assert.Equal(1, f.Controller.ResolveCalls);
        Assert.Equal(0, f.Controller.WriteCalls);
        Assert.Equal(string.Empty, Find<TextBlock>(f.View, "ExportDestinationText").Text);
    });

    [Fact]
    public Task Inflight_context_change_cancels_and_drops_late_success_without_retry() => StaTest.RunTaskAsync(async () =>
    {
        var f = new Fixture(); f.SelectAndBuild(); Assert.True(await f.Choose());
        f.Controller.WriteGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var writing = f.Confirm();
        Assert.False(await f.Confirm());
        Assert.False(await f.Choose());
        f.View.SetSelectedIncident(OtherId, null);
        Assert.True(f.Controller.LastWriteToken.IsCancellationRequested);
        f.Controller.WriteGate.TrySetResult();
        Assert.False(await writing);
        Assert.Contains("Do not retry", f.Status, StringComparison.Ordinal);
        Assert.Equal(1, f.Controller.WriteCalls);
        Assert.Equal(string.Empty, Find<TextBlock>(f.View, "ExportDestinationText").Text);
    });

    [Fact]
    public Task Explicit_cancel_invalidates_and_consent_denial_requires_new_destination() => StaTest.RunTaskAsync(async () =>
    {
        var f = new Fixture();
        Assert.False(await f.Choose());
        f.SelectAndBuild(); Assert.True(await f.Choose());
        f.View.CancelExport(); Assert.False(await f.Confirm());
        Assert.Equal("Export canceled. No write was attempted.", f.Status);
        Assert.True(await f.Choose()); f.Controller.CancelPending();
        Assert.False(await f.Confirm()); Assert.Equal("Export was not approved. Choose a destination again.", f.Status);
        Assert.Equal(0, f.Controller.WriteCalls);
    });

    [Fact]
    public Task Selection_only_never_calls_writer_until_separate_confirmation() => StaTest.RunTaskAsync(() =>
    {
        var f = new Fixture(); f.SelectOnly();
        f.Dialog.Choose = () => new(DirectoryPath, FileName);
        Assert.True(Find<Button>(f.View, "ChooseDestinationButton").IsEnabled);
        Find<Button>(f.View, "ChooseDestinationButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(1, f.Dialog.Calls);
        Assert.Equal(1, f.Controller.ResolveCalls);
        Assert.Equal(0, f.Controller.WriteCalls);
        Assert.True(Find<Button>(f.View, "ConfirmExportButton").IsEnabled);
        f.View.CancelExport();
        return Task.CompletedTask;
    });

    [Fact]
    public Task Direct_export_refuses_disconnected_selection_before_picker() => StaTest.RunTaskAsync(() =>
    {
        var f = new Fixture(); f.SelectOnly();
        f.Connected = false;
        f.Dialog.Choose = () => new(DirectoryPath, FileName);
        f.View.CheckExportContext();
        var button = Find<Button>(f.View, "ChooseDestinationButton");
        Assert.False(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(0, f.Dialog.Calls);
        Assert.Equal(0, f.Controller.ResolveCalls);
        Assert.Equal(0, f.Controller.WriteCalls);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Direct_export_picker_cancel_never_resolves_or_writes() => StaTest.RunTaskAsync(() =>
    {
        var f = new Fixture(); f.SelectOnly();
        f.Dialog.Choose = () => null;
        Find<Button>(f.View, "ChooseDestinationButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(1, f.Dialog.Calls);
        Assert.Equal(0, f.Controller.ResolveCalls);
        Assert.Equal(0, f.Controller.WriteCalls);
        Assert.False(Find<Button>(f.View, "ConfirmExportButton").IsEnabled);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Underlying_worker_busy_after_uncertain_result_blocks_new_consent_even_after_reopen() => StaTest.RunTaskAsync(async () =>
    {
        var f = new Fixture(); f.SelectAndBuild(); Assert.True(await f.Choose());
        f.Controller.WriteGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Controller.FixedOutcome = new(IncidentExportLocalWriteStatus.Uncertain, IncidentExportLocalWriteDenialReason.WriteTimedOut, null, true);
        var writing = f.Confirm();
        f.Controller.IsWriteInFlight = true;
        f.Controller.WriteGate.TrySetResult();
        Assert.False(await writing);
        f.View.Visibility = Visibility.Collapsed;
        f.View.Visibility = Visibility.Visible;
        f.SelectAndBuild();
        Assert.False(await f.Choose());
        Assert.False(await f.Confirm());
        Assert.False(Find<Button>(f.View, "ChooseDestinationButton").IsEnabled);
        Assert.Equal(1, f.Controller.WriteCalls);
        f.Controller.IsWriteInFlight = false;
        f.Controller.FixedOutcome = null;
        f.View.CheckExportContext();
        Assert.True(await f.Choose());
        Assert.True(await f.Confirm());
        Assert.Equal(2, f.Controller.WriteCalls);
    });

    [Fact]
    public Task Native_authority_rejects_changed_epoch_before_ui_timer_or_disconnect_render() => StaTest.RunTaskAsync(async () =>
    {
        var f = new Fixture(); f.SelectAndBuild(); Assert.True(await f.Choose());
        f.Controller.WriteGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var writing = f.Confirm();
        Assert.True(f.Controller.LastAuthorityCurrent!());
        Interlocked.Add(ref f.ConnectionEpoch, 2);
        Assert.False(await Task.Run(f.Controller.LastAuthorityCurrent!));
        Assert.False(f.Controller.LastWriteToken.IsCancellationRequested); // no UI timer yet
        f.Controller.WriteGate.TrySetResult();
        Assert.False(await writing);
        Assert.Contains("Do not retry", f.Status, StringComparison.Ordinal);
    });

    [Fact]
    public async Task Production_facade_rejects_malformed_requests_without_native_dispatch()
    {
        var adapter = new IncidentExportLocalUiAdapter(() => Now);
        var selection = adapter.Resolve("not-an-absolute-directory", FileName);
        Assert.False(selection.IsResolved);
        Assert.Equal(IncidentExportUiDestinationDenialReason.DirectoryPathNotAbsolute, selection.DenialReason);
        var result = await adapter.WriteAsync(null, null);
        Assert.Equal(IncidentExportLocalWriteStatus.Rejected, result.Status);
        Assert.Equal(IncidentExportLocalWriteDenialReason.MalformedRequest, result.Reason);
        Assert.Null(result.Receipt);
        Assert.False(result.UnderlyingOutcomeUnknown);
    }
    private static T Find<T>(FrameworkElement view, string name) where T : class => Assert.IsAssignableFrom<T>(view.FindName(name));

    private sealed class Fixture
    {
        internal DateTimeOffset Clock = Now;
        internal bool Connected = true, HostActive = true;
        internal long ConnectionEpoch = 1;
        internal IncidentReportCenterView View { get; } = new();
        internal ViewIncidentDetail? SelectedDetail;
        internal DesktopLocalization Localization { get; }
        internal FakeController Controller { get; }
        internal RecordingDialog Dialog { get; } = new();
        internal string Status => Find<TextBlock>(View, "ExportStatusText").Text;
        internal Fixture(string language = "en")
        {
            Localization = new(new TranslationPreferences(language), CultureInfo.GetCultureInfo(language));
            View.BindLocalization(Localization);
            Controller = new(() => Clock);
            View.BindExportController(Controller, Dialog, (_, _) => Connected, () => HostActive, () => Clock,
                (_, _) =>
                {
                    var captured = Interlocked.Read(ref ConnectionEpoch);
                    return () => Interlocked.Read(ref ConnectionEpoch) == captured;
                });
        }
        internal void SelectAndBuild()
        {
            SelectOnly();
            View.BuildPreview(Clock);
        }
        internal void SelectOnly()
        {
            SelectedDetail = new ViewIncidentDetail(
                new ViewIncident(IncidentId, "Active", "disk_capacity", 72, "Warning", Now.AddMinutes(-5), 2)
                {
                    AffectedDisk = "C:\\SENTINEL_DISK.vhdx",
                    OccurrenceStartedAtUtc = Now.AddMinutes(-20), CreatedAtUtc = Now.AddMinutes(-25)
                }, "probable_cause_estimate", [new ViewEvidence("SENTINEL_SOURCE", 42.5, Now.AddMinutes(-4))], false);
            View.SetSelectedIncident(IncidentId, SelectedDetail);
        }
        internal Task<bool> Choose() => View.ChooseExportDestinationAsync(DirectoryPath, FileName, Clock);
        internal Task<bool> Confirm() => View.ConfirmExportAsync(Clock);
    }

    private sealed class RecordingDialog : IIncidentExportDestinationDialog
    {
        internal Func<IncidentExportDestinationRequest?> Choose = () => null;
        internal int Calls;
        public IncidentExportDestinationRequest? ChooseDestination() { Calls++; return Choose(); }
    }

    private sealed class FakeController(Func<DateTimeOffset> clock) : IIncidentExportController
    {
        private readonly IncidentExportConsentCoordinator _consent = new(clock);
        internal int ResolveCalls, WriteCalls;
        internal TaskCompletionSource? ResolveGate, WriteGate;
        internal Func<IncidentExportUiReceipt, IncidentExportUiReceipt?>? MutateReceipt;
        internal IncidentExportUiWriteResult? FixedOutcome;
        internal IncidentExportUiDestinationDenialReason ResolveDenial;
        internal bool TargetJsonCreated;
        internal IncidentExportPreparation? LastPreparation;
        internal IncidentExportApprovedPayload? LastPayload;
        internal IncidentExportDestination? LastWrittenDestination;
        internal CancellationToken LastWriteToken;
        internal Func<bool>? LastAuthorityCurrent;
        public bool IsWriteInFlight { get; set; }
        public async Task<IncidentExportDestinationResult> ResolveAsync(string directoryPath, string fileName, CancellationToken token)
        {
            ResolveCalls++;
            if (ResolveGate is { } gate) await gate.Task;
            var opaque = Guid.NewGuid().ToString("N");
            if (ResolveDenial != IncidentExportUiDestinationDenialReason.None) return new(null, ResolveDenial);
            return new(new(directoryPath + "\\" + fileName, IncidentExportDestinationIdentity.FromOpaqueToken(opaque),
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(opaque))), clock(), clock().AddMinutes(2)), IncidentExportUiDestinationDenialReason.None);
        }
        public IncidentExportPreparation Prepare(IncidentReportSource source, ReportLanguage language, IncidentExportDestination destination)
            => LastPreparation = _consent.Prepare(source, language, destination.Identity);
        public IncidentExportConsentGrant GrantConsent(IncidentExportPreparation preparation, IncidentExportDestination destination)
            => _consent.GrantConsent(preparation, destination.Identity);
        public IncidentExportConfirmationResult Confirm(IncidentExportPreparation preparation, IncidentExportConsentGrant consent, IncidentExportDestination destination)
            => _consent.Confirm(preparation, consent, destination.Identity);
        public bool CancelPending() => _consent.CancelPending();
        public async Task<IncidentExportUiWriteResult> WriteAsync(IncidentExportApprovedPayload payload, IncidentExportDestination destination, CancellationToken token, Func<bool> contextCurrent)
        {
            LastAuthorityCurrent = contextCurrent;
            WriteCalls++; LastPayload = payload; LastWrittenDestination = destination; LastWriteToken = token;
            TargetJsonCreated = true;
            if (WriteGate is { } gate) await gate.Task; // Simulates late underlying completion even after cancellation.
            var receipt = new IncidentExportUiReceipt(Guid.NewGuid(), payload.PreparationId, destination.DestinationSha256,
                payload.PayloadSha256, payload.Utf8Bytes.Length, clock());
            return FixedOutcome ?? new(IncidentExportLocalWriteStatus.Succeeded, IncidentExportLocalWriteDenialReason.None,
                MutateReceipt is null ? receipt : MutateReceipt(receipt), false);
        }
    }

    private sealed class TranslationPreferences(string language) : IDesktopPreferences
    {
        public string? ReadLanguage() => language;
        public void SaveLanguage(string value) { }
        public DesktopMode ReadDesktopMode() => DesktopMode.Standard;
        public void SaveDesktopMode(DesktopMode mode) { }
    }
}
