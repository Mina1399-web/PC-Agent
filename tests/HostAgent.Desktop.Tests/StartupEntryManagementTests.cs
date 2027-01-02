using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using HostAgent.Desktop;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class StartupEntryManagementTests
{
    private static StartupEntryManager CreateManager(string sid, IStartupEntryStore entries, IStartupRecoveryStore recovery)
        => new(sid, entries, recovery, static () => NoOpGate.Instance);

    private sealed class NoOpGate : System.IDisposable
    {
        internal static NoOpGate Instance { get; } = new();
        public void Dispose() { }
    }

    [Fact]
    public void Disable_saves_exact_expand_string_before_removal_and_restore_preserves_raw_data()
    {
        var entries = new FakeEntries();
        var recovery = new FakeRecovery();
        var target = new StartupEntryTarget("S-1-5-21-1-2-3-1001", "Example", RegistryValueKind.ExpandString, @"%LOCALAPPDATA%\Example\app.exe --start");
        entries.Values[target.Name] = (target.Kind, target.Data);
        var manager = CreateManager("S-1-5-21-1-2-3-1001", entries, recovery);

        Assert.Equal(StartupEntryChange.Disabled, manager.Disable(target));
        Assert.DoesNotContain(target.Name, entries.Values.Keys);
        Assert.Equal(target with { IsDisabled = true }, Assert.Single(recovery.Values));
        Assert.Contains(target with { IsDisabled = true }, manager.DisabledEntries());

        Assert.Equal(StartupEntryChange.Restored, manager.Restore(target with { IsDisabled = true }));
        Assert.Equal((target.Kind, target.Data), entries.Values[target.Name]);
        Assert.Empty(recovery.Values);
    }

    [Fact]
    public void Changed_value_after_preview_is_never_deleted()
    {
        var entries = new FakeEntries();
        var recovery = new FakeRecovery();
        var target = new StartupEntryTarget("S-1-5-21-1-2-3-1001", "Example", RegistryValueKind.String, "app.exe");
        entries.Values[target.Name] = (RegistryValueKind.String, "app.exe --new");
        var manager = CreateManager("S-1-5-21-1-2-3-1001", entries, recovery);

        Assert.Equal(StartupEntryChange.ChangedSincePreview, manager.Disable(target));
        Assert.Equal((RegistryValueKind.String, "app.exe --new"), entries.Values[target.Name]);
        Assert.Empty(recovery.Values);
    }

    [Fact]
    public void Restore_refuses_to_overwrite_an_existing_different_value()
    {
        var entries = new FakeEntries();
        var target = new StartupEntryTarget("S-1-5-21-1-2-3-1001", "Example", RegistryValueKind.String, "original.exe", IsDisabled: true);
        var recovery = new FakeRecovery { Values = [target] };
        entries.Values[target.Name] = (RegistryValueKind.String, "replacement.exe");
        var manager = CreateManager("S-1-5-21-1-2-3-1001", entries, recovery);

        Assert.Equal(StartupEntryChange.NameOccupied, manager.Restore(target));
        Assert.Equal((RegistryValueKind.String, "replacement.exe"), entries.Values[target.Name]);
        Assert.Equal(target, Assert.Single(recovery.Values));
    }

    [Fact]
    public void Recovery_from_another_user_is_not_exposed_or_restored()
    {
        var entries = new FakeEntries();
        var recovery = new FakeRecovery { Values = [new("S-1-5-21-1-2-3-1002", "Other", RegistryValueKind.String, "x.exe", true)] };
        var manager = CreateManager("S-1-5-21-1-2-3-1001", entries, recovery);

        Assert.Empty(manager.DisabledEntries());
        Assert.Equal(StartupEntryChange.Unsupported,
            manager.Restore(new("S-1-5-21-1-2-3-1002", "Other", RegistryValueKind.String, "x.exe", true)));
    }

    [Fact]
    public void Recovery_record_is_visible_for_review_when_a_different_value_uses_the_name()
    {
        var entries = new FakeEntries();
        var original = new StartupEntryTarget("S-1-5-21-1-2-3-1001", "Example", RegistryValueKind.String, "original.exe", true);
        var recovery = new FakeRecovery { Values = [original] };
        entries.Values[original.Name] = (RegistryValueKind.String, "replacement.exe");
        var manager = CreateManager("S-1-5-21-1-2-3-1001", entries, recovery);

        var item = Assert.Single(manager.DisabledEntries());
        Assert.True(item.HasConflict);
        Assert.Equal(StartupEntryChange.NameOccupied, manager.Restore(item));
        Assert.Equal((RegistryValueKind.String, "replacement.exe"), entries.Values[original.Name]);
    }

    [Fact]
    public void Failed_delete_keeps_recovery_intent_and_allows_a_safe_retry()
    {
        var entries = new FakeEntries { FailDelete = true };
        var recovery = new FakeRecovery();
        var target = new StartupEntryTarget("S-1-5-21-1-2-3-1001", "Example", RegistryValueKind.String, "original.exe");
        entries.Values[target.Name] = (target.Kind, target.Data);
        var manager = CreateManager("S-1-5-21-1-2-3-1001", entries, recovery);

        Assert.Equal(StartupEntryChange.RecoveryUnavailable, manager.Disable(target));
        Assert.Equal(target with { IsDisabled = true }, Assert.Single(recovery.Values));
        entries.FailDelete = false;
        Assert.Equal(StartupEntryChange.Disabled, manager.Disable(target));
        Assert.DoesNotContain(target.Name, entries.Values.Keys);
        Assert.Equal(target with { IsDisabled = true }, Assert.Single(recovery.Values));
    }

    [Fact]
    public void Recovery_file_round_trips_exact_values_and_fails_closed_when_corrupt()
    {
        var directory = Path.Combine(Path.GetTempPath(), "HostAgent-startup-test-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "recovery.json");
        try
        {
            var store = new JsonStartupRecoveryStore(path);
            var target = new StartupEntryTarget("S-1-5-21-1-2-3-1001", "Example", RegistryValueKind.ExpandString, @"%LOCALAPPDATA%\app.exe", true);
            store.Write([target]);
            Assert.Equal(target, Assert.Single(store.Read()));
            File.WriteAllText(path, "not-json");
            Assert.Throws<System.Text.Json.JsonException>(() => store.Read());
            File.WriteAllText(path, """{"Version":2,"Entries":[]}""");
            Assert.Throws<InvalidDataException>(() => store.Read());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void Current_user_global_mutex_is_available_for_policy_serialization()
    {
        var sid = StartupEntryManager.CurrentUserSid;
        var manager = new StartupEntryManager(sid, new FakeEntries(), new FakeRecovery());
        Assert.Empty(manager.DisabledEntries());
    }

    [Fact]
    public void Independent_readback_never_treats_an_absence_without_recovery_or_a_reoccupied_name_as_verified_disable()
    {
        var entries = new FakeEntries();
        var recovery = new FakeRecovery();
        var target = new StartupEntryTarget("S-1-5-21-1-2-3-1001", "Example", RegistryValueKind.String, "app.exe");
        var manager = CreateManager(target.UserSid, entries, recovery);
        Assert.Equal(StartupReadback.DifferentOrAbsent, manager.Observe(target));
        entries.Values[target.Name] = (target.Kind, target.Data);
        Assert.Equal(StartupReadback.ExactPresent, manager.Observe(target));
        Assert.Equal(StartupEntryChange.Disabled, manager.Disable(target));
        Assert.Equal(StartupReadback.AbsentWithRecovery, manager.Observe(target));
        entries.Values[target.Name] = (RegistryValueKind.DWord, string.Empty);
        Assert.Equal(StartupReadback.DifferentOrAbsent, manager.Observe(target));
        Assert.Equal(StartupReadback.Unavailable, manager.Observe(target with { UserSid = "S-1-other" }));
    }

    [Fact]
    public void Presentation_requires_independent_matching_readback_for_verified_stage()
    {
        var now = System.DateTimeOffset.UtcNow;
        Assert.Equal(LocalChangeStage.Verified, StartupChangePresentation.After(StartupEntryChange.Disabled, StartupReadback.AbsentWithRecovery, false, now).Stage);
        Assert.Equal(LocalChangeStage.Executed, StartupChangePresentation.After(StartupEntryChange.Disabled, StartupReadback.ExactPresent, false, now).Stage);
        Assert.Equal(LocalChangeStage.Executed, StartupChangePresentation.After(StartupEntryChange.Restored, StartupReadback.Unavailable, true, now).Stage);
        Assert.Equal(LocalChangeStage.Verified, StartupChangePresentation.After(StartupEntryChange.Restored, StartupReadback.ExactPresent, true, now).Stage);
        Assert.Equal(LocalChangeStage.Refused, StartupChangePresentation.After(StartupEntryChange.NameOccupied, StartupReadback.ExactPresent, true, now).Stage);
        Assert.Equal(LocalChangeStage.Uncertain, StartupChangePresentation.After(StartupEntryChange.RecoveryUnavailable, StartupReadback.AbsentWithRecovery, false, now).Stage);
    }
    private sealed class FakeEntries : IStartupEntryStore
    {
        internal Dictionary<string, (RegistryValueKind Kind, string Data)> Values { get; } = new(System.StringComparer.OrdinalIgnoreCase);
        internal bool FailDelete { get; set; }
        public (RegistryValueKind Kind, string Data)? Read(string name) => Values.TryGetValue(name, out var value) ? value : null;
        public void Delete(string name) { if (FailDelete) throw new System.IO.IOException("Injected delete failure."); Values.Remove(name); }
        public void Write(string name, RegistryValueKind kind, string data)
        { if (!Values.TryAdd(name, (kind, data))) throw new System.IO.IOException("Startup value already exists."); }
    }

    private sealed class FakeRecovery : IStartupRecoveryStore
    {
        internal List<StartupEntryTarget> Values { get; set; } = [];
        public IReadOnlyList<StartupEntryTarget> Read() => Values.ToArray();
        public void Write(IReadOnlyList<StartupEntryTarget> entries) => Values = entries.ToList();
    }
}
