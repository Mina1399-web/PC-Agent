using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using HostAgent.Core.Dashboard;
using HostAgent.Desktop;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Dashboard;
using HostAgent.Infrastructure.Maintenance;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed partial class MaintenanceUiTests
{
    [Fact]
    public async Task Standard_mode_can_preview_fixed_temp_without_showing_developer_details()
    {
        using var fixture = new Fixture();
        fixture.File("eligible.tmp", "old payload");
        fixture.File("recent.tmp", "recent payload", 1);
        await RunSta(() =>
        {
            var window = new MaintenanceWindow(Controller(Snapshot("Confirmation")), fixture.Service("Confirmation"),
                TestLocalization.Czech(), developerMode: () => false);
            try
            {
                window.Show();
                Click(window, "MaintenancePreviewButton");
                PumpUntil(() => window.CurrentPreview is { Items.Count: 1 });
                var preview = window.CurrentPreview!;
                var previewInfo = ((TextBlock)window.FindName("MaintenancePreviewInfo")).Text;
                var scopeInfo = ((TextBlock)window.FindName("MaintenanceScopeInfo")).Text;
                var previewGrid = (DataGrid)window.FindName("MaintenancePreviewGrid");
                var skippedGrid = (DataGrid)window.FindName("MaintenanceSkippedGrid");
                var folderButton = (Button)window.FindName("MaintenanceFolderButton");
                var exactLocationButton = (Button)window.FindName("MaintenanceExactLocationButton");

                Assert.DoesNotContain(preview.Id, previewInfo);
                Assert.DoesNotContain(fixture.Source, scopeInfo);
                Assert.DoesNotContain(fixture.Quarantine, scopeInfo);
                Assert.Contains("neuvolní", ((TextBlock)window.FindName("MaintenanceNoSpaceWarning")).Text, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(Visibility.Collapsed, folderButton.Visibility);
                Assert.Equal(Visibility.Visible, exactLocationButton.Visibility);
                Assert.Equal("Zobrazit přesné umístění", exactLocationButton.Content);
                Assert.Equal(Visibility.Collapsed, ((TextBlock)window.FindName("MaintenanceExactLocationDetails")).Visibility);
                Assert.Equal(Visibility.Collapsed, previewGrid.Columns[3].Visibility);
                Assert.Single(skippedGrid.Items);
                var reasonBinding = Assert.IsType<Binding>(((DataGridTextColumn)skippedGrid.Columns[1]).Binding);
                var reason = reasonBinding.Converter!.Convert(MaintenanceSkipReasonCodes.TooRecent, typeof(string), null!, TestLocalization.Czech().Culture);
                Assert.DoesNotContain(MaintenanceSkipReasonCodes.TooRecent, Assert.IsType<string>(reason));
                Assert.Null(window.FindName("MaintenanceDeleteButton"));
                Assert.Null(window.FindName("MaintenanceApproval"));
                Assert.Null(window.FindName("MaintenanceRestoreApproval"));
                Click(window, "MaintenanceExactLocationButton");
                var exactDetails = ((TextBlock)window.FindName("MaintenanceExactLocationDetails")).Text;
                Assert.Contains(fixture.Source, exactDetails);
                Assert.Contains(fixture.Quarantine, exactDetails);
                Click(window, "MaintenanceExactLocationButton");
                Assert.Equal(Visibility.Collapsed, ((TextBlock)window.FindName("MaintenanceExactLocationDetails")).Visibility);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task One_argument_constructor_defaults_to_standard_maintenance_scope()
    {
        await RunSta(() =>
        {
            var window = new MaintenanceWindow(Controller(Snapshot("Confirmation")));
            try
            {
                Assert.Equal(Visibility.Collapsed, ((Button)window.FindName("MaintenanceFolderButton")).Visibility);
                Assert.Equal(Visibility.Collapsed, ((DataGrid)window.FindName("MaintenancePreviewGrid")).Columns[3].Visibility);
                Assert.Equal(Visibility.Collapsed, ((DataGrid)window.FindName("MaintenanceEntriesGrid")).Columns[3].Visibility);
                Assert.Null(window.FindName("MaintenanceDeleteButton"));
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task Developer_folder_picker_remains_available_with_drive_readback_enabled()
    {
        using var fixture = new Fixture();
        await RunSta(() =>
        {
            var drive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))!.TrimEnd('\\');
            var window = new MaintenanceWindow(Controller(Snapshot("Confirmation")), fixture.Service("Confirmation"),
                TestLocalization.Czech(), targetDrive: drive, developerMode: () => true);
            try
            {
                var folderButton = (Button)window.FindName("MaintenanceFolderButton");
                Assert.Equal(Visibility.Visible, folderButton.Visibility);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task Developer_selected_folder_preview_shows_only_current_bound_folder_identity_and_watermark()
    {
        using var first = new Fixture();
        using var second = new Fixture();
        first.File("first.tmp", "synthetic payload");
        second.File("second.tmp", "synthetic payload");
        var language = TestLocalization.Czech();
        await RunSta(() =>
        {
            var window = new MaintenanceWindow(Controller(Snapshot("Confirmation")), first.SelectedService("Confirmation"),
                language, developerMode: () => true);
            try
            {
                window.Show();
                Click(window, "MaintenancePreviewButton");
                PumpUntil(() => window.CurrentPreview is { Items.Count: 1 });
                var original = window.CurrentPreview!;
                Assert.False(string.IsNullOrEmpty(original.ScopeIdentity));
                var details = (TextBlock)window.FindName("MaintenancePreviewTechnicalDetails");
                var expander = (Expander)window.FindName("MaintenancePreviewTechnicalExpander");
                Assert.False(expander.IsExpanded);
                foreach (var culture in new[] { "en", "de", "cs-CZ" })
                {
                    language.SelectLanguage(culture);
                    Assert.Equal(language.Text("SelectedFolderPreviewTechnicalDetails", original.Id,
                        original.ScopeVolumeId?.ToString("X8") ?? language.Text("Unknown"), original.ScopeIdentity!, original.Code), details.Text);
                }
                var change = window.ApplySelectedFolderAsync(second.Source);
                PumpUntil(() => change.IsCompleted);
                change.GetAwaiter().GetResult();
                Assert.Null(window.CurrentPreview);
                Assert.Empty(details.Text);
                Assert.Equal(Visibility.Collapsed, expander.Visibility);
                Click(window, "MaintenancePreviewButton");
                PumpUntil(() => window.CurrentPreview is { Items.Count: 1 });
                var current = window.CurrentPreview!;
                Assert.NotEqual(original.Id, current.Id);
                Assert.NotEqual(original.ScopeIdentity, current.ScopeIdentity);
                Assert.Contains(current.Id, details.Text);
                Assert.Contains(current.ScopeIdentity!, details.Text);
                Assert.DoesNotContain(original.Id, details.Text);
                Assert.DoesNotContain(original.ScopeIdentity!, details.Text);
                Assert.False(expander.IsExpanded);
                Assert.True(System.IO.File.Exists(Path.Combine(first.Source, "first.tmp")));
                Assert.True(System.IO.File.Exists(Path.Combine(second.Source, "second.tmp")));
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task Developer_preview_technical_details_start_collapsed_with_localized_name()
    {
        using var fixture = new Fixture();
        var language = TestLocalization.Czech();
        await RunSta(() =>
        {
            var window = new MaintenanceWindow(Controller(Snapshot("Confirmation")), fixture.Service("Confirmation"),
                language, developerMode: () => true);
            try
            {
                var expander = (Expander)window.FindName("MaintenancePreviewTechnicalExpander");
                Assert.False(expander.IsExpanded);
                Assert.Equal(language.Text("PreviewTechnicalDetails"), expander.Header);
                Assert.Equal(Visibility.Collapsed, expander.Visibility);
                language.SelectLanguage("de");
                Assert.Equal(language.Text("PreviewTechnicalDetails"), expander.Header);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task Missing_preview_root_is_reported_as_uncompleted_not_as_no_eligible_files()
    {
        using var fixture = new Fixture();
        var language = TestLocalization.Czech();
        await RunSta(() =>
        {
            var window = new MaintenanceWindow(Controller(Snapshot("Confirmation")), fixture.MissingRootService("Confirmation"),
                language, developerMode: () => false);
            window.Show();
            try
            {
                Click(window, "MaintenancePreviewButton");
                PumpUntil(() => window.CurrentPreview is not null);

                Assert.Equal("maintenance_root_unavailable", window.CurrentPreview!.Code);
                Assert.Contains(language.Text("MaintenancePreviewDidNotComplete"),
                    ((TextBlock)window.FindName("MaintenanceStatus")).Text, StringComparison.Ordinal);
                Assert.Contains(language.Text("MaintenancePreviewScanNotCompleted"),
                    ((TextBlock)window.FindName("MaintenanceScopeInfo")).Text, StringComparison.Ordinal);
                Assert.DoesNotContain(language.Text("NoEligibleFilesWereFoundThePreviewMakesNoChanges"),
                    ((TextBlock)window.FindName("MaintenanceStatus")).Text, StringComparison.Ordinal);
                Assert.DoesNotContain("maintenance_root_unavailable",
                    ((TextBlock)window.FindName("MaintenancePreviewInfo")).Text, StringComparison.Ordinal);
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData("maintenance_root_shared_permissions", "MaintenanceFolderSharedPermissions")]
    [InlineData("maintenance_root_identity_unverified", "MaintenanceFolderIdentityUnverified")]
    [InlineData("maintenance_root_unsafe_path", "MaintenanceFolderUnsafePath")]
    [InlineData("maintenance_root_access_denied", "MaintenanceFolderAccessDenied")]
    public void Refused_scope_explains_reason_and_never_enables_quarantine(string code, string resource)
    {
        var now = DateTimeOffset.UtcNow;
        var item = new MaintenanceItem("item", "file.tmp", 1, now, new string('0', 64));
        var refusal = new MaintenancePreview("preview", now.AddMinutes(1), [item], 0, false) { Code = code };
        Assert.Equal(resource, MaintenanceWindow.GetPreviewOutcomeResourceKey(refusal));
        Assert.False(MaintenanceWindow.CanQuarantinePreview(refusal, now));
        Assert.NotEmpty(MaintenanceWindow.GetQuarantineBlockReasonResourceKey(refusal, now));
        foreach (var culture in SupportedCultures())
        {
            var localized = DesktopLocalization.Text(culture, resource);
            Assert.DoesNotContain(resource, localized, StringComparison.Ordinal);
            Assert.Contains(localized, MaintenanceWindow.FormatPreviewStatus(refusal, culture, now), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Incomplete_expired_and_empty_previews_cannot_enable_quarantine()
    {
        var now = DateTimeOffset.UtcNow;
        var item = new MaintenanceItem("item", "file.tmp", 1, now, new string('0', 64));
        var valid = new MaintenancePreview("preview", now.AddMinutes(1), [item], 0, false);
        var incomplete = valid with { Truncated = true };
        var expired = valid with { ExpiresAtUtc = now.AddSeconds(-1) };
        var empty = valid with { Items = Array.Empty<MaintenanceItem>() };

        Assert.True(MaintenanceWindow.CanQuarantinePreview(valid, now));
        Assert.False(MaintenanceWindow.CanQuarantinePreview(incomplete, now));
        Assert.False(MaintenanceWindow.CanQuarantinePreview(expired, now));
        Assert.False(MaintenanceWindow.CanQuarantinePreview(empty, now));
    }

    [Fact]
    public void Quarantine_action_state_allows_current_selected_folder_preview()
    {
        var now = DateTimeOffset.UtcNow;
        var item = new MaintenanceItem("item", "file.tmp", 1, now, new string('0', 64));
        var valid = new MaintenancePreview("preview", now.AddMinutes(1), [item], 0, false);
        var incomplete = valid with { Truncated = true };
        var expired = valid with { ExpiresAtUtc = now.AddSeconds(-1) };
        var empty = valid with { Items = Array.Empty<MaintenanceItem>() };

        Assert.True(MaintenanceWindow.CanQuarantinePreview(valid, now));
        Assert.Equal(string.Empty,
            MaintenanceWindow.GetQuarantineBlockReasonResourceKey(valid, now));
        Assert.Equal("IncompletePreviewBlocksQuarantine",
            MaintenanceWindow.GetQuarantineBlockReasonResourceKey(incomplete, now));
        Assert.Equal("ExpiredPreviewBlocksQuarantine",
            MaintenanceWindow.GetQuarantineBlockReasonResourceKey(expired, now));
        Assert.Equal("NoEligibleFilesToQuarantine",
            MaintenanceWindow.GetQuarantineBlockReasonResourceKey(empty, now));
        foreach (var culture in SupportedCultures())
        {
            var message = DesktopLocalization.Text(culture, "SelectedFolderQuarantineUnavailable");
            Assert.NotEmpty(message);
            Assert.DoesNotContain("SelectedFolderQuarantineUnavailable", message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Preview_outcome_does_not_treat_blocked_or_incomplete_scans_as_empty_success()
    {
        var now = DateTimeOffset.UtcNow;
        var unavailable = new MaintenancePreview("preview", now, [], 0, false)
        {
            Code = "maintenance_root_unavailable"
        };
        var unavailableAfterLimit = unavailable with { Truncated = true };
        var incomplete = new MaintenancePreview("preview", now.AddMinutes(1), [], 0, true);
        var completeEmpty = new MaintenancePreview("preview", now.AddMinutes(1), [], 0, false);

        Assert.Equal("MaintenancePreviewDidNotComplete", MaintenanceWindow.GetPreviewOutcomeResourceKey(unavailable));
        Assert.Equal("MaintenancePreviewDidNotComplete", MaintenanceWindow.GetPreviewOutcomeResourceKey(unavailableAfterLimit));
        Assert.Equal("MaintenancePreviewIncompleteOutcome", MaintenanceWindow.GetPreviewOutcomeResourceKey(incomplete));
        Assert.Equal("NoEligibleFilesWereFoundThePreviewMakesNoChanges", MaintenanceWindow.GetPreviewOutcomeResourceKey(completeEmpty));
        Assert.Equal("MaintenancePreviewScanNotCompleted", MaintenanceWindow.GetPreviewCompletenessResourceKey(unavailable));
        Assert.Equal("MaintenancePreviewScanNotCompleted", MaintenanceWindow.GetPreviewCompletenessResourceKey(unavailableAfterLimit));
        Assert.Equal("PreviewIncomplete", MaintenanceWindow.GetPreviewCompletenessResourceKey(incomplete));
        Assert.Equal("PreviewComplete", MaintenanceWindow.GetPreviewCompletenessResourceKey(completeEmpty));

        foreach (var culture in SupportedCultures())
        {
            var blockedText = DesktopLocalization.Text(culture, MaintenanceWindow.GetPreviewOutcomeResourceKey(unavailable));
            Assert.DoesNotContain(DesktopLocalization.Text(culture, "NoEligibleFilesWereFoundThePreviewMakesNoChanges"), blockedText);
            Assert.DoesNotContain(unavailable.Code, blockedText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Preview_status_uses_localized_placeholder_order_and_only_shows_plausible_expiry()
    {
        var now = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
        var limits = new MaintenanceEligibilityLimits(true, 500, 100, 15, 10, 7,
            16L * 1024 * 1024, 128L * 1024 * 1024, 256);
        var items = Enumerable.Range(0, 23)
            .Select(index => new MaintenanceItem($"item-{index}", $"item-{index}.tmp", index + 1, now, new string('0', 64)))
            .ToArray();
        var preview = new MaintenancePreview("preview", now.AddMinutes(6), items, 47, false)
        {
            EligibilityLimits = limits
        };

        Assert.True(MaintenanceWindow.HasPlausiblePreviewExpiry(preview, now));
        foreach (var culture in SupportedCultures())
        {
            var formatted = MaintenanceWindow.FormatPreviewStatus(preview, culture, now);
            var eligibleIndex = formatted.IndexOf("23", StringComparison.Ordinal);
            var skippedIndex = formatted.IndexOf("47", StringComparison.Ordinal);
            var expiryText = preview.ExpiresAtUtc.ToLocalTime().ToString("g", culture);
            var expiryIndex = formatted.IndexOf(expiryText, StringComparison.Ordinal);

            Assert.True(eligibleIndex >= 0 && eligibleIndex < skippedIndex);
            Assert.True(skippedIndex < expiryIndex);
            Assert.DoesNotContain(preview.Code, formatted, StringComparison.Ordinal);

            foreach (var expiresAt in new[] { now, now.AddMinutes(-1), now.AddMinutes(11) })
            {
                var invalidExpiry = preview with { ExpiresAtUtc = expiresAt };
                Assert.False(MaintenanceWindow.HasPlausiblePreviewExpiry(invalidExpiry, now));
                var withoutExpiry = MaintenanceWindow.FormatPreviewStatus(invalidExpiry, culture, now);
                Assert.DoesNotContain(expiresAt.ToLocalTime().ToString("g", culture), withoutExpiry, StringComparison.Ordinal);
                var status = TechnicalText.Format(invalidExpiry.Code, culture);
                var truncated = invalidExpiry.Truncated ? " · " + DesktopLocalization.Text(culture, "PreviewLimitReached") : string.Empty;
                Assert.Equal(DesktopLocalization.Text(culture, "MaintenancePreviewStatusWithoutExpiry",
                    status, invalidExpiry.Items.Count, invalidExpiry.Skipped, truncated), withoutExpiry);
            }

            var incomplete = preview with { Truncated = true };
            Assert.False(MaintenanceWindow.HasPlausiblePreviewExpiry(incomplete, now));
            Assert.Equal("MaintenancePreviewIncompleteOutcome", MaintenanceWindow.GetPreviewOutcomeResourceKey(incomplete));
            var incompleteStatus = MaintenanceWindow.FormatPreviewStatus(incomplete, culture, now);
            Assert.Contains(DesktopLocalization.Text(culture, "PreviewLimitReached"), incompleteStatus);
            Assert.DoesNotContain(incomplete.ExpiresAtUtc.ToLocalTime().ToString("g", culture), incompleteStatus, StringComparison.Ordinal);
        }
    }

    private static System.Globalization.CultureInfo[] SupportedCultures() =>
    [
        System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.CultureInfo.GetCultureInfo("cs-CZ"),
        System.Globalization.CultureInfo.GetCultureInfo("de")
    ];

    [Fact]
    public void Maintenance_skip_and_action_reasons_are_localized_for_all_supported_languages()
    {
        var cultures = new[] { System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.CultureInfo.GetCultureInfo("cs-CZ"), System.Globalization.CultureInfo.GetCultureInfo("de") };
        var technicalKeys = TechnicalText.Sources.Distinct().ToArray();
        var maintenanceResultCodes = new[]
        {
            "maintenance_preview_incomplete", "maintenance_preview_expired", "quarantine_empty", "maintenance_not_approved",
            "quarantine_cancelled", "maintenance_state_unavailable", "maintenance_root_unavailable", "maintenance_busy",
            "maintenance_volume_mismatch", "maintenance_journal_integrity", "maintenance_quota_reached", "quarantine_cancelled_partial",
            "quarantine_outcome_unknown", "quarantine_partial_failure", "quarantine_failed", "quarantine_partial_blocked_recovery_required",
            "quarantine_partial_blocked", "quarantine_blocked", "quarantine_recovery_required", "quarantine_complete",
            "quarantine_partial", "quarantine_no_files_moved", "maintenance_payload_changed", "restore_conflict",
            "maintenance_journal_write_failed", "restore_recovery_required", "restore_complete", "restore_failed",
            "restore_outcome_unknown", "restore_cancelled", "maintenance_confirmation_required", "maintenance_entry_unavailable",
            "maintenance_journal_limit", "maintenance_scope", "quarantine_busy", "quarantine_limit_reached",
            "quarantine_lock_unavailable", "quarantine_root_unavailable"
        };
        var specificResultMessages = new (string Code, string ResourceKey)[]
        {
            ("maintenance_preview_incomplete", "PreviewIncomplete"),
            ("maintenance_state_unavailable", "MaintenanceResultStateUnavailable"),
            ("quarantine_blocked", "MaintenanceResultBlocked"),
            ("quarantine_cancelled", "MaintenanceResultCancelled"),
            ("quarantine_cancelled_partial", "MaintenanceResultCancelledPartial"),
            ("quarantine_failed", "MaintenanceResultFailed"),
            ("quarantine_outcome_unknown", "MaintenanceResultOutcomeUnknown"),
            ("quarantine_partial_blocked", "MaintenanceResultPartialBlocked"),
            ("quarantine_partial_blocked_recovery_required", "MaintenanceResultPartialBlockedRecovery"),
            ("quarantine_partial_failure", "MaintenanceResultPartialFailure"),
            ("restore_cancelled", "MaintenanceResultCancelled"),
            ("restore_outcome_unknown", "MaintenanceResultOutcomeUnknown")
        };
        foreach (var culture in cultures)
        {
            var resources = DesktopLocalization.Catalog.GetResourceSet(culture, true, false)!;
            foreach (var key in technicalKeys) Assert.NotNull(resources.GetObject(key, false));
            foreach (var key in new[] { "CancelMaintenanceAction", "Unknown", "ShowExactLocation", "HideExactLocation", "MaintenancePreviewLocationDetails", "RestoreToOriginalLocation", "SelectedFolderQuarantineUnavailable" })
                Assert.NotNull(resources.GetObject(key, false));

            var actionStates = new (string State, string ResourceKey)[]
            {
                (MaintenanceActionStates.Moved, "MaintenanceActionMoved"),
                (MaintenanceActionStates.Restored, "Restored"),
                (MaintenanceActionStates.Skipped, "MaintenanceActionSkipped"),
                (MaintenanceActionStates.Blocked, "MaintenanceActionBlocked"),
                (MaintenanceActionStates.Failed, "ActionFailed"),
                (MaintenanceActionStates.Cancelled, "MaintenanceActionCancelled"),
                (MaintenanceActionStates.Unknown, "UnknownStatus")
            };
            foreach (var (state, resourceKey) in actionStates)
            {
                var expected = DesktopLocalization.Text(culture, resourceKey);
                Assert.Equal(expected, TechnicalText.Format(state, culture));
                Assert.Equal(expected, TechnicalText.FormatMaintenanceActionState(state, culture));
                Assert.Contains(state, TechnicalText.Format(state, culture, true));
                Assert.Contains(state, TechnicalText.FormatMaintenanceActionState(state, culture, true));
            }

            foreach (var key in new[]
            {
                "MaintenanceResultStateUnavailable", "MaintenanceResultBlocked", "MaintenanceResultCancelled",
                "MaintenanceResultCancelledPartial", "MaintenanceResultFailed", "MaintenanceResultOutcomeUnknown",
                "MaintenanceResultPartialBlocked", "MaintenanceResultPartialBlockedRecovery", "MaintenanceResultPartialFailure"
            }) Assert.NotNull(resources.GetObject(key, false));

            foreach (var code in maintenanceResultCodes)
                Assert.NotEqual(DesktopLocalization.Text(culture, "UnclassifiedDiagnostic"), TechnicalText.Format(code, culture));
            foreach (var (code, resourceKey) in specificResultMessages)
                Assert.Equal(DesktopLocalization.Text(culture, resourceKey), TechnicalText.Format(code, culture));
        }
        Assert.DoesNotContain("source_hash_changed", TechnicalText.FormatMaintenanceReason("source_hash_changed", TestLocalization.Czech().Culture));
        Assert.Contains("source_hash_changed", TechnicalText.FormatMaintenanceReason("source_hash_changed", TestLocalization.Czech().Culture, true));
        Assert.DoesNotContain("future_reason", TechnicalText.FormatMaintenanceReason("future_reason", TestLocalization.Czech().Culture));
    }

    [Fact]
    public async Task Developer_folder_change_lists_and_restores_only_the_current_scope()
    {
        using var originalScope = new Fixture();
        using var selectedScope = new Fixture();
        using var emptyScope = new Fixture();
        var oldFile = originalScope.File("old-scope.tmp", "old scope payload");
        var selectedFile = selectedScope.File("selected-scope.tmp", "selected scope payload");
        var oldMaintenance = originalScope.Service("Confirmation");
        var oldPreview = await oldMaintenance.PreviewAsync();
        Assert.Equal(1, (await oldMaintenance.QuarantineAsync(oldPreview.Id, oldPreview.Id)).Moved);
        Assert.False(File.Exists(oldFile));
        try
        {
            await RunSta(() =>
            {
                var window = new MaintenanceWindow(Controller(Snapshot("Confirmation")), oldMaintenance,
                    TestLocalization.Czech(), developerMode: () => true);
                try
                {
                    window.Show();
                    var grid = (DataGrid)window.FindName("MaintenanceEntriesGrid");
                    PumpUntil(() => grid.Items.Count == 1);
                    Assert.Equal("old-scope.tmp", ((QuarantineItem)grid.Items[0]).Name);

                    void Select(string directory)
                    {
                        var task = window.ApplySelectedFolderAsync(directory);
                        PumpUntil(() => task.IsCompleted);
                        task.GetAwaiter().GetResult();
                    }

                    Select(selectedScope.Source);
                    Assert.Empty(grid.Items);
                    Click(window, "MaintenancePreviewButton");
                    PumpUntil(() => window.CurrentPreview is { Items.Count: 1 });
                    Click(window, "MaintenanceQuarantineButton");
                    PumpUntil(() => !File.Exists(selectedFile));
                    Click(window, "MaintenanceListButton");
                    PumpUntil(() => grid.Items.Count == 1);
                    Assert.Equal("selected-scope.tmp", ((QuarantineItem)grid.Items[0]).Name);
                    grid.SelectedIndex = 0;
                    Click(window, "MaintenanceRestoreButton");
                    PumpUntil(() => File.Exists(selectedFile));
                    Assert.Equal("selected scope payload", File.ReadAllText(selectedFile));
                    Assert.False(File.Exists(oldFile));

                    Select(emptyScope.Source);
                    Assert.Empty(grid.Items);
                    Assert.False(((Button)window.FindName("MaintenanceRestoreButton")).IsEnabled);
                }
                finally { window.Close(); }
            });
        }
        finally
        {
            var oldEntry = Assert.Single(await oldMaintenance.ListAsync());
            Assert.Equal(1, (await oldMaintenance.RestoreAsync(oldEntry.Id, oldEntry.Id)).Restored);
            Assert.Equal("old scope payload", File.ReadAllText(oldFile));
        }
    }

    [Fact]
    public async Task Developer_selected_scope_is_discarded_when_window_downgrades_to_standard()
    {
        using var fixture = new Fixture();
        var original = fixture.File("synthetic-mode-change.tmp", "synthetic payload");
        await RunSta(() =>
        {
            var developer = true;
            var window = new MaintenanceWindow(Controller(Snapshot("Confirmation")), fixture.SelectedService("Confirmation"),
                TestLocalization.Czech(), developerMode: () => developer);
            try
            {
                window.Show();
                Click(window, "MaintenancePreviewButton");
                PumpUntil(() => window.CurrentPreview is { Items.Count: 1 });
                developer = false;
                Click(window, "MaintenanceQuarantineButton");
                Assert.Null(window.CurrentPreview);
                Assert.True(File.Exists(original));
                Assert.Equal(Visibility.Collapsed, ((Button)window.FindName("MaintenanceFolderButton")).Visibility);
                Assert.Empty(((DataGrid)window.FindName("MaintenanceEntriesGrid")).Items);
                Assert.Contains("Developer", ((TextBlock)window.FindName("MaintenanceStatus")).Text);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task Language_switch_keeps_the_preview_and_localizes_all_maintenance_surfaces()
    {
        using var fixture = new Fixture();
        fixture.File("synthetic-language.tmp", "synthetic payload");
        await RunSta(() =>
        {
            var language = TestLocalization.Czech();
            var window = new MaintenanceWindow(Controller(Snapshot("Shadow")), fixture.Service("Shadow"), language, developerMode: () => true);
            try
            {
                window.Show();
                Click(window, "MaintenancePreviewButton");
                PumpUntil(() => window.CurrentPreview is { Items.Count: 1 });
                var preview = window.CurrentPreview!;
                var technicalExpander = (Expander)window.FindName("MaintenancePreviewTechnicalExpander");
                technicalExpander.IsExpanded = true;
                Assert.Contains(preview.Id, ((TextBlock)window.FindName("MaintenancePreviewTechnicalDetails")).Text);
                language.SelectLanguage("de");
                LocalizationSwitchTests.Drain();
                Assert.Same(preview, window.CurrentPreview);
                Assert.Contains(preview.Id, ((TextBlock)window.FindName("MaintenancePreviewTechnicalDetails")).Text);
                Assert.Equal(language.Text("HostAgentSafeMaintenance"), window.Title);
                Assert.Equal(language.Text("CreateSafePreview"), ((Button)window.FindName("MaintenancePreviewButton")).Content);
                Assert.Equal("Liste aktualisieren", ((Button)window.FindName("MaintenanceListButton")).Content);
                var catalog = DesktopLocalization.Catalog.GetResourceSet(System.Globalization.CultureInfo.GetCultureInfo("de"), true, false)!;
                var translations = catalog.Cast<System.Collections.DictionaryEntry>().Select(x => (string)x.Value!).ToHashSet(StringComparer.Ordinal);
                foreach (var name in new[] { "MaintenancePreviewButton", "MaintenanceListButton", "MaintenanceCancelButton" })
                    Assert.Contains(Assert.IsType<string>(((Button)window.FindName(name)).Content), translations);
                Assert.Equal(language.Text("Name"), ((DataGrid)window.FindName("MaintenancePreviewGrid")).Columns[0].Header);
                Assert.Equal(language.Text("MaintenanceReason_file_locked"), DesktopLocalization.Text(System.Globalization.CultureInfo.GetCultureInfo("de"), "MaintenanceReason_file_locked"));
                LocalizationSwitchTests.Capture(window, "de-maintenance");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task Empty_quarantine_list_reports_successful_empty_state_and_localizes_it()
    {
        var language = TestLocalization.Czech();
        await RunSta(() =>
        {
            var window = new MaintenanceWindow(Controller(Snapshot("Confirmation")), null,
                language, developerMode: () => false, listEntriesAsync: _ =>
                    ValueTask.FromResult<IReadOnlyList<QuarantineItem>>(Array.Empty<QuarantineItem>()));
            try
            {
                window.Show();
                var listStatus = (TextBlock)window.FindName("MaintenanceQuarantineListStatus");
                Assert.Equal(System.Windows.Automation.AutomationLiveSetting.Polite,
                    System.Windows.Automation.AutomationProperties.GetLiveSetting(listStatus));
                PumpUntil(() => listStatus.Text == language.Text("MaintenanceQuarantineListEmpty"));
                Assert.Empty(((DataGrid)window.FindName("MaintenanceEntriesGrid")).Items);
                AssertLiveRegionStatus(listStatus, language.Text("MaintenanceQuarantineListEmpty"));

                language.SelectLanguage("de");
                LocalizationSwitchTests.Drain();
                Assert.Equal(language.Text("MaintenanceQuarantineListEmpty"), listStatus.Text);
                Assert.DoesNotContain("nicht verfügbar", listStatus.Text, StringComparison.OrdinalIgnoreCase);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task Failed_quarantine_refresh_clears_stale_entries_and_disables_restore()
    {
        var language = TestLocalization.Czech();
        await RunSta(() =>
        {
            var window = new MaintenanceWindow(Controller(Snapshot("Confirmation")), null,
                language, developerMode: () => false, listEntriesAsync: _ =>
                    ValueTask.FromException<IReadOnlyList<QuarantineItem>>(new IOException("synthetic list failure")));
            window.Show();
            try
            {
                var grid = (DataGrid)window.FindName("MaintenanceEntriesGrid");
                PumpUntil(() => !window.ActionInProgress);
                grid.ItemsSource = new[] { new QuarantineItem("synthetic-stale-id", "synthetic.tmp", 1,
                    DateTimeOffset.UtcNow, "Quarantined") };
                grid.SelectedIndex = 0;
                var restore = (Button)window.FindName("MaintenanceRestoreButton");
                Assert.True(restore.IsEnabled);
                var listStatus = (TextBlock)window.FindName("MaintenanceQuarantineListStatus");
                Assert.Equal(System.Windows.Automation.AutomationLiveSetting.Polite,
                    System.Windows.Automation.AutomationProperties.GetLiveSetting(listStatus));
                var statusPeer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(listStatus);
                Assert.NotNull(statusPeer);
                Assert.Equal(language.Text("TheQuarantineListIsUnavailableOrItsRecordsRequireReview"), statusPeer!.GetName());
                var automationRoot = System.Windows.Automation.AutomationElement.FromHandle(
                    new System.Windows.Interop.WindowInteropHelper(window).Handle);
                var liveRegionNotifications = 0;
                System.Windows.Automation.AutomationEventHandler handler = (_, _) =>
                    System.Threading.Interlocked.Increment(ref liveRegionNotifications);
                System.Windows.Automation.Automation.AddAutomationEventHandler(
                    System.Windows.Automation.AutomationElementIdentifiers.LiveRegionChangedEvent, automationRoot,
                    System.Windows.Automation.TreeScope.Subtree, handler);
                try
                {
                    Click(window, "MaintenanceListButton");
                    PumpUntil(() => System.Threading.Volatile.Read(ref liveRegionNotifications) >= 2);

                    Assert.Empty(grid.Items);
                    Assert.Null(grid.SelectedItem);
                    Assert.False(restore.IsEnabled);
                    Assert.Equal(language.Text("TheQuarantineListIsUnavailableOrItsRecordsRequireReview"),
                        listStatus.Text);
                    AssertLiveRegionStatus((TextBlock)window.FindName("MaintenanceQuarantineListStatus"),
                        language.Text("TheQuarantineListIsUnavailableOrItsRecordsRequireReview"));
                }
                finally
                {
                    System.Windows.Automation.Automation.RemoveAutomationEventHandler(
                        System.Windows.Automation.AutomationElementIdentifiers.LiveRegionChangedEvent, automationRoot, handler);
                }
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task Quarantine_list_announces_loaded_review_entries()
    {
        var language = TestLocalization.Czech();
        await RunSta(() =>
        {
            var needsReview = new QuarantineItem("synthetic-review-id", "synthetic.tmp", 1,
                DateTimeOffset.UtcNow, "NeedsReview");
            var window = new MaintenanceWindow(Controller(Snapshot("Confirmation")), null,
                language, developerMode: () => false, listEntriesAsync: _ =>
                    ValueTask.FromResult<IReadOnlyList<QuarantineItem>>([needsReview]));
            try
            {
                window.Show();
                var listStatus = (TextBlock)window.FindName("MaintenanceQuarantineListStatus");
                var reviewStatus = language.Text("MaintenanceRecordsRequireReview");
                PumpUntil(() => listStatus.Text == reviewStatus);

                Assert.Equal(needsReview, Assert.Single(((DataGrid)window.FindName("MaintenanceEntriesGrid")).Items));
                AssertLiveRegionStatus(listStatus, reviewStatus);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task Cancelled_quarantine_refresh_announces_final_cancelled_state()
    {
        var language = TestLocalization.Czech();
        await RunSta(() =>
        {
            var window = new MaintenanceWindow(Controller(Snapshot("Confirmation")), null,
                language, developerMode: () => false, listEntriesAsync: WaitUntilCancelledAsync);
            window.Show();
            try
            {
                var listStatus = (TextBlock)window.FindName("MaintenanceQuarantineListStatus");
                PumpUntil(() => listStatus.Text == language.Text("MaintenanceQuarantineListLoading"));
                var automationRoot = System.Windows.Automation.AutomationElement.FromHandle(
                    new System.Windows.Interop.WindowInteropHelper(window).Handle);
                var liveRegionNotifications = 0;
                System.Windows.Automation.AutomationEventHandler handler = (_, _) =>
                    System.Threading.Interlocked.Increment(ref liveRegionNotifications);
                System.Windows.Automation.Automation.AddAutomationEventHandler(
                    System.Windows.Automation.AutomationElementIdentifiers.LiveRegionChangedEvent, automationRoot,
                    System.Windows.Automation.TreeScope.Subtree, handler);
                try
                {
                    ((Button)window.FindName("MaintenanceCancelButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    PumpUntil(() => listStatus.Text == language.Text("MaintenanceOperationCancelled"));

                    Assert.Equal(language.Text("MaintenanceOperationCancelled"), listStatus.Text);
                    AssertLiveRegionStatus(listStatus, language.Text("MaintenanceOperationCancelled"));
                    Assert.True(System.Threading.Volatile.Read(ref liveRegionNotifications) > 0);
                }
                finally
                {
                    System.Windows.Automation.Automation.RemoveAutomationEventHandler(
                        System.Windows.Automation.AutomationElementIdentifiers.LiveRegionChangedEvent, automationRoot, handler);
                }
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task Confirmation_mode_moves_and_restores_one_selected_file_with_per_item_receipts()
    {
        using var fixture = new Fixture();
        var original = fixture.File("synthetic-old.tmp", "synthetic payload");
        await RunSta(() =>
        {
            var window = new MaintenanceWindow(Controller(Snapshot("Confirmation")), fixture.Service("Confirmation"), TestLocalization.Czech(), developerMode: () => true);
            window.Show();
            try
            {
                Click(window, "MaintenancePreviewButton");
                PumpUntil(() => window.CurrentPreview is { Items.Count: 1 });
                Click(window, "MaintenanceQuarantineButton");
                PumpUntil(() => !File.Exists(original));
                var resultGrid = (DataGrid)window.FindName("MaintenanceResultGrid");
                Assert.Single(resultGrid.Items);
                Assert.Equal(MaintenanceActionStates.Moved, ((MaintenanceActionItem)resultGrid.Items[0]).State);

                Click(window, "MaintenanceListButton");
                var grid = (DataGrid)window.FindName("MaintenanceEntriesGrid");
                PumpUntil(() => grid.Items.Count == 1);
                grid.SelectedIndex = 0;
                var restoreTarget = ((TextBlock)window.FindName("MaintenanceRestoreTarget")).Text;
                Assert.Contains(original, restoreTarget);
                Assert.DoesNotContain(((QuarantineItem)grid.SelectedItem).Id, restoreTarget);
                Click(window, "MaintenanceRestoreButton");
                PumpUntil(() => File.Exists(original));
                Assert.Equal("synthetic payload", File.ReadAllText(original));
                Assert.Equal(MaintenanceActionStates.Restored, ((MaintenanceActionItem)resultGrid.Items[0]).State);
                Assert.Contains("obnoveno 1", ((TextBlock)window.FindName("MaintenanceStatus")).Text, StringComparison.OrdinalIgnoreCase);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task Standard_mode_quarantines_and_restores_fixed_temp_file_with_item_receipts()
    {
        using var fixture = new Fixture();
        var original = fixture.File("synthetic-standard.tmp", "synthetic payload");
        var tempRoot = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp")) + Path.DirectorySeparatorChar;
        var source = Path.GetFullPath(fixture.Source) + Path.DirectorySeparatorChar;
        Assert.StartsWith(tempRoot, source, StringComparison.OrdinalIgnoreCase);

        await RunSta(() =>
        {
            var window = new MaintenanceWindow(Controller(Snapshot("Confirmation")), fixture.Service("Confirmation"),
                TestLocalization.Czech(), developerMode: () => false);
            window.Show();
            try
            {
                Assert.Equal(Visibility.Collapsed, ((Button)window.FindName("MaintenanceFolderButton")).Visibility);
                Assert.Null(window.FindName("MaintenanceDeleteButton"));
                Assert.Null(window.FindName("MaintenanceApproval"));
                Assert.Null(window.FindName("MaintenanceRestoreApproval"));

                Click(window, "MaintenancePreviewButton");
                PumpUntil(() => window.CurrentPreview is { Items.Count: 1 });
                Assert.DoesNotContain(fixture.Source, ((TextBlock)window.FindName("MaintenanceScopeInfo")).Text);
                Assert.Equal(Visibility.Collapsed, ((DataGrid)window.FindName("MaintenancePreviewGrid")).Columns[3].Visibility);

                Click(window, "MaintenanceQuarantineButton");
                PumpUntil(() => !File.Exists(original));
                var resultGrid = (DataGrid)window.FindName("MaintenanceResultGrid");
                Assert.Single(resultGrid.Items);
                var move = Assert.IsType<MaintenanceActionItem>(resultGrid.Items[0]);
                Assert.Equal(MaintenanceActionStates.Moved, move.State);
                Assert.Equal("synthetic-standard.tmp", move.Name);
                Assert.Equal(Path.GetFullPath(original), Path.GetFullPath(move.SourcePath));
                Assert.Equal(Path.GetFullPath(Path.Combine(fixture.Quarantine, move.Id + ".payload")), Path.GetFullPath(move.DestinationPath));

                Click(window, "MaintenanceListButton");
                var entries = (DataGrid)window.FindName("MaintenanceEntriesGrid");
                PumpUntil(() => entries.Items.Count == 1);
                Assert.Equal(Visibility.Collapsed, entries.Columns[3].Visibility);
                entries.SelectedIndex = 0;
                var restoreTarget = ((TextBlock)window.FindName("MaintenanceRestoreTarget")).Text;
                Assert.DoesNotContain(fixture.Source, restoreTarget);
                Assert.DoesNotContain(fixture.Quarantine, restoreTarget);
                Click(window, "MaintenanceRestoreButton");
                PumpUntil(() => File.Exists(original));
                Assert.Equal("synthetic payload", File.ReadAllText(original));

                var restore = Assert.IsType<MaintenanceActionItem>(resultGrid.Items[0]);
                Assert.Equal(MaintenanceActionStates.Restored, restore.State);
                Assert.Equal(Path.GetFullPath(Path.Combine(fixture.Quarantine, move.Id + ".payload")), Path.GetFullPath(restore.SourcePath));
                Assert.Equal(Path.GetFullPath(original), Path.GetFullPath(restore.DestinationPath));
                Assert.Contains("obnoveno 1", ((TextBlock)window.FindName("MaintenanceStatus")).Text, StringComparison.OrdinalIgnoreCase);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task Shadow_dashboard_keeps_preview_readonly_and_refuses_mutation_with_item_receipt()
    {
        using var fixture = new Fixture();
        var original = fixture.File("synthetic-shadow.tmp", "synthetic payload");
        await RunSta(() =>
        {
            var window = new MaintenanceWindow(Controller(Snapshot("Shadow")), fixture.Service("Shadow"), TestLocalization.Czech(), developerMode: () => true);
            window.Show();
            try
            {
                Click(window, "MaintenancePreviewButton");
                PumpUntil(() => window.CurrentPreview is { Items.Count: 1 });
                Click(window, "MaintenanceQuarantineButton");
                var resultGrid = (DataGrid)window.FindName("MaintenanceResultGrid");
                PumpUntil(() => resultGrid.Items.Count == 1);
                Assert.True(File.Exists(original));
                Assert.Equal(MaintenanceActionStates.Blocked, ((MaintenanceActionItem)resultGrid.Items[0]).State);
                Assert.Contains("maintenance_not_approved", ((TextBlock)window.FindName("MaintenanceStatus")).Text);
            }
            finally { window.Close(); }
        });
    }

    private static DashboardController Controller(DashboardSnapshot snapshot) => new((payload, _) =>
    {
        var request = ViewProtocol.Parse(payload);
        return ValueTask.FromResult(request.Command == "overview"
            ? AdminProtocol.Reply(true, "overview", snapshot)
            : AdminProtocol.Reply(false, "view_unavailable"));
    });

    private static DashboardSnapshot Snapshot(string mode) => new(DateTimeOffset.UtcNow, mode, false, false,
        null, null, null, [], [], [], null, [], [], [], []);

    private static void Click(Window window, string name)
    {
        var button = (Button)window.FindName(name);
        PumpUntil(() => button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpUntil(() => !((MaintenanceWindow)window).ActionInProgress);
    }

    private static void AssertLiveRegionStatus(TextBlock status, string expected)
    {
        Assert.Equal(expected, status.Text);
        var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(status);
        Assert.NotNull(peer);
        Assert.Equal(expected, peer!.GetName());
    }

    private static async ValueTask<IReadOnlyList<QuarantineItem>> WaitUntilCancelledAsync(System.Threading.CancellationToken token)
    {
        await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
        return Array.Empty<QuarantineItem>();
    }

    private static Task RunSta(Action action) => StaTest.RunAsync(action);

    private static void PumpUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame); Thread.Sleep(20);
        }
        Assert.True(condition());
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp", "HostAgent-Maintenance-UI-" + Guid.NewGuid().ToString("N"));
        public string Source => Path.Combine(_root, "source");
        public string Quarantine => Path.Combine(_root, "quarantine");
        public Fixture()
        {
            Directory.CreateDirectory(Source);
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.SetOwner(WindowsIdentity.GetCurrent().User!);
            security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-5-18"), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-5-32-544"), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(Source).SetAccessControl(security);
        }
        public string File(string name, string contents, int ageDays = 9)
        {
            var path = Path.Combine(Source, name);
            System.IO.File.WriteAllText(path, contents);
            System.IO.File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-ageDays));
            return path;
        }
        public UserMaintenance Service(string mode) => new(Source, Quarantine, TimeProvider.System,
            _ => ValueTask.FromResult<DashboardSnapshot?>(Snapshot(mode)));
        public UserMaintenance MissingRootService(string mode) => new(Path.Combine(Source, "missing-preview-root"), Quarantine,
            TimeProvider.System, _ => ValueTask.FromResult<DashboardSnapshot?>(Snapshot(mode)));
        public UserMaintenance SelectedService(string mode) => new(Source,
            Path.Combine(Source, UserMaintenance.SelectedQuarantineDirectoryName(MaintenanceSecurity.UserSid)), TimeProvider.System,
            _ => ValueTask.FromResult<DashboardSnapshot?>(Snapshot(mode)), selectedDirectory: true);
        public void ReplaceSourceWithFile()
        {
            var preserved = Source + ".preserved";
            Directory.Move(Source, preserved);
            System.IO.File.WriteAllText(Source, "not a directory");
        }
        public void Dispose()
        {
            if (!Directory.Exists(_root)) return;
            foreach (var child in Directory.GetFileSystemEntries(_root))
            {
                if (Directory.Exists(child)) Directory.Delete(child, true);
                else System.IO.File.Delete(child);
            }
            Directory.Delete(_root, false);
        }
    }
}
