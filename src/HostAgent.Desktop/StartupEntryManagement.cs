using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using Microsoft.Win32;

namespace HostAgent.Desktop;

internal sealed record StartupEntryTarget(string UserSid, string Name, RegistryValueKind Kind, string Data, bool IsDisabled = false, bool HasConflict = false);
internal enum StartupEntryChange { Disabled, Restored, ChangedSincePreview, NameOccupied, Unsupported, RecoveryUnavailable }
internal enum StartupReadback { ExactPresent, AbsentWithRecovery, DifferentOrAbsent, Unavailable }

internal interface IStartupEntryManager
{
    IReadOnlyList<StartupEntryTarget> DisabledEntries();
    StartupEntryChange Disable(StartupEntryTarget target);
    StartupEntryChange Restore(StartupEntryTarget target);
    StartupReadback Observe(StartupEntryTarget target);
}

internal interface IStartupEntryStore
{
    (RegistryValueKind Kind, string Data)? Read(string name);
    void Delete(string name);
    void Write(string name, RegistryValueKind kind, string data);
}

internal interface IStartupRecoveryStore
{
    IReadOnlyList<StartupEntryTarget> Read();
    void Write(IReadOnlyList<StartupEntryTarget> entries);
}

internal sealed class StartupEntryManager : IStartupEntryManager
{
    private readonly string _sid;
    private readonly IStartupEntryStore _entries;
    private readonly IStartupRecoveryStore _recovery;
    private readonly Func<IDisposable>? _gateFactory;
    private static readonly object DefaultGate = new();
    private static StartupEntryManager? _default;
    internal static StartupEntryManager Default
    {
        get { lock (DefaultGate) return _default ??= CreateDefault(); }
    }
    internal static string CurrentUserSid => WindowsIdentity.GetCurrent().User?.Value ?? throw new InvalidOperationException("Current user SID is unavailable.");
    private sealed class GateLease : IDisposable
    {
        private readonly Mutex _mutex;
        internal GateLease(Mutex mutex) => _mutex = mutex;
        public void Dispose() { try { _mutex.ReleaseMutex(); } finally { _mutex.Dispose(); } }
    }

    internal StartupEntryManager(string sid, IStartupEntryStore entries, IStartupRecoveryStore recovery, Func<IDisposable>? gateFactory = null)
    { _sid = sid; _entries = entries; _recovery = recovery; _gateFactory = gateFactory; }

    internal static StartupEntryManager CreateDefault()
    {
        return new(CurrentUserSid, new CurrentUserRunStore(), new JsonStartupRecoveryStore());
    }

    public IReadOnlyList<StartupEntryTarget> DisabledEntries()
    {
        using var gate = AcquireGate();
        var result = new List<StartupEntryTarget>();
        foreach (var entry in _recovery.Read())
        {
            if (entry.UserSid != _sid) continue;
            var current = _entries.Read(entry.Name);
            if (current is null) result.Add(entry with { IsDisabled = true });
            else if (current.Value.Kind != entry.Kind || !string.Equals(current.Value.Data, entry.Data, StringComparison.Ordinal))
                result.Add(entry with { IsDisabled = true, HasConflict = true });
        }
        return result;
    }

    public StartupEntryChange Disable(StartupEntryTarget target)
    {
        using var gate = AcquireGate();
        {
            if (!Valid(target) || target.IsDisabled || !Supported(target.Kind)) return StartupEntryChange.Unsupported;
            var current = _entries.Read(target.Name);
            if (!Matches(current, target)) return StartupEntryChange.ChangedSincePreview;

            var saved = _recovery.Read().ToList();
            var oldRecord = saved.FindIndex(entry => entry.UserSid == _sid && string.Equals(entry.Name, target.Name, StringComparison.OrdinalIgnoreCase));
            if (oldRecord >= 0)
            {
                if (!Matches(current, saved[oldRecord] with { IsDisabled = false })) return StartupEntryChange.NameOccupied;
                saved.RemoveAt(oldRecord); // previous intent did not remove this exact value, or it was restored externally
            }
            var pending = target with { IsDisabled = true };
            saved.Add(pending);
            _recovery.Write(saved); // durable recovery intent before touching the Run value
            try
            {
                if (!Matches(_entries.Read(target.Name), target))
                { saved.RemoveAt(saved.Count - 1); _recovery.Write(saved); return StartupEntryChange.ChangedSincePreview; }
                _entries.Delete(target.Name);
                return StartupEntryChange.Disabled;
            }
            catch
            {
                // Keep the intent. Restore() can determine whether the original still exists or needs recovery.
                return StartupEntryChange.RecoveryUnavailable;
            }
        }
    }

    public StartupEntryChange Restore(StartupEntryTarget target)
    {
        using var gate = AcquireGate();
        {
            if (!Valid(target) || !target.IsDisabled || !Supported(target.Kind)) return StartupEntryChange.Unsupported;
            var saved = _recovery.Read().ToList();
            var index = saved.FindIndex(entry => entry.UserSid == _sid && string.Equals(entry.Name, target.Name, StringComparison.OrdinalIgnoreCase));
            if (index < 0 || (saved[index] with { IsDisabled = false, HasConflict = false }) != (target with { IsDisabled = false, HasConflict = false })) return StartupEntryChange.ChangedSincePreview;

            var current = _entries.Read(target.Name);
            if (current is not null)
            {
                if (current.Value.Kind == target.Kind && string.Equals(current.Value.Data, target.Data, StringComparison.Ordinal))
                { saved.RemoveAt(index); _recovery.Write(saved); return StartupEntryChange.Restored; }
                return StartupEntryChange.NameOccupied;
            }

            try
            {
                _entries.Write(target.Name, target.Kind, target.Data);
                var readback = _entries.Read(target.Name);
                if (readback is null || readback.Value.Kind != target.Kind || !string.Equals(readback.Value.Data, target.Data, StringComparison.Ordinal))
                    return StartupEntryChange.RecoveryUnavailable;
                saved.RemoveAt(index);
                _recovery.Write(saved);
                return StartupEntryChange.Restored;
            }
            catch { return StartupEntryChange.RecoveryUnavailable; }
        }
    }

    // Separate read after the typed operation; never trusts the operation acknowledgement or inventory.
    public StartupReadback Observe(StartupEntryTarget target)
    {
        if (!Valid(target) || !Supported(target.Kind)) return StartupReadback.Unavailable;
        using var gate = AcquireGate();
        var current = _entries.Read(target.Name);
        if (Matches(current, target)) return StartupReadback.ExactPresent;
        if (current is not null) return StartupReadback.DifferentOrAbsent;
        var hasRecovery = _recovery.Read().Any(entry => entry.UserSid == _sid &&
            string.Equals(entry.Name, target.Name, StringComparison.OrdinalIgnoreCase) &&
            entry.Kind == target.Kind && string.Equals(entry.Data, target.Data, StringComparison.Ordinal));
        return hasRecovery ? StartupReadback.AbsentWithRecovery : StartupReadback.DifferentOrAbsent;
    }

    private bool Valid(StartupEntryTarget target) => target.UserSid == _sid && !string.IsNullOrWhiteSpace(target.Name)
        && target.Name.Length <= 256 && target.Data is not null && target.Data.Length <= 32_767;
    private static bool Supported(RegistryValueKind kind) => kind is RegistryValueKind.String or RegistryValueKind.ExpandString;
    private static bool Matches((RegistryValueKind Kind, string Data)? current, StartupEntryTarget target) =>
        current is { } value && value.Kind == target.Kind && string.Equals(value.Data, target.Data, StringComparison.Ordinal);

    private IDisposable AcquireGate()
    {
        if (_gateFactory is not null) return _gateFactory();
        var digest = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(_sid)));
        var security = new MutexSecurity();
        var user = new SecurityIdentifier(_sid);
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new MutexAccessRule(user, MutexRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), MutexRights.FullControl, AccessControlType.Allow));
        var mutex = MutexAcl.Create(false, "Global\\HostAgent.StartupRecovery." + digest, out _, security);
        try
        {
            try { if (!mutex.WaitOne(TimeSpan.FromSeconds(5))) throw new IOException("Startup management is busy in another HostAgent window."); }
            catch (AbandonedMutexException) { }
            return new GateLease(mutex);
        }
        catch { mutex.Dispose(); throw; }
    }
}

internal sealed class CurrentUserRunStore : IStartupEntryStore
{
    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public (RegistryValueKind Kind, string Data)? Read(string name)
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunPath, writable: false);
        if (run is null || !run.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase)) return null;
        var kind = run.GetValueKind(name);
        var value = run.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return (kind, value as string ?? string.Empty);
    }
    public void Delete(string name)
    { using var run = Registry.CurrentUser.OpenSubKey(RunPath, writable: true) ?? throw new IOException("Run key is unavailable."); run.DeleteValue(name, throwOnMissingValue: true); }
    public void Write(string name, RegistryValueKind kind, string data)
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunPath, writable: true) ?? throw new IOException("Run key is unavailable.");
        if (run.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase)) throw new IOException("Startup value already exists.");
        run.SetValue(name, data, kind);
    }
}

internal sealed class JsonStartupRecoveryStore : IStartupRecoveryStore
{
    private sealed record Document(int Version, List<StartupEntryTarget> Entries);
    private readonly string _path;
    internal JsonStartupRecoveryStore() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HostAgent", "startup-recovery.json")) { }
    internal JsonStartupRecoveryStore(string path) => _path = path;

    public IReadOnlyList<StartupEntryTarget> Read()
    {
        if (!File.Exists(_path)) return Array.Empty<StartupEntryTarget>();
        if (new FileInfo(_path).Length > 9_000_000) throw new InvalidDataException("Startup recovery state is too large.");
        var document = JsonSerializer.Deserialize<Document>(File.ReadAllText(_path));
        if (document is not { Version: 1, Entries.Count: <= 256 } || document.Entries.Any(entry =>
            string.IsNullOrWhiteSpace(entry.UserSid) || string.IsNullOrWhiteSpace(entry.Name) || entry.Name.Length > 256 ||
            entry.Data is null || entry.Data.Length > 32_767 ||
            entry.Kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString) || !entry.IsDisabled) ||
            document.Entries.Select(entry => entry.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != document.Entries.Count)
            throw new InvalidDataException("Startup recovery state is invalid.");
        return document.Entries;
    }

    public void Write(IReadOnlyList<StartupEntryTarget> entries)
    {
        if (entries.Count > 256 || entries.Any(entry => !Valid(entry))
            || entries.Select(entry => entry.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Count)
            throw new InvalidDataException("Startup recovery state is invalid.");
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(stream, new Document(1, entries.ToList())); stream.Flush(flushToDisk: true); }
            File.Move(temp, _path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static bool Valid(StartupEntryTarget entry)
    {
        var sid = entry.UserSid;
        var name = entry.Name;
        var data = entry.Data;
        return !string.IsNullOrWhiteSpace(sid) && !string.IsNullOrWhiteSpace(name) && name.Length <= 256
            && data is not null && data.Length <= 32_767
            && (entry.Kind is RegistryValueKind.String or RegistryValueKind.ExpandString) && entry.IsDisabled;
    }
}
