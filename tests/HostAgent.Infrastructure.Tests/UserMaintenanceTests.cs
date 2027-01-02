using HostAgent.Core.Dashboard;
using HostAgent.Infrastructure.Dashboard;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Maintenance;
using Xunit;
using System.Diagnostics;
using System.Security.AccessControl;

namespace HostAgent.Infrastructure.Tests;

public sealed class UserMaintenanceTests
{
    [Fact]
    public void Foreign_deny_rule_does_not_grant_shared_access()
    {
        var acl = new DirectorySecurity();
        var sid = new System.Security.Principal.SecurityIdentifier(MaintenanceSecurity.UserSid);
        acl.SetOwner(sid);
        acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new FileSystemAccessRule(new System.Security.Principal.SecurityIdentifier("S-1-5-32-545"),
            FileSystemRights.ReadData, AccessControlType.Deny));
        MaintenanceSecurity.DemandPrivate(acl);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Foreign_allow_acl_blocks_preview_without_mutation(bool inherited)
    {
        using var fixture = new Fixture();
        var original = fixture.File("untouched.tmp", "synthetic", 9);
        var aclRoot = inherited ? fixture.Root : fixture.Source;
        if (inherited) SecureForCurrentUser(aclRoot);
        var directory = new DirectoryInfo(aclRoot);
        var acl = directory.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new System.Security.Principal.SecurityIdentifier("S-1-5-32-545"),
            FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(acl);
        var source = new DirectoryInfo(fixture.Source);
        if (inherited)
        {
            var sourceAcl = source.GetAccessControl();
            sourceAcl.SetAccessRuleProtection(false, true);
            source.SetAccessControl(sourceAcl);
        }
        var before = source.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.All);
        if (inherited)
            Assert.Contains(source.GetAccessControl().GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)).Cast<FileSystemAccessRule>(),
                rule => rule.IsInherited && rule.IdentityReference.Value == "S-1-5-32-545");
        var preview = await fixture.Service.PreviewAsync();
        Assert.Equal("maintenance_root_shared_permissions", preview.Code);
        Assert.Empty(preview.Items);
        Assert.Equal(0, preview.InspectedFiles);
        Assert.Null(preview.ScopeIdentity);
        Assert.Equal(0, (await fixture.Service.QuarantineAsync(preview.Id, preview.Id)).Moved);
        Assert.Equal("synthetic", await System.IO.File.ReadAllTextAsync(original));
        Assert.False(Directory.Exists(fixture.Quarantine));
        Assert.Equal(before, source.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.All));
    }

    [Fact]
    public async Task Selected_directory_preview_includes_recent_large_files_without_changing_them()
    {
        using var fixture = new Fixture();
        SecureForCurrentUser(fixture.Source);
        var path = fixture.SizedFile("selected.tmp", 17 * 1024 * 1024);
        System.IO.File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        var quarantine = Path.Combine(fixture.Source, UserMaintenance.SelectedQuarantineDirectoryName(MaintenanceSecurity.UserSid));
        var service = new UserMaintenance(fixture.Source, quarantine, TimeProvider.System,
            _ => ValueTask.FromResult<DashboardSnapshot?>(null), selectedDirectory: true);
        var preview = await service.PreviewAsync();
        Assert.Single(preview.Items);
        Assert.Equal(fixture.Source, preview.ScopePath);
        Assert.Equal(quarantine, preview.QuarantinePath);
        Assert.True(preview.ScopeVolumeId.HasValue, $"{preview.Code}; skipped={preview.SkippedItems.Count}");
        Assert.Equal(1, preview.InspectedFiles);
        Assert.True(preview.EligibilityLimits.TopLevelOnly);
        Assert.Equal(500, preview.EligibilityLimits.MaximumInspectedFiles);
        Assert.Equal(100, preview.EligibilityLimits.MaximumCandidates);
        Assert.Equal(15, preview.EligibilityLimits.PreviewTimeoutSeconds);
        Assert.Equal(10, preview.EligibilityLimits.PreviewValidityMinutes);
        Assert.Equal(0, preview.EligibilityLimits.MinimumAgeDays);
        Assert.Equal(1024L * 1024 * 1024, preview.EligibilityLimits.MaximumFileBytes);
        Assert.Equal(10L * 1024 * 1024 * 1024, preview.EligibilityLimits.MaximumTotalBytes);
        Assert.Equal(256, preview.EligibilityLimits.MaximumQuarantineEntries);
        Assert.True(System.IO.File.Exists(path));
        Assert.False(Directory.Exists(quarantine));
    }

    [Fact]
    public async Task Selected_directory_quarantines_and_restores_exact_previewed_file()
    {
        using var fixture = new Fixture();
        SecureForCurrentUser(fixture.Source);
        var original = fixture.File("selected-safe.tmp", "must remain in place", 0);
        var service = UserMaintenance.CreateForSelectedDirectory(fixture.Source,
            _ => ValueTask.FromResult<DashboardSnapshot?>(new DashboardSnapshot(DateTimeOffset.UtcNow,
                "Confirmation", false, false, null, null, null, [], [], [], null, [], [], [], []) { KillSwitch = false }));

        var preview = await service.PreviewAsync();
        var result = await service.QuarantineAsync(preview.Id, preview.Id);

        Assert.Equal("quarantine_complete", result.Code);
        Assert.Equal(1, result.Moved);
        Assert.False(System.IO.File.Exists(original));
        var entry = Assert.Single(await service.ListAsync());
        Assert.Equal("Quarantined", entry.State);
        using (var journal = System.Text.Json.JsonDocument.Parse(await System.IO.File.ReadAllTextAsync(
            Path.Combine(preview.QuarantinePath, entry.Id + ".json"))))
            Assert.Equal(preview.ScopeIdentity, journal.RootElement.GetProperty("RootIdentity").GetString());
        var restored = await service.RestoreAsync(entry.Id, entry.Id);
        Assert.Equal("restore_complete", restored.Code);
        Assert.Equal("must remain in place", await System.IO.File.ReadAllTextAsync(original));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Controller_bound_quarantine_does_not_dispatch_after_approval_generation_changes(bool killSwitch)
    {
        using var fixture = new Fixture();
        var original = fixture.File("not-moved.tmp", "synthetic payload stays unchanged", 9);
        var killed = false;
        var controller = new DashboardController((_, _) => ValueTask.FromResult(AdminProtocol.Reply(true, "overview",
            new DashboardSnapshot(DateTimeOffset.UtcNow, "Confirmation", false, false,
                null, null, null, [], [], [], null, [], [], [], []) { KillSwitch = killed })));
        var service = new UserMaintenance(fixture.Source, fixture.Quarantine, TimeProvider.System,
            _ => throw new InvalidOperationException("Controller-bound method must use the context reader"),
            beforeCandidateHash: () =>
            {
                killed = killSwitch;
                controller.RefreshAsync(default).AsTask().GetAwaiter().GetResult();
            }, controller: controller);
        var preview = await service.PreviewAsync();
        Assert.Single(preview.Items);
        var result = await service.QuarantineAsync(preview.Id, preview.Id);
        Assert.Equal(0, result.Moved);
        Assert.Equal("quarantine_blocked", result.Code);
        Assert.Equal("synthetic payload stays unchanged", await System.IO.File.ReadAllTextAsync(original));
        Assert.Empty(await service.ListAsync());
    }
    [Fact]
    public async Task Controller_bound_quarantine_and_restore_dispatch_once_with_current_approval()
    {
        using var fixture = new Fixture();
        var original = fixture.File("approved.tmp", "synthetic payload", 9);
        var controller = new DashboardController((_, _) => ValueTask.FromResult(AdminProtocol.Reply(true, "overview",
            new DashboardSnapshot(DateTimeOffset.UtcNow, "Confirmation", false, false,
                null, null, null, [], [], [], null, [], [], [], []) { KillSwitch = false })));
        var moves = 0;
        var restores = 0;
        var service = new UserMaintenance(fixture.Source, fixture.Quarantine, TimeProvider.System,
            _ => throw new InvalidOperationException("Controller-bound method must use the context reader"),
            afterQuarantineMove: () => moves++, afterRestoreMove: () => restores++, controller: controller);
        var preview = await service.PreviewAsync();
        var result = await service.QuarantineAsync(preview.Id, preview.Id);
        Assert.Equal("quarantine_complete", result.Code);
        Assert.Equal(1, result.Moved);
        Assert.Equal(1, moves);
        Assert.False(System.IO.File.Exists(original));
        var entry = Assert.Single(await service.ListAsync());
        var restored = await service.RestoreAsync(entry.Id, entry.Id);
        Assert.Equal("restore_complete", restored.Code);
        Assert.Equal(1, restored.Restored);
        Assert.Equal(1, restores);
        Assert.Equal("synthetic payload", await System.IO.File.ReadAllTextAsync(original));
    }
    [Fact]
    public void Selected_quarantine_and_descendants_cannot_be_selected_as_a_maintenance_scope()
    {
        using var fixture = new Fixture();
        SecureForCurrentUser(fixture.Source);
        var quarantine = Path.Combine(fixture.Source, UserMaintenance.SelectedQuarantineDirectoryName(MaintenanceSecurity.UserSid));
        var child = Path.Combine(quarantine, "nested");
        Directory.CreateDirectory(child);
        SecureForCurrentUser(quarantine);
        SecureForCurrentUser(child);
        ValueTask<DashboardSnapshot?> ReadState(CancellationToken _) => ValueTask.FromResult<DashboardSnapshot?>(null);

        Assert.Throws<UnauthorizedAccessException>(() => UserMaintenance.CreateForSelectedDirectory(quarantine, ReadState));
        Assert.Throws<UnauthorizedAccessException>(() => UserMaintenance.CreateForSelectedDirectory(child, ReadState));
    }

    [Fact]
    public async Task Default_temp_journal_omits_selected_folder_root_identity_for_compatibility()
    {
        using var fixture = new Fixture("Confirmation");
        fixture.File("ordinary.tmp", "ordinary temp file", 9);
        var preview = await fixture.Service.PreviewAsync();

        Assert.Equal("quarantine_complete", (await fixture.Service.QuarantineAsync(preview.Id, preview.Id)).Code);
        var entry = Assert.Single(await fixture.Service.ListAsync());
        using var journal = System.Text.Json.JsonDocument.Parse(await System.IO.File.ReadAllTextAsync(
            Path.Combine(fixture.Quarantine, entry.Id + ".json")));

        Assert.False(journal.RootElement.TryGetProperty("RootIdentity", out _));
    }

    [Fact]
    public async Task Selected_directory_replacement_after_preview_blocks_without_creating_quarantine()
    {
        using var fixture = new Fixture();
        SecureForCurrentUser(fixture.Source);
        var original = fixture.File("selected-safe.tmp", "still in old root", 0);
        var service = UserMaintenance.CreateForSelectedDirectory(fixture.Source,
            _ => ValueTask.FromResult<DashboardSnapshot?>(new DashboardSnapshot(DateTimeOffset.UtcNow,
                "Confirmation", false, false, null, null, null, [], [], [], null, [], [], [], []) { KillSwitch = false }));
        var preview = await service.PreviewAsync();
        var movedRoot = fixture.Source + "-old";
        Directory.Move(fixture.Source, movedRoot);
        Directory.CreateDirectory(fixture.Source);
        SecureForCurrentUser(fixture.Source);

        var result = await service.QuarantineAsync(preview.Id, preview.Id);

        Assert.Equal("maintenance_root_changed", result.Code);
        Assert.Equal(MaintenanceActionStates.Blocked, Assert.Single(result.Items).State);
        Assert.True(System.IO.File.Exists(original.Replace(fixture.Source, movedRoot, StringComparison.Ordinal)));
        Assert.False(Directory.Exists(preview.QuarantinePath));
    }

    [Fact]
    public async Task Selected_directory_quarantine_collision_does_not_replace_existing_payload()
    {
        using var fixture = new Fixture();
        SecureForCurrentUser(fixture.Source);
        var original = fixture.File("selected-safe.tmp", "original", 0);
        string? collision = null;
        var service = new UserMaintenance(fixture.Source,
            Path.Combine(fixture.Source, UserMaintenance.SelectedQuarantineDirectoryName(MaintenanceSecurity.UserSid)),
            TimeProvider.System,
            _ => ValueTask.FromResult<DashboardSnapshot?>(new DashboardSnapshot(DateTimeOffset.UtcNow,
                "Confirmation", false, false, null, null, null, [], [], [], null, [], [], [], []) { KillSwitch = false }),
            beforeCandidateHash: () => System.IO.File.WriteAllText(collision!, "existing payload"), selectedDirectory: true);
        var preview = await service.PreviewAsync();
        collision = Path.Combine(preview.QuarantinePath, Assert.Single(preview.Items).Id + ".payload");

        var result = await service.QuarantineAsync(preview.Id, preview.Id);

        Assert.Equal(0, result.Moved);
        Assert.Equal(MaintenanceActionReasonCodes.DestinationAlreadyExists, Assert.Single(result.Items).ReasonCode);
        Assert.True(System.IO.File.Exists(original));
        Assert.Equal("existing payload", await System.IO.File.ReadAllTextAsync(collision));
    }

    [Fact]
    public async Task Quarantine_keeps_intent_when_original_path_is_replaced_before_success_readback()
    {
        using var fixture = new Fixture("Confirmation");
        var original = fixture.File("old.tmp", "original", 9);
        var replacementCreated = false;
        var service = fixture.NewService("Confirmation", beforeJournalHash: () =>
        {
            if (replacementCreated) return;
            System.IO.File.WriteAllText(original, "replacement");
            replacementCreated = true;
        });
        var preview = await service.PreviewAsync();

        var result = await service.QuarantineAsync(preview.Id, preview.Id);

        Assert.Equal("quarantine_outcome_unknown", result.Code);
        Assert.Equal(MaintenanceActionStates.Unknown, Assert.Single(result.Items).State);
        Assert.Equal("replacement", await System.IO.File.ReadAllTextAsync(original));
        Assert.Equal("NeedsReview", Assert.Single(await service.ListAsync()).State);
    }

    [Fact]
    public async Task Selected_directory_restore_rejects_a_root_replaced_after_quarantine()
    {
        using var fixture = new Fixture();
        SecureForCurrentUser(fixture.Source);
        var original = fixture.File("selected-safe.tmp", "quarantined bytes", 0);
        var service = UserMaintenance.CreateForSelectedDirectory(fixture.Source,
            _ => ValueTask.FromResult<DashboardSnapshot?>(new DashboardSnapshot(DateTimeOffset.UtcNow,
                "Confirmation", false, false, null, null, null, [], [], [], null, [], [], [], []) { KillSwitch = false }));
        var preview = await service.PreviewAsync();
        Assert.Equal("quarantine_complete", (await service.QuarantineAsync(preview.Id, preview.Id)).Code);
        var entry = Assert.Single(await service.ListAsync());
        var oldRoot = fixture.Source + "-old";
        Directory.Move(fixture.Source, oldRoot);
        Directory.CreateDirectory(fixture.Source);
        SecureForCurrentUser(fixture.Source);
        var newQuarantine = Path.Combine(fixture.Source, UserMaintenance.SelectedQuarantineDirectoryName(MaintenanceSecurity.UserSid));
        Directory.CreateDirectory(newQuarantine);
        SecureForCurrentUser(newQuarantine);
        var oldQuarantine = Path.Combine(oldRoot, UserMaintenance.SelectedQuarantineDirectoryName(MaintenanceSecurity.UserSid));
        foreach (var path in Directory.GetFiles(oldQuarantine))
            System.IO.File.Copy(path, Path.Combine(newQuarantine, Path.GetFileName(path)));

        var restored = await service.RestoreAsync(entry.Id, entry.Id);

        Assert.Equal("maintenance_root_changed", restored.Code);
        Assert.Equal(MaintenanceActionStates.Blocked, Assert.Single(restored.Items).State);
        Assert.False(System.IO.File.Exists(Path.Combine(fixture.Source, "selected-safe.tmp")));
        Assert.True(System.IO.File.Exists(Path.Combine(newQuarantine, entry.Id + ".payload")));
        Assert.True(System.IO.File.Exists(Path.Combine(oldQuarantine, entry.Id + ".payload")));
    }

    [Fact]
    public async Task Selected_directory_legacy_entries_are_listed_as_needs_review_and_never_restored()
    {
        using var fixture = new Fixture();
        var legacy = Path.Combine(fixture.Root, "legacy-quarantine");
        Directory.CreateDirectory(legacy);
        var security = new DirectorySecurity();
        security.SetOwner(new System.Security.Principal.SecurityIdentifier(MaintenanceSecurity.UserSid));
        security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { MaintenanceSecurity.UserSid, "S-1-5-18", "S-1-5-32-544" })
            security.AddAccessRule(new FileSystemAccessRule(new System.Security.Principal.SecurityIdentifier(sid), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(legacy).SetAccessControl(security);
        var id = Guid.NewGuid().ToString("N");
        var payload = Path.Combine(legacy, id + ".payload");
        await System.IO.File.WriteAllTextAsync(payload, "legacy payload");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("legacy payload")));
        await System.IO.File.WriteAllTextAsync(Path.Combine(legacy, id + ".json"),
            $$"""{"Id":"{{id}}","Name":"legacy.tmp","Bytes":14,"ModifiedAtUtc":"2026-12-01T00:00:00+00:00","Sha256":"{{hash}}","Identity":"00000001:0000000000000001","CreatedAtUtc":"2026-12-02T00:00:00+00:00","State":"Quarantined"}""");
        var service = new UserMaintenance(fixture.Source,
            Path.Combine(fixture.Source, UserMaintenance.SelectedQuarantineDirectoryName(MaintenanceSecurity.UserSid)),
            TimeProvider.System, _ => ValueTask.FromResult<DashboardSnapshot?>(null), selectedDirectory: true, legacyQuarantine: legacy);

        var listed = Assert.Single(await service.ListAsync());
        var restore = await service.RestoreAsync(id, id);

        Assert.Equal(id, listed.Id);
        Assert.Equal("NeedsReview", listed.State);
        Assert.Equal("maintenance_entry_unavailable", restore.Code);
        Assert.Empty(restore.Items);
        Assert.True(System.IO.File.Exists(payload));
        Assert.False(System.IO.File.Exists(Path.Combine(fixture.Source, "legacy.tmp")));
    }

    [Fact]
    public async Task Selected_directory_legacy_listing_marks_inaccessible_malformed_or_orphaned_inventory_incomplete()
    {
        using var fixture = new Fixture();
        var legacy = Path.Combine(fixture.Root, "legacy-incomplete");
        Directory.CreateDirectory(legacy);
        SecureForCurrentUser(legacy);
        var validId = Guid.NewGuid().ToString("N");
        await System.IO.File.WriteAllTextAsync(Path.Combine(legacy, validId + ".payload"), "payload");
        await WriteLegacyJournalAsync(legacy, validId, validId, "valid.tmp", "Quarantined");

        var invalidId = Guid.NewGuid().ToString("N");
        await System.IO.File.WriteAllTextAsync(Path.Combine(legacy, invalidId + ".json"),
            $$"""{"Id":"{{invalidId}}","Name":"invalid.tmp","Bytes":-1,"ModifiedAtUtc":"2026-12-01T00:00:00+00:00","Sha256":"{{new string('A', 64)}}","Identity":"00000001:0000000000000001","CreatedAtUtc":"2026-12-02T00:00:00+00:00","State":"Quarantined"}""");

        var mismatchFileId = Guid.NewGuid().ToString("N");
        var mismatchJournalId = Guid.NewGuid().ToString("N");
        await WriteLegacyJournalAsync(legacy, mismatchFileId, mismatchJournalId, "mismatch.tmp", "Quarantined");

        var malformedId = Guid.NewGuid().ToString("N");
        await System.IO.File.WriteAllTextAsync(Path.Combine(legacy, malformedId + ".json"), "{");
        await System.IO.File.WriteAllTextAsync(Path.Combine(legacy, "not-a-guid.json"), "{}");
        await System.IO.File.WriteAllTextAsync(Path.Combine(legacy, Guid.NewGuid().ToString("N") + ".payload"), "orphan payload");
        await WriteLegacyJournalAsync(legacy, Guid.NewGuid().ToString("N"), null, "orphan.tmp", "Quarantined");

        var service = SelectedService(fixture.Source, legacy);
        var listed = await service.ListAsync();

        Assert.Contains(listed, item => item.Id == validId && item.State == "NeedsReview");
        Assert.Contains(listed, item => item.Id == "requires-review" && item.State == "NeedsReview"
            && item.Name == "Legacy quarantine inventory incomplete");

        var inaccessible = Path.Combine(fixture.Root, "legacy-inaccessible");
        Directory.CreateDirectory(inaccessible);
        var inaccessibleItems = await SelectedService(fixture.Source, inaccessible,
            _ => new UnauthorizedAccessException("synthetic access denied")).ListAsync();
        Assert.Contains(inaccessibleItems, item => item.Id == "requires-review" && item.State == "NeedsReview"
            && item.Name == "Legacy quarantine unavailable");
    }

    private static UserMaintenance SelectedService(string source, string legacy, Func<string, Exception?>? legacyReadFailure = null)
        => new(source, Path.Combine(source, UserMaintenance.SelectedQuarantineDirectoryName(MaintenanceSecurity.UserSid)),
            TimeProvider.System, _ => ValueTask.FromResult<DashboardSnapshot?>(null), selectedDirectory: true,
            legacyQuarantine: legacy, legacyReadFailure: legacyReadFailure);

    private static async Task WriteLegacyJournalAsync(string directory, string fileId, string? journalId, string name, string state)
    {
        var id = journalId ?? fileId;
        await System.IO.File.WriteAllTextAsync(Path.Combine(directory, fileId + ".json"),
            $$"""{"Id":"{{id}}","Name":"{{name}}","Bytes":7,"ModifiedAtUtc":"2026-12-01T00:00:00+00:00","Sha256":"{{new string('A', 64)}}","Identity":"00000001:0000000000000001","CreatedAtUtc":"2026-12-02T00:00:00+00:00","State":"{{state}}"}""");
    }

    [Fact]
    public async Task Standard_preview_reports_exact_scope_and_standard_eligibility_limits()
    {
        using var fixture = new Fixture();
        fixture.File("old.tmp", "eligible", 9);
        var preview = await fixture.Service.PreviewAsync();

        Assert.Equal(fixture.Source, preview.ScopePath);
        Assert.Equal(fixture.Quarantine, preview.QuarantinePath);
        Assert.True(preview.ScopeVolumeId.HasValue, $"{preview.Code}; skipped={preview.SkippedItems.Count}");
        Assert.Equal(1, preview.InspectedFiles);
        Assert.True(preview.EligibilityLimits.TopLevelOnly);
        Assert.Equal(500, preview.EligibilityLimits.MaximumInspectedFiles);
        Assert.Equal(100, preview.EligibilityLimits.MaximumCandidates);
        Assert.Equal(15, preview.EligibilityLimits.PreviewTimeoutSeconds);
        Assert.Equal(10, preview.EligibilityLimits.PreviewValidityMinutes);
        Assert.Equal(7, preview.EligibilityLimits.MinimumAgeDays);
        Assert.Equal(16L * 1024 * 1024, preview.EligibilityLimits.MaximumFileBytes);
        Assert.Equal(128L * 1024 * 1024, preview.EligibilityLimits.MaximumTotalBytes);
        Assert.Equal(256, preview.EligibilityLimits.MaximumQuarantineEntries);
        Assert.Empty(preview.SkippedItems);
    }

    [Fact]
    public async Task Preview_reports_unsafe_filename_without_returning_the_raw_name()
    {
        using var fixture = new Fixture();
        fixture.File("résumé.tmp", "old", 9);

        var preview = await fixture.Service.PreviewAsync();

        var skipped = Assert.Single(preview.SkippedItems);
        Assert.Equal(string.Empty, skipped.Name);
        Assert.Equal(MaintenanceSkipReasonCodes.UnsafeName, skipped.ReasonCode);
        Assert.Equal(1, preview.Skipped);
    }

    [Fact]
    public async Task Preview_reports_hash_verification_failure_without_mutating_source()
    {
        using var fixture = new Fixture();
        var original = fixture.File("old.tmp", "old", 9);
        var service = new UserMaintenance(fixture.Source, fixture.Quarantine, TimeProvider.System,
            _ => ValueTask.FromResult<DashboardSnapshot?>(null), beforePreviewHash: () => throw new IOException("private detail"));

        var preview = await service.PreviewAsync();

        var skipped = Assert.Single(preview.SkippedItems);
        Assert.Equal("old.tmp", skipped.Name);
        Assert.Equal(MaintenanceSkipReasonCodes.VerificationFailed, skipped.ReasonCode);
        Assert.DoesNotContain("private detail", skipped.ReasonCode);
        Assert.Equal(1, preview.Skipped);
        Assert.True(System.IO.File.Exists(original));
        Assert.False(Directory.Exists(fixture.Quarantine));
    }

    [Fact]
    public void Public_maintenance_api_has_no_permanent_delete_operation()
    {
        Assert.Null(typeof(UserMaintenance).GetMethod("DeleteQuarantinedAsync"));
    }

    [Theory]
    [InlineData("DeleteIntent")]
    [InlineData("Deleted")]
    public async Task Legacy_delete_journals_remain_readable_as_needs_review(string legacyState)
    {
        using var fixture = new Fixture("Confirmation");
        fixture.File("legacy.tmp", "legacy journal payload", 9);
        var preview = await fixture.Service.PreviewAsync();
        Assert.Equal("quarantine_complete", (await fixture.Service.QuarantineAsync(preview.Id, preview.Id)).Code);
        var entry = Assert.Single(await fixture.Service.ListAsync());
        var journalPath = Path.Combine(fixture.Quarantine, entry.Id + ".json");
        var journal = await System.IO.File.ReadAllTextAsync(journalPath);
        await System.IO.File.WriteAllTextAsync(journalPath, journal.Replace("\"State\":\"Quarantined\"", $"\"State\":\"{legacyState}\"", StringComparison.Ordinal));

        var observed = Assert.Single(await fixture.Service.ListAsync());

        Assert.Equal("NeedsReview", observed.State);
        Assert.Equal(entry.Id, observed.Id);
    }

    // A preview that scans recursively or accepts recent files proposes unrelated active data.
    [Fact]
    public async Task Preview_selects_only_old_top_level_files_and_does_not_move_them()
    {
        using var fixture = new Fixture();
        var old = fixture.File("old.tmp", "old", 9);
        fixture.File("recent.tmp", "recent", 1);
        Directory.CreateDirectory(Path.Combine(fixture.Source, "nested"));
        fixture.File("nested/other.tmp", "nested", 9);
        var preview = await fixture.Service.PreviewAsync();
        var item = Assert.Single(preview.Items);
        Assert.Equal("old.tmp", item.Name);
        Assert.Equal(3, item.Bytes);
        var skipped = Assert.Single(preview.SkippedItems);
        Assert.Equal("recent.tmp", skipped.Name);
        Assert.Equal(MaintenanceSkipReasonCodes.TooRecent, skipped.ReasonCode);
        Assert.Equal(preview.Skipped, preview.SkippedItems.Count);
        Assert.True(File.Exists(old));
        Assert.False(Directory.Exists(fixture.Quarantine));
    }

    [Theory]
    [InlineData("locked")]
    [InlineData("large")]
    [InlineData("hardlink")]
    public async Task Preview_retains_eligible_file_and_excludes_unsafe_candidates(string kind)
    {
        using var fixture = new Fixture();
        fixture.File("eligible.tmp", "old", 9);
        var candidate = fixture.File("excluded.tmp", "excluded", 9);
        FileStream? held = null;
        try
        {
            if (kind == "locked") held = new FileStream(candidate, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (kind == "large")
            {
                using (var stream = new FileStream(candidate, FileMode.Open, FileAccess.Write)) stream.SetLength(17 * 1024 * 1024);
                System.IO.File.SetLastWriteTimeUtc(candidate, DateTime.UtcNow.AddDays(-9));
            }
            if (kind == "hardlink") await Link("/H", Path.Combine(fixture.Root, "outside-link.tmp"), candidate);
            var preview = await fixture.Service.PreviewAsync();
            Assert.Equal("eligible.tmp", Assert.Single(preview.Items).Name);
            Assert.True(System.IO.File.Exists(candidate));
            Assert.True(preview.Skipped >= 1);
            var skipped = Assert.Single(preview.SkippedItems);
            Assert.Equal("excluded.tmp", skipped.Name);
            Assert.Equal(kind switch
            {
                "locked" => MaintenanceSkipReasonCodes.FileLocked,
                "large" => MaintenanceSkipReasonCodes.FileTooLarge,
                "hardlink" => MaintenanceSkipReasonCodes.MultipleLinks,
                _ => throw new InvalidOperationException("Unknown fixture kind")
            }, skipped.ReasonCode);
            Assert.Equal(preview.Skipped, preview.SkippedItems.Count);
        }
        finally { held?.Dispose(); }
    }

    [Fact]
    public async Task Preview_reports_scope_byte_budget_without_omitting_skip_reason()
    {
        using var fixture = new Fixture();
        for (var index = 0; index < 8; index++) fixture.SizedFile($"large-{index}.tmp", 16L * 1024 * 1024);
        fixture.File("small.tmp", "x", 9);

        var preview = await fixture.Service.PreviewAsync();

        Assert.Equal(8, preview.Items.Count);
        var skipped = Assert.Single(preview.SkippedItems);
        Assert.Equal(MaintenanceSkipReasonCodes.ScopeByteLimit, skipped.ReasonCode);
        Assert.Equal(1, preview.Skipped);
    }

    [Fact]
    public async Task A_junction_source_is_rejected_instead_of_traversed()
    {
        using var fixture = new Fixture();
        var original = fixture.File("old.tmp", "old", 9);
        var alias = Path.Combine(fixture.Root, "alias");
        await Link("/J", alias, fixture.Source);
        try
        {
            var service = new UserMaintenance(alias, fixture.Quarantine, TimeProvider.System, _ => ValueTask.FromResult<DashboardSnapshot?>(null));
            var preview = await service.PreviewAsync();
            Assert.Equal("maintenance_root_unavailable", preview.Code);
            Assert.Empty(preview.Items);
            Assert.True(System.IO.File.Exists(original));
        }
        finally { Directory.Delete(alias, false); }
    }

    [Fact]
    public async Task Exact_confirmation_quarantines_and_restart_restore_returns_the_original_file()
    {
        using var fixture = new Fixture("Confirmation");
        var original = fixture.File("old.tmp", "synthetic", 9);
        var preview = await fixture.Service.PreviewAsync();

        var moved = await fixture.Service.QuarantineAsync(preview.Id, preview.Id);

        Assert.Equal("quarantine_complete", moved.Code);
        Assert.Equal(1, moved.Moved);
        Assert.False(System.IO.File.Exists(original));
        var restarted = fixture.NewService("Confirmation");
        var entry = Assert.Single(await restarted.ListAsync());
        Assert.True(System.IO.File.Exists(Path.Combine(fixture.Quarantine, entry.Id + ".payload")), string.Join("|", Directory.GetFiles(fixture.Quarantine).Select(Path.GetFileName)));
        Assert.Equal("Quarantined", entry.State);
        var restored = await restarted.RestoreAsync(entry.Id, entry.Id);
        Assert.Equal("restore_complete", restored.Code);
        Assert.Equal("synthetic", await System.IO.File.ReadAllTextAsync(original));
    }

    [Fact]
    public async Task Shadow_mode_denies_quarantine_without_consuming_or_moving_the_file()
    {
        using var fixture = new Fixture("Shadow");
        var original = fixture.File("old.tmp", "synthetic", 9);
        var preview = await fixture.Service.PreviewAsync();

        var moved = await fixture.Service.QuarantineAsync(preview.Id, preview.Id);

        Assert.Equal("maintenance_not_approved", moved.Code);
        Assert.Equal(0, moved.Moved);
        Assert.True(System.IO.File.Exists(original));
    }

    [Fact]
    public async Task Restore_never_replaces_a_new_file_created_at_the_original_path()
    {
        using var fixture = new Fixture("Confirmation");
        var original = fixture.File("old.tmp", "synthetic", 9);
        var preview = await fixture.Service.PreviewAsync();
        Assert.Equal("quarantine_complete", (await fixture.Service.QuarantineAsync(preview.Id, preview.Id)).Code);
        await System.IO.File.WriteAllTextAsync(original, "user replacement");

        var entry = Assert.Single(await fixture.Service.ListAsync());
        var restored = await fixture.Service.RestoreAsync(entry.Id, entry.Id);

        Assert.Equal("restore_conflict", restored.Code);
        Assert.Equal(1, restored.Blocked);
        Assert.Equal(MaintenanceActionReasonCodes.DestinationAlreadyExists, Assert.Single(restored.Items).ReasonCode);
        Assert.Equal("user replacement", await System.IO.File.ReadAllTextAsync(original));
    }

    [Fact]
    public async Task Restore_keeps_restore_intent_when_restored_path_changes_before_success_readback()
    {
        using var fixture = new Fixture("Confirmation");
        var original = fixture.File("old.tmp", "synthetic", 9);
        var preview = await fixture.Service.PreviewAsync();
        Assert.Equal("quarantine_complete", (await fixture.Service.QuarantineAsync(preview.Id, preview.Id)).Code);
        var entry = Assert.Single(await fixture.Service.ListAsync());
        var service = fixture.NewService("Confirmation", afterRestoreMove: () =>
            System.IO.File.WriteAllText(original, "replacement"));

        var result = await service.RestoreAsync(entry.Id, entry.Id);

        Assert.Equal("restore_outcome_unknown", result.Code);
        Assert.Equal(MaintenanceActionStates.Unknown, Assert.Single(result.Items).State);
        Assert.Equal("replacement", await System.IO.File.ReadAllTextAsync(original));
        Assert.Equal("NeedsReview", Assert.Single(await service.ListAsync()).State);
    }

    [Fact]
    public async Task Wrong_confirmation_does_not_move_or_consume_the_exact_approval()
    {
        using var fixture = new Fixture("Confirmation");
        var original = fixture.File("old.tmp", "synthetic", 9);
        var preview = await fixture.Service.PreviewAsync();
        Assert.Equal("maintenance_confirmation_required", (await fixture.Service.QuarantineAsync(preview.Id, "another operation")).Code);
        Assert.True(System.IO.File.Exists(original));
        Assert.Equal("quarantine_complete", (await fixture.Service.QuarantineAsync(preview.Id, preview.Id)).Code);
    }

    [Fact]
    public async Task Truncated_preview_cannot_quarantine_its_visible_subset()
    {
        using var fixture = new Fixture("Confirmation");
        for (var index = 0; index < 101; index++) fixture.File($"item-{index:D3}.tmp", "old", 9);
        var preview = await fixture.Service.PreviewAsync();

        Assert.True(preview.Truncated);
        Assert.Equal(100, preview.Items.Count);
        Assert.Equal(100, preview.InspectedFiles);
        var result = await fixture.Service.QuarantineAsync(preview.Id, preview.Id);

        Assert.Equal("maintenance_preview_incomplete", result.Code);
        Assert.Equal(100, result.Blocked);
        Assert.Equal(0, result.Moved);
        Assert.Equal(101, Directory.GetFiles(fixture.Source).Length);
        Assert.False(Directory.Exists(fixture.Quarantine));
    }

    [Fact]
    public async Task Cancellation_after_first_move_returns_exact_partial_receipt()
    {
        using var fixture = new Fixture("Confirmation");
        fixture.File("first.tmp", "first", 9);
        fixture.File("second.tmp", "second", 9);
        using var cancellation = new CancellationTokenSource();
        var service = fixture.NewService("Confirmation", afterQuarantineMove: cancellation.Cancel);
        var preview = await service.PreviewAsync();

        var result = await service.QuarantineAsync(preview.Id, preview.Id, cancellation.Token);

        Assert.Equal("quarantine_cancelled_partial", result.Code);
        Assert.Equal(1, result.Moved);
        Assert.Equal(1, result.Cancelled);
        Assert.Equal(2, result.Items.Count);
        var moved = Assert.Single(result.Items, item => item.State == MaintenanceActionStates.Moved);
        var cancelled = Assert.Single(result.Items, item => item.State == MaintenanceActionStates.Cancelled);
        Assert.False(System.IO.File.Exists(moved.SourcePath));
        Assert.True(System.IO.File.Exists(moved.DestinationPath));
        Assert.True(System.IO.File.Exists(cancelled.SourcePath));
        Assert.False(System.IO.File.Exists(cancelled.DestinationPath));
        Assert.Equal("Quarantined", Assert.Single(await service.ListAsync()).State);
        Assert.NotNull(result.FreeSpace.MeasuredAtUtc);
        Assert.Equal(result.Moved, result.Items.Count(item => item.State == MaintenanceActionStates.Moved));
    }

    [Fact]
    public async Task Unknown_free_space_readback_keeps_the_confirmed_move_receipt()
    {
        using var fixture = new Fixture("Confirmation");
        fixture.File("old.tmp", "old", 9);
        var service = fixture.NewService("Confirmation", freeSpaceReader: () => throw new IOException("private detail"));
        var preview = await service.PreviewAsync();

        var result = await service.QuarantineAsync(preview.Id, preview.Id);

        Assert.Equal("quarantine_complete", result.Code);
        Assert.Equal(1, result.Moved);
        Assert.Single(result.Items);
        Assert.Equal(MaintenanceActionStates.Moved, result.Items[0].State);
        Assert.False(result.FreeSpace.IsKnown);
        Assert.NotNull(result.FreeSpace.MeasuredAtUtc);
    }

    [Fact]
    public async Task Restore_reports_exact_paths_and_unknown_free_space_readback()
    {
        using var fixture = new Fixture("Confirmation");
        var original = fixture.File("old.tmp", "old", 9);
        var quarantine = await fixture.Service.PreviewAsync();
        Assert.Equal("quarantine_complete", (await fixture.Service.QuarantineAsync(quarantine.Id, quarantine.Id)).Code);
        var entry = Assert.Single(await fixture.Service.ListAsync());
        var service = fixture.NewService("Confirmation", freeSpaceReader: () => throw new IOException("private detail"));

        var result = await service.RestoreAsync(entry.Id, entry.Id);

        Assert.Equal("restore_complete", result.Code);
        Assert.Equal(0, result.Moved);
        Assert.Equal(1, result.Restored);
        var item = Assert.Single(result.Items);
        Assert.Equal(MaintenanceActionStates.Restored, item.State);
        Assert.Equal(Path.Combine(fixture.Quarantine, entry.Id + ".payload"), item.SourcePath);
        Assert.Equal(original, item.DestinationPath);
        Assert.False(result.FreeSpace.IsKnown);
        Assert.NotNull(result.FreeSpace.MeasuredAtUtc);
        Assert.Equal("old", await System.IO.File.ReadAllTextAsync(original));
    }

    [Theory]
    [InlineData("Confirmation", true, false)]
    [InlineData("Confirmation", false, true)]
    [InlineData("Shadow", false, false)]
    public async Task Readonly_killswitch_and_shadow_modes_deny_mutation(string mode, bool readOnly, bool killSwitch)
    {
        using var fixture = new Fixture(mode, readOnly, killSwitch);
        var original = fixture.File("old.tmp", "synthetic", 9);
        var preview = await fixture.Service.PreviewAsync();
        var moved = await fixture.Service.QuarantineAsync(preview.Id, preview.Id);
        Assert.Equal("maintenance_not_approved", moved.Code);
        Assert.True(System.IO.File.Exists(original));
    }

    [Fact]
    public async Task Stale_service_snapshot_denies_mutation()
    {
        using var fixture = new Fixture("Confirmation", generatedAt: DateTimeOffset.UtcNow.AddMinutes(-4));
        var original = fixture.File("old.tmp", "synthetic", 9);
        var preview = await fixture.Service.PreviewAsync();
        Assert.Equal("maintenance_not_approved", (await fixture.Service.QuarantineAsync(preview.Id, preview.Id)).Code);
        Assert.True(System.IO.File.Exists(original));
    }

    [Fact]
    public async Task Restore_refuses_payload_whose_contents_changed_after_quarantine()
    {
        using var fixture = new Fixture("Confirmation");
        var original = fixture.File("old.tmp", "synthetic", 9);
        var preview = await fixture.Service.PreviewAsync();
        Assert.Equal("quarantine_complete", (await fixture.Service.QuarantineAsync(preview.Id, preview.Id)).Code);
        var entry = Assert.Single(await fixture.Service.ListAsync());
        await System.IO.File.WriteAllTextAsync(Path.Combine(fixture.Quarantine, entry.Id + ".payload"), "altered");

        var restored = await fixture.Service.RestoreAsync(entry.Id, entry.Id);

        Assert.Equal("maintenance_payload_changed", restored.Code);
        Assert.False(System.IO.File.Exists(original));
    }

    [Fact]
    public async Task Interrupted_rename_journal_remains_restorable_after_restart()
    {
        using var fixture = new Fixture("Confirmation");
        var original = fixture.File("old.tmp", "synthetic", 9);
        var preview = await fixture.Service.PreviewAsync();
        Assert.Equal("quarantine_complete", (await fixture.Service.QuarantineAsync(preview.Id, preview.Id)).Code);
        var entry = Assert.Single(await fixture.Service.ListAsync());
        var journalPath = Path.Combine(fixture.Quarantine, entry.Id + ".json");
        var journal = await System.IO.File.ReadAllTextAsync(journalPath);
        await System.IO.File.WriteAllTextAsync(journalPath, journal.Replace("\"State\":\"Quarantined\"", "\"State\":\"Intent\"", StringComparison.Ordinal));

        var restarted = fixture.NewService("Confirmation");
        var recovered = Assert.Single(await restarted.ListAsync());
        Assert.Equal("Quarantined", recovered.State);
        Assert.Equal("restore_complete", (await restarted.RestoreAsync(recovered.Id, recovered.Id)).Code);
        Assert.Equal("synthetic", await System.IO.File.ReadAllTextAsync(original));
    }

    [Fact]
    public async Task Listing_marks_intent_for_review_when_original_path_is_unavailable_not_missing()
    {
        using var fixture = new Fixture("Confirmation");
        var original = fixture.File("old.tmp", "synthetic", 9);
        var preview = await fixture.Service.PreviewAsync();
        Assert.Equal("quarantine_complete", (await fixture.Service.QuarantineAsync(preview.Id, preview.Id)).Code);
        var entry = Assert.Single(await fixture.Service.ListAsync());
        var journalPath = Path.Combine(fixture.Quarantine, entry.Id + ".json");
        var journal = await System.IO.File.ReadAllTextAsync(journalPath);
        await System.IO.File.WriteAllTextAsync(journalPath,
            journal.Replace("\"State\":\"Quarantined\"", "\"State\":\"Intent\"", StringComparison.Ordinal));
        await System.IO.File.WriteAllTextAsync(original, "replacement");
        DenyCurrentUserFileDataRead(original);

        Assert.Equal("NeedsReview", Assert.Single(await fixture.Service.ListAsync()).State);
    }

    [Theory]
    [InlineData(",\"Injected\":\"unexpected\"")]
    [InlineData(",\"State\":\"Restored\"")]
    public async Task Malformed_or_duplicate_journal_fields_are_rejected(string extra)
    {
        using var fixture = new Fixture("Confirmation");
        fixture.File("old.tmp", "synthetic", 9);
        var preview = await fixture.Service.PreviewAsync();
        Assert.Equal("quarantine_complete", (await fixture.Service.QuarantineAsync(preview.Id, preview.Id)).Code);
        var entry = Assert.Single(await fixture.Service.ListAsync());
        var path = Path.Combine(fixture.Quarantine, entry.Id + ".json");
        var journal = await System.IO.File.ReadAllTextAsync(path);
        await System.IO.File.WriteAllTextAsync(path, journal[..^1] + extra + "}");

        var listed = Assert.Single(await fixture.Service.ListAsync());
        Assert.Equal("NeedsReview", listed.State);
        Assert.Equal("maintenance_journal_integrity", (await fixture.Service.RestoreAsync(entry.Id, entry.Id)).Code);
        Assert.True(System.IO.File.Exists(Path.Combine(fixture.Quarantine, entry.Id + ".payload")));
    }

    [Fact]
    public async Task Journal_with_null_required_field_is_ignored_without_crashing_listing()
    {
        using var fixture = new Fixture("Confirmation");
        fixture.File("old.tmp", "synthetic", 9);
        var preview = await fixture.Service.PreviewAsync();
        Assert.Equal("quarantine_complete", (await fixture.Service.QuarantineAsync(preview.Id, preview.Id)).Code);
        var entry = Assert.Single(await fixture.Service.ListAsync());
        var path = Path.Combine(fixture.Quarantine, entry.Id + ".json");
        var journal = await System.IO.File.ReadAllTextAsync(path);
        using var document = System.Text.Json.JsonDocument.Parse(journal);
        var sha256 = document.RootElement.GetProperty("Sha256").GetString();
        var malformed = journal.Replace("\"Sha256\":\"" + sha256 + "\"", "\"Sha256\":null", StringComparison.Ordinal);
        Assert.NotEqual(journal, malformed);
        await System.IO.File.WriteAllTextAsync(path, malformed);

        var listed = await fixture.Service.ListAsync();

        Assert.Equal("NeedsReview", Assert.Single(listed).State);
    }

    [Fact]
    public async Task Corrupt_journal_inventory_blocks_new_quarantine_instead_of_escaping_quota()
    {
        using var fixture = new Fixture("Confirmation");
        var candidate = fixture.File("old.tmp", "synthetic", 9);
        Directory.CreateDirectory(fixture.Quarantine);
        SecureForCurrentUser(fixture.Quarantine);
        for (var index = 0; index < 257; index++)
            await System.IO.File.WriteAllTextAsync(Path.Combine(fixture.Quarantine, Guid.NewGuid().ToString("N") + ".json"), "{}");
        var preview = await fixture.Service.PreviewAsync();

        var result = await fixture.Service.QuarantineAsync(preview.Id, preview.Id);

        Assert.Equal("maintenance_journal_integrity", result.Code);
        Assert.True(System.IO.File.Exists(candidate));
    }

    [Theory]
    [InlineData("orphan.payload")]
    [InlineData("abandoned.json.tmp")]
    public async Task Orphan_payload_or_journal_temporary_file_blocks_new_mutations(string debrisName)
    {
        using var fixture = new Fixture("Confirmation");
        var candidate = fixture.File("old.tmp", "synthetic", 9);
        Directory.CreateDirectory(fixture.Quarantine);
        SecureForCurrentUser(fixture.Quarantine);
        await System.IO.File.WriteAllTextAsync(Path.Combine(fixture.Quarantine, debrisName), "synthetic orphan");
        var preview = await fixture.Service.PreviewAsync();

        var result = await fixture.Service.QuarantineAsync(preview.Id, preview.Id);

        Assert.Equal("maintenance_journal_integrity", result.Code);
        Assert.True(System.IO.File.Exists(candidate));
    }

    [Fact]
    public async Task Syntactically_malformed_journal_blocks_new_mutations_and_is_visible_for_review()
    {
        using var fixture = new Fixture("Confirmation");
        var original = fixture.File("old.tmp", "synthetic", 9);
        var firstPreview = await fixture.Service.PreviewAsync();
        Assert.Equal("quarantine_complete", (await fixture.Service.QuarantineAsync(firstPreview.Id, firstPreview.Id)).Code);
        var entry = Assert.Single(await fixture.Service.ListAsync());
        await System.IO.File.WriteAllTextAsync(Path.Combine(fixture.Quarantine, entry.Id + ".json"), "{");
        var candidate = fixture.File("next.tmp", "synthetic next", 9);
        var preview = await fixture.Service.PreviewAsync();

        var listed = await fixture.Service.ListAsync();
        var result = await fixture.Service.QuarantineAsync(preview.Id, preview.Id);

        Assert.Equal("NeedsReview", Assert.Single(listed).State);
        Assert.Equal("maintenance_journal_integrity", result.Code);
        Assert.False(System.IO.File.Exists(original));
        Assert.True(System.IO.File.Exists(Path.Combine(fixture.Quarantine, entry.Id + ".payload")));
        Assert.True(System.IO.File.Exists(candidate));
    }

    [Theory]
    [InlineData("Intent", "alter-payload")]
    [InlineData("RestoreIntent", "replace-original")]
    public async Task Interrupted_journal_state_requires_matching_file_identity_and_hash(string state, string mutation)
    {
        using var fixture = new Fixture("Confirmation");
        var original = fixture.File("old.tmp", "synthetic", 9);
        var preview = await fixture.Service.PreviewAsync();
        Assert.Equal("quarantine_complete", (await fixture.Service.QuarantineAsync(preview.Id, preview.Id)).Code);
        var item = Assert.Single(await fixture.Service.ListAsync());
        var payload = Path.Combine(fixture.Quarantine, item.Id + ".payload");
        if (mutation == "alter-payload") await System.IO.File.WriteAllTextAsync(payload, "altered");
        else
        {
            System.IO.File.Delete(payload);
            await System.IO.File.WriteAllTextAsync(original, "unrelated replacement");
        }
        var journalPath = Path.Combine(fixture.Quarantine, item.Id + ".json");
        var journal = await System.IO.File.ReadAllTextAsync(journalPath);
        journal = journal.Replace("\"State\":\"Quarantined\"", "\"State\":\"" + state + "\"", StringComparison.Ordinal);
        await System.IO.File.WriteAllTextAsync(journalPath, journal);

        var listed = Assert.Single(await fixture.Service.ListAsync());

        Assert.Equal("NeedsReview", listed.State);
    }

    [Fact]
    public async Task Recovery_rejects_oversized_payload_metadata_before_hashing_contents()
    {
        using var fixture = new Fixture("Confirmation");
        fixture.File("old.tmp", "synthetic", 9);
        var preview = await fixture.Service.PreviewAsync();
        Assert.Equal("quarantine_complete", (await fixture.Service.QuarantineAsync(preview.Id, preview.Id)).Code);
        var entry = Assert.Single(await fixture.Service.ListAsync());
        using (var payload = new FileStream(Path.Combine(fixture.Quarantine, entry.Id + ".payload"), FileMode.Open, FileAccess.Write, FileShare.None))
            payload.SetLength(16L * 1024 * 1024 + 1);
        var hashAttempts = 0;
        var service = fixture.NewService("Confirmation", beforeJournalHash: () => hashAttempts++);

        var listed = Assert.Single(await service.ListAsync());

        Assert.Equal("NeedsReview", listed.State);
        Assert.Equal(0, hashAttempts);
    }

    [Fact]
    public async Task Quarantine_rejects_changed_source_metadata_before_hashing_contents()
    {
        using var fixture = new Fixture("Confirmation");
        var original = fixture.File("old.tmp", "synthetic", 9);
        var hashAttempts = 0;
        var service = fixture.NewService("Confirmation", beforeCandidateHash: () => hashAttempts++);
        var preview = await service.PreviewAsync();
        using (var source = new FileStream(original, FileMode.Open, FileAccess.Write, FileShare.None))
            source.SetLength(16L * 1024 * 1024 + 1);

        var result = await service.QuarantineAsync(preview.Id, preview.Id);

        Assert.Equal(0, result.Moved);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(MaintenanceActionReasonCodes.SourceMetadataChanged, Assert.Single(result.Items).ReasonCode);
        Assert.Equal(0, hashAttempts);
        Assert.True(System.IO.File.Exists(original));
    }

    [Fact]
    public async Task Stale_valid_restore_journal_temp_does_not_block_recovery_after_restart()
    {
        using var fixture = new Fixture("Confirmation");
        var original = fixture.File("old.tmp", "synthetic", 9);
        var preview = await fixture.Service.PreviewAsync();
        Assert.Equal("quarantine_complete", (await fixture.Service.QuarantineAsync(preview.Id, preview.Id)).Code);
        var entry = Assert.Single(await fixture.Service.ListAsync());
        var journalPath = Path.Combine(fixture.Quarantine, entry.Id + ".json");
        var journal = await System.IO.File.ReadAllTextAsync(journalPath);
        var restoreIntent = journal.Replace("\"State\":\"Quarantined\"", "\"State\":\"RestoreIntent\"", StringComparison.Ordinal);
        await System.IO.File.WriteAllTextAsync(journalPath + ".tmp", restoreIntent);
        var restarted = fixture.NewService("Confirmation");

        var result = await restarted.RestoreAsync(entry.Id, entry.Id);

        Assert.Equal("restore_complete", result.Code);
        Assert.Equal("synthetic", await System.IO.File.ReadAllTextAsync(original));
        Assert.Equal("Restored", Assert.Single(await restarted.ListAsync()).State);
    }

    [Fact]
    public async Task Newly_created_quarantine_directory_is_pinned_before_acl_changes()
    {
        using var fixture = new Fixture("Confirmation");
        fixture.File("old.tmp", "synthetic", 9);
        var target = Path.Combine(fixture.Root, "outside-target");
        Directory.CreateDirectory(target);
        var targetInfo = new DirectoryInfo(target);
        var targetAcl = targetInfo.GetAccessControl();
        targetAcl.AddAccessRule(new FileSystemAccessRule(new System.Security.Principal.SecurityIdentifier("S-1-5-32-545"),
            FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        targetInfo.SetAccessControl(targetAcl);
        var before = targetInfo.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.All);
        var aclApplied = false;
        var service = fixture.NewService("Confirmation", child =>
        {
            if (!child.Equals(fixture.Quarantine, StringComparison.OrdinalIgnoreCase)) return;
            Directory.Delete(child);
            Link("/J", child, target).GetAwaiter().GetResult();
        }, afterPrivateAcl: _ => aclApplied = true);
        var preview = await service.PreviewAsync();

        var result = await service.QuarantineAsync(preview.Id, preview.Id);

        var after = targetInfo.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.All);
        Assert.Equal("maintenance_root_unavailable", result.Code);
        Assert.False(aclApplied);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task Final_journal_failure_is_reported_separately_from_skipped_files()
    {
        using var fixture = new Fixture("Confirmation");
        fixture.File("old.tmp", "synthetic", 9);
        var service = fixture.NewService("Confirmation", rejectJournalState: state => state == "Quarantined");
        var preview = await service.PreviewAsync();

        var result = await service.QuarantineAsync(preview.Id, preview.Id);

        Assert.Equal("quarantine_recovery_required", result.Code);
        Assert.Equal(1, result.Moved);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(1, result.JournalWarnings);
    }

    [Fact]
    public async Task Quarantine_preserves_journal_warning_if_approval_is_revoked_mid_batch()
    {
        using var fixture = new Fixture("Confirmation");
        fixture.File("first.tmp", "first", 9);
        fixture.File("second.tmp", "second", 9);
        var stateReads = 0;
        var service = new UserMaintenance(fixture.Source, fixture.Quarantine, TimeProvider.System, _ =>
        {
            var mode = ++stateReads <= 2 ? "Confirmation" : "Shadow";
            return ValueTask.FromResult<DashboardSnapshot?>(new DashboardSnapshot(DateTimeOffset.UtcNow, mode, false, false,
                null, null, null, [], [], [], null, [], [], [], []));
        }, rejectJournalState: state => state == "Quarantined");
        var preview = await service.PreviewAsync();

        var result = await service.QuarantineAsync(preview.Id, preview.Id);

        Assert.Equal("quarantine_partial_blocked_recovery_required", result.Code);
        Assert.Equal(1, result.Moved);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(1, result.Blocked);
        Assert.Equal(1, result.JournalWarnings);
    }

    [Fact]
    public async Task Final_restore_journal_failure_reports_the_successful_restore_and_recovery_state()
    {
        using var fixture = new Fixture("Confirmation");
        var original = fixture.File("old.tmp", "synthetic", 9);
        var preview = await fixture.Service.PreviewAsync();
        Assert.Equal("quarantine_complete", (await fixture.Service.QuarantineAsync(preview.Id, preview.Id)).Code);
        var entry = Assert.Single(await fixture.Service.ListAsync());
        var service = fixture.NewService("Confirmation", rejectJournalState: state => state == "Restored");

        var result = await service.RestoreAsync(entry.Id, entry.Id);

        Assert.Equal("restore_recovery_required", result.Code);
        Assert.Equal(0, result.Moved);
        Assert.Equal(1, result.Restored);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(1, result.JournalWarnings);
        Assert.Equal(MaintenanceActionStates.Restored, Assert.Single(result.Items).State);
        Assert.NotNull(result.FreeSpace.MeasuredAtUtc);
        Assert.Equal("synthetic", await System.IO.File.ReadAllTextAsync(original));
        Assert.Equal("Restored", Assert.Single(await service.ListAsync()).State);
    }

    [Fact]
    public async Task Quarantine_creation_rejects_a_junction_ancestor_before_writing_outside_it()
    {
        using var fixture = new Fixture("Confirmation");
        fixture.File("old.tmp", "synthetic", 9);
        var target = Path.Combine(fixture.Root, "outside-target");
        Directory.CreateDirectory(target);
        var parent = Path.Combine(fixture.Root, "HostAgent");
        await Link("/J", parent, target);
        var service = new UserMaintenance(fixture.Source, Path.Combine(parent, "Quarantine"), TimeProvider.System,
            _ => ValueTask.FromResult<DashboardSnapshot?>(new DashboardSnapshot(DateTimeOffset.UtcNow, "Confirmation", false, false,
                null, null, null, [], [], [], null, [], [], [], [])));
        var preview = await service.PreviewAsync();

        var result = await service.QuarantineAsync(preview.Id, preview.Id);
        Assert.Equal("maintenance_root_unavailable", result.Code);

        Assert.False(Directory.Exists(Path.Combine(target, "Quarantine")));
    }

    [Fact]
    public async Task Quarantine_never_exceeds_remaining_total_byte_quota()
    {
        using var fixture = new Fixture("Confirmation");
        const long chunk = 15L * 1024 * 1024;
        for (var index = 0; index < 8; index++) fixture.SizedFile($"large-{index}.tmp", chunk);
        var first = await fixture.Service.PreviewAsync();
        Assert.Equal(8, first.Items.Count);
        var firstResult = await fixture.Service.QuarantineAsync(first.Id, first.Id);
        Assert.Equal(8, firstResult.Moved);
        Assert.Equal(120L * 1024 * 1024, firstResult.Bytes);

        fixture.SizedFile("last.tmp", 16L * 1024 * 1024);
        var next = await fixture.Service.PreviewAsync();
        var result = await fixture.Service.QuarantineAsync(next.Id, next.Id);

        Assert.Equal(0, result.Moved);
        Assert.True(System.IO.File.Exists(Path.Combine(fixture.Source, "last.tmp")));
        Assert.Equal(120L * 1024 * 1024, (await fixture.Service.ListAsync()).Where(item => item.State == "Quarantined").Sum(item => item.Bytes));
    }

    [Fact]
    public async Task Quarantine_uses_actual_payload_sizes_when_enforcing_total_byte_quota()
    {
        using var fixture = new Fixture("Confirmation");
        for (var index = 0; index < 8; index++) fixture.SizedFile($"large-{index}.tmp", 15L * 1024 * 1024);
        var initial = await fixture.Service.PreviewAsync();
        Assert.Equal(8, (await fixture.Service.QuarantineAsync(initial.Id, initial.Id)).Moved);
        var first = Assert.Single(await fixture.Service.ListAsync(), item => item.Name == "large-0.tmp");
        using (var payload = new FileStream(Path.Combine(fixture.Quarantine, first.Id + ".payload"), FileMode.Open, FileAccess.Write, FileShare.None))
            payload.SetLength(130L * 1024 * 1024);
        var candidate = fixture.File("small.tmp", "synthetic", 9);
        var preview = await fixture.Service.PreviewAsync();

        var result = await fixture.Service.QuarantineAsync(preview.Id, preview.Id);

        Assert.Equal("maintenance_quota_reached", result.Code);
        Assert.Equal(0, result.Moved);
        Assert.True(System.IO.File.Exists(candidate));
    }

    [Fact]
    public async Task Quarantine_never_exceeds_global_journal_count_quota()
    {
        using var fixture = new Fixture("Confirmation");
        fixture.File("first.tmp", "a", 9);
        var first = await fixture.Service.PreviewAsync();
        Assert.Equal("quarantine_complete", (await fixture.Service.QuarantineAsync(first.Id, first.Id)).Code);
        var created = DateTimeOffset.UtcNow;
        for (var index = 0; index < 255; index++)
        {
            var id = Guid.NewGuid().ToString("N");
            var journal = System.Text.Json.JsonSerializer.Serialize(new { Id = id, Name = "x.tmp", Bytes = 0L,
                ModifiedAtUtc = created, Sha256 = new string('0', 64), Identity = "00000001:0000000000000001", CreatedAtUtc = created, State = "Restored" });
            await System.IO.File.WriteAllTextAsync(Path.Combine(fixture.Quarantine, id + ".json"), journal);
        }
        var candidate = fixture.File("second.tmp", "b", 9);
        var preview = await fixture.Service.PreviewAsync();

        var result = await fixture.Service.QuarantineAsync(preview.Id, preview.Id);

        Assert.Equal("maintenance_quota_reached", result.Code);
        Assert.True(System.IO.File.Exists(candidate));
    }

    [Fact]
    public async Task Quarantine_respects_cross_instance_exclusive_mutation_lock()
    {
        using var fixture = new Fixture("Confirmation");
        fixture.File("first.tmp", "a", 9);
        var first = await fixture.Service.PreviewAsync();
        Assert.Equal("quarantine_complete", (await fixture.Service.QuarantineAsync(first.Id, first.Id)).Code);
        var candidate = fixture.File("second.tmp", "b", 9);
        var preview = await fixture.Service.PreviewAsync();
        using (var held = MaintenanceMutationLock.TryAcquire(fixture.Quarantine))
        {
            Assert.NotNull(held);
            Assert.Equal("maintenance_busy", (await fixture.Service.QuarantineAsync(preview.Id, preview.Id)).Code);
        }
        Assert.True(System.IO.File.Exists(candidate));
    }

    [Fact]
    public async Task Expired_preview_cannot_be_used()
    {
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        using var fixture = new Fixture("Confirmation", clock: clock);
        var original = fixture.File("old.tmp", "synthetic", 9);
        var preview = await fixture.Service.PreviewAsync();
        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal("maintenance_preview_expired", (await fixture.Service.QuarantineAsync(preview.Id, preview.Id)).Code);
        Assert.True(System.IO.File.Exists(original));
    }

    private static async Task Link(string kind, string link, string target)
    {
        var info = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        info.Arguments = "/d /c mklink " + kind + " \"" + link + "\" \"" + target + "\"";
        using var process = Process.Start(info)!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
    }

    private static void SecureForCurrentUser(string path)
    {
        var security = new DirectorySecurity();
        security.SetOwner(new System.Security.Principal.SecurityIdentifier(MaintenanceSecurity.UserSid));
        security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { MaintenanceSecurity.UserSid, "S-1-5-18", "S-1-5-32-544" })
            security.AddAccessRule(new FileSystemAccessRule(new System.Security.Principal.SecurityIdentifier(sid), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security);
    }

    private static void DenyCurrentUserFileDataRead(string path)
    {
        var security = new FileSecurity();
        var current = new System.Security.Principal.SecurityIdentifier(MaintenanceSecurity.UserSid);
        security.SetOwner(current);
        security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { "S-1-5-18", "S-1-5-32-544" })
            security.AddAccessRule(new FileSystemAccessRule(new System.Security.Principal.SecurityIdentifier(sid), FileSystemRights.FullControl,
                AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp", "HostAgent-Maintenance-Test-" + Guid.NewGuid().ToString("N"));
        public string Root => _root;
        public string Source => Path.Combine(_root, "source");
        public string Quarantine => Path.Combine(_root, "quarantine");
        public UserMaintenance Service { get; }
        private readonly string _mode;
        private readonly bool _readOnly, _killSwitch;
        private readonly DateTimeOffset? _generatedAt;
        private readonly TimeProvider _clock;
        public Fixture(string mode = "Confirmation", bool readOnly = false, bool killSwitch = false,
            DateTimeOffset? generatedAt = null, TimeProvider? clock = null)
        {
            _mode = mode; _readOnly = readOnly; _killSwitch = killSwitch; _generatedAt = generatedAt; _clock = clock ?? TimeProvider.System;
            Directory.CreateDirectory(Source);
            SecureForCurrentUser(Source);
            Service = NewService(mode);
        }
        public UserMaintenance NewService(string mode, Action<string>? afterDirectoryCreate = null,
            Func<string, bool>? rejectJournalState = null, Action<string>? afterPrivateAcl = null,
            Action? beforeJournalHash = null, Action? beforeCandidateHash = null, Action? afterQuarantineMove = null,
            Func<long?>? freeSpaceReader = null, Action? afterRestoreMove = null) => new(Source, Quarantine, _clock,
            _ => ValueTask.FromResult<DashboardSnapshot?>(new DashboardSnapshot(_generatedAt ?? _clock.GetUtcNow(), mode, _readOnly, false,
                null, null, null, [], [], [], null, [], [], [], []) { KillSwitch = _killSwitch }), afterDirectoryCreate, rejectJournalState, afterPrivateAcl,
            beforeJournalHash, beforeCandidateHash, afterQuarantineMove: afterQuarantineMove, freeSpaceReader: freeSpaceReader,
            afterRestoreMove: afterRestoreMove);
        public string File(string name, string contents, int ageDays)
        {
            var path = Path.Combine(Source, name);
            System.IO.File.WriteAllText(path, contents);
            System.IO.File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-ageDays));
            return path;
        }
        public string SizedFile(string name, long bytes)
        {
            var path = Path.Combine(Source, name);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) stream.SetLength(bytes);
            System.IO.File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-9));
            return path;
        }
        public void Dispose()
        {
            // _root is the fixture's exact GUID directory, never an environment-provided path.
            if (Directory.Exists(_root)) DeleteFixtureTree(_root);
        }
        private static void DeleteFixtureTree(string path)
        {
            foreach (var child in Directory.GetFileSystemEntries(path))
            {
                var attributes = System.IO.File.GetAttributes(child);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    if ((attributes & FileAttributes.Directory) != 0) Directory.Delete(child, false);
                    else System.IO.File.Delete(child);
                }
                else if ((attributes & FileAttributes.Directory) != 0) DeleteFixtureTree(child);
                else System.IO.File.Delete(child);
            }
            Directory.Delete(path, false);
        }
    }

    private sealed class FakeClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
}
