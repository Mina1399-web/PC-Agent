using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using HostAgent.NotificationCenter.Models;
using HostAgent.NotificationCenter.Persistence;
using Xunit;

namespace HostAgent.NotificationCenter.Persistence.Tests;

[SupportedOSPlatform("windows")]
public sealed class LocalNotificationPreferenceStoreInitializerTests : IDisposable
{
    private static readonly NotificationPreferenceTarget Target = new("initializer/current-user");
    private readonly string _root;
    private readonly string _directory;
    private readonly string _filePath;

    public LocalNotificationPreferenceStoreInitializerTests()
    {
        _root = Path.Combine(
            Path.GetTempPath(),
            $"HostAgent.LocalPreferenceInitializer.{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        ProtectDirectory(_root);
        _directory = Path.Combine(_root, "notifications");
        _filePath = Path.Combine(_directory, "preferences.store");
    }

    [Fact]
    public async Task FreshInitializationCreatesDefaultOffAndConfirmedSavePersistsAcrossReload()
    {
        var first = await InitializeAsync();
        Assert.True(first.Succeeded);
        Assert.Equal(PersistenceCodes.Success, first.Code);
        Assert.Equal(1, first.Record?.Revision);

        var initialLoad = await new NotificationPreferenceCoordinator(first.Store!)
            .LoadAsync(Target);
        Assert.True(initialLoad.Succeeded);
        Assert.Equal(1, initialLoad.Revision);
        Assert.Equal(NotificationPreferences.DefaultOff, initialLoad.Preferences);

        var proposed = NotificationPreferences.DefaultOff
            .WithEnabled(NotificationChannel.LocalInApp, true);
        var commit = await CommitAsync(first.Store!, proposed, expectedRevision: 1);
        if (!commit.Succeeded)
        {
            var failureReadback = await first.Store!.ReadAsync(Target);
            Assert.True(commit.Succeeded,
                $"Commit code {commit.Code}; readback {failureReadback.Status}/{failureReadback.Code}, " +
                $"revision {(failureReadback.Record is null ? "none" : failureReadback.Record.Revision.ToString())}.");
        }
        Assert.Equal(PersistenceCodes.Success, commit.Code);

        var second = await InitializeAsync();
        Assert.True(second.Succeeded);
        Assert.Equal(PersistenceCodes.Success, second.Code);
        Assert.Equal(2, second.Record?.Revision);

        var reloaded = await new NotificationPreferenceCoordinator(second.Store!)
            .LoadAsync(Target);
        Assert.True(reloaded.Succeeded);
        Assert.Equal(2, reloaded.Revision);
        Assert.Equal(proposed, reloaded.Preferences);
    }

    [Fact]
    public async Task RevisionConflictIsRejectedAndDoesNotOverwriteConfirmedState()
    {
        var initialization = await InitializeAsync();
        Assert.True(initialization.Succeeded);
        var proposed = NotificationPreferences.DefaultOff
            .WithEnabled(NotificationChannel.LocalInApp, true);

        var conflict = await CommitAsync(initialization.Store!, proposed, expectedRevision: 2);

        Assert.False(conflict.Succeeded);
        Assert.Equal(PersistenceCodes.RevisionConflict, conflict.Code);
        var readback = await initialization.Store!.ReadAsync(Target);
        Assert.Equal(NotificationPreferenceStoreReadStatus.Available, readback.Status);
        Assert.Equal(1, readback.Record?.Revision);
        Assert.Equal(initialization.Record!.Bytes.ToArray(), readback.Record!.Bytes.ToArray());
        var reloaded = await new NotificationPreferenceCoordinator(initialization.Store!)
            .LoadAsync(Target);
        Assert.Equal(NotificationPreferences.DefaultOff, reloaded.Preferences);
    }

    [Fact]
    public async Task WrongTargetIsRejectedWithoutReinitialization()
    {
        var otherTarget = new NotificationPreferenceTarget("initializer/other-user");
        var other = await new LocalNotificationPreferenceStoreInitializer(
            otherTarget, _directory, "preferences.store", TimeSpan.FromSeconds(2))
            .InitializeAsync();
        Assert.True(other.Succeeded);
        var original = await File.ReadAllBytesAsync(_filePath);

        var result = await InitializeAsync();

        Assert.False(result.Succeeded);
        Assert.Equal(PersistenceCodes.TargetMismatch, result.Code);
        Assert.Null(result.Record);
        Assert.Equal(original, await File.ReadAllBytesAsync(_filePath));
    }

    [Fact]
    public async Task StandardWindowsProfileAclIsAccepted()
    {
        new DirectoryInfo(_directory).Create();
        ProtectDirectory(_directory, includeStandardWindowsPrincipals: true);

        var result = await InitializeAsync();

        Assert.True(result.Succeeded);
        Assert.Equal(PersistenceCodes.Success, result.Code);
        Assert.Equal(NotificationPreferences.DefaultOff,
            NotificationPreferencesCodec.Decode(result.Record!.Bytes).Preferences);
    }

    [Fact]
    public async Task ReadOnlyStandardUsersAccessIsAccepted()
    {
        new DirectoryInfo(_directory).Create();
        ProtectDirectory(_directory, includeReadOnlyUsers: true);

        var result = await InitializeAsync();

        Assert.True(result.Succeeded);
        Assert.Equal(PersistenceCodes.Success, result.Code);
        Assert.Equal(NotificationPreferences.DefaultOff,
            NotificationPreferencesCodec.Decode(result.Record!.Bytes).Preferences);

        AllowReadOnlyUsersFile(_filePath);
        var proposed = NotificationPreferences.DefaultOff
            .WithEnabled(NotificationChannel.LocalInApp, true);
        var commit = await CommitAsync(result.Store!, proposed, expectedRevision: 1);
        Assert.True(commit.Succeeded, $"Commit failed with {commit.Code}.");

        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileInfo(_filePath).GetAccessControl();
        Assert.Equal(identity.User, security.GetOwner(typeof(SecurityIdentifier)));
        Assert.Contains(
            security.GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>(),
            rule => rule.AccessControlType == AccessControlType.Allow &&
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null)
                    .Equals(rule.IdentityReference) &&
                (rule.FileSystemRights & FileSystemRights.ReadAndExecute) ==
                    FileSystemRights.ReadAndExecute);
        var readback = await result.Store!.ReadAsync(Target);
        Assert.Equal(NotificationPreferenceStoreReadStatus.Available, readback.Status);
        Assert.Equal(2, readback.Record?.Revision);
        Assert.Equal(NotificationPreferencesCodec.Serialize(proposed).Bytes.ToArray(),
            readback.Record?.Bytes.ToArray());
    }

    [Fact]
    public void ProtectedReplacementFileIsCreatedWithItsOwnerAclBeforeWriting()
    {
        new DirectoryInfo(_directory).Create();
        ProtectDirectory(_directory, includeReadOnlyUsers: true);
        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetOwner(identity.User!);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        var replacementPath = Path.Combine(_directory, "replacement.tmp");

        using (var stream = LocalNotificationPreferenceStoreInitializer.CreateProtectedFileStream(
                   replacementPath, security))
        {
            Assert.Equal(0, stream.Length);
        }

        var applied = new FileInfo(replacementPath).GetAccessControl();
        Assert.Equal(identity.User, applied.GetOwner(typeof(SecurityIdentifier)));
        var rules = applied.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToArray();
        Assert.Single(rules);
        Assert.Equal(identity.User, rules[0].IdentityReference);
        Assert.Equal(FileSystemRights.FullControl, rules[0].FileSystemRights);
        Assert.Equal(AccessControlType.Allow, rules[0].AccessControlType);
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(87, false)]
    public void SecurityReadErrorsMapToDeniedOrUnavailable(int nativeStatus, bool accessDenied)
    {
        var exception = LocalNotificationPreferenceStoreInitializer.MapSecurityReadError(nativeStatus);

        if (accessDenied)
        {
            var denied = Assert.IsType<UnauthorizedAccessException>(exception);
            Assert.IsType<System.ComponentModel.Win32Exception>(denied.InnerException);
        }
        else
        {
            var unavailable = Assert.IsType<IOException>(exception);
            Assert.IsType<System.ComponentModel.Win32Exception>(unavailable.InnerException);
        }
    }

    [Fact]
    public void ReorderedAllowAndDenyAccessRulesDoNotMatch()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var denyThenAllow = CreateSecurityDescriptor(identity.User!,
            AceQualifier.AccessDenied, AceQualifier.AccessAllowed);
        var allowThenDeny = CreateSecurityDescriptor(identity.User!,
            AceQualifier.AccessAllowed, AceQualifier.AccessDenied);

        Assert.True(LocalNotificationPreferenceStoreInitializer.AreDaclBinaryFormsEqual(
            denyThenAllow, denyThenAllow));
        Assert.False(LocalNotificationPreferenceStoreInitializer.AreDaclBinaryFormsEqual(
            denyThenAllow, allowThenDeny));
    }

    [Fact]
    public void NullDaclIsNotAcceptedAsMatchingOrAsAnEmptyDacl()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var nullDacl = CreateSecurityDescriptor(identity.User!, null, ControlFlags.None);
        var emptyDacl = CreateSecurityDescriptor(
            identity.User!, new RawAcl(GenericAcl.AclRevision, 0), ControlFlags.DiscretionaryAclPresent);

        Assert.False(LocalNotificationPreferenceStoreInitializer.AreDaclBinaryFormsEqual(
            nullDacl, nullDacl));
        Assert.False(LocalNotificationPreferenceStoreInitializer.AreDaclBinaryFormsEqual(
            nullDacl, emptyDacl));
        Assert.True(LocalNotificationPreferenceStoreInitializer.AreDaclBinaryFormsEqual(
            emptyDacl, emptyDacl));
    }

    private static byte[] CreateSecurityDescriptor(
        SecurityIdentifier identity,
        AceQualifier first,
        AceQualifier second)
    {
        var dacl = new RawAcl(GenericAcl.AclRevision, 2);
        dacl.InsertAce(0, new CommonAce(
            AceFlags.None, first, (int)FileSystemRights.WriteData, identity, false, null));
        dacl.InsertAce(1, new CommonAce(
            AceFlags.None, second, (int)FileSystemRights.ReadData, identity, false, null));
        return CreateSecurityDescriptor(identity, dacl, ControlFlags.DiscretionaryAclPresent);
    }

    private static byte[] CreateSecurityDescriptor(
        SecurityIdentifier identity,
        RawAcl? dacl,
        ControlFlags controlFlags)
    {
        var descriptor = new RawSecurityDescriptor(controlFlags, identity, identity, null, dacl);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }

    [Fact]
    public async Task UnavailableExistingFileIsVisibleAndPreserved()
    {
        var initialization = await InitializeAsync();
        Assert.True(initialization.Succeeded);
        var original = await File.ReadAllBytesAsync(_filePath);
        using var exclusive = new FileStream(
            _filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var result = await new LocalNotificationPreferenceStoreInitializer(
            Target, _directory, "preferences.store", TimeSpan.FromMilliseconds(50))
            .InitializeAsync();

        Assert.False(result.Succeeded);
        Assert.Equal(PersistenceCodes.Unavailable, result.Code);
        Assert.Null(result.Record);
        exclusive.Dispose();
        Assert.Equal(original, await File.ReadAllBytesAsync(_filePath));
    }

    [Fact]
    public async Task CancellationBeforeInitializationDoesNotCreateState()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var result = await InitializeAsync(cancellation.Token);

        Assert.False(result.Succeeded);
        Assert.Equal(PersistenceCodes.Canceled, result.Code);
        Assert.Null(result.Store);
        Assert.Null(result.Record);
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public async Task CorruptExistingFileIsRejectedAndPreservedWithoutReinitialization()
    {
        var initialization = await InitializeAsync();
        Assert.True(initialization.Succeeded);
        var corrupt = new byte[] { 0x48, 0x41, 0x2c };
        await File.WriteAllBytesAsync(_filePath, corrupt);

        var result = await InitializeAsync();

        Assert.False(result.Succeeded);
        Assert.Equal(PersistenceCodes.Malformed, result.Code);
        Assert.Null(result.Store);
        Assert.Null(result.Record);
        Assert.Equal(corrupt, await File.ReadAllBytesAsync(_filePath));
    }

    [Fact]
    public async Task HardLinkedExistingFileIsRejectedAndPreserved()
    {
        var initialization = await InitializeAsync();
        Assert.True(initialization.Succeeded);
        var original = await File.ReadAllBytesAsync(_filePath);
        var aliasPath = Path.Combine(_root, "preferences-alias.store");
        if (!CreateHardLink(aliasPath, _filePath, IntPtr.Zero)) throw new System.ComponentModel.Win32Exception();
        var result = await InitializeAsync();
        Assert.False(result.Succeeded);
        Assert.Equal(PersistenceCodes.Denied, result.Code);
        Assert.Null(result.Store);
        Assert.Null(result.Record);
        Assert.Equal(original, await File.ReadAllBytesAsync(_filePath));
    }

    [Fact]
    public async Task InsecureDirectoryIsRejectedAndTheExistingFileIsPreserved()
    {
        var initialization = await InitializeAsync();
        Assert.True(initialization.Succeeded);
        var original = await File.ReadAllBytesAsync(_filePath);
        try
        {
            AllowWorldWrite(_directory);

            var result = await InitializeAsync();

            Assert.False(result.Succeeded);
            Assert.Equal(PersistenceCodes.Denied, result.Code);
            Assert.Null(result.Store);
            Assert.Null(result.Record);
            Assert.Equal(original, await File.ReadAllBytesAsync(_filePath));
        }
        finally
        {
            ProtectDirectory(_directory);
        }
    }

    [Fact]
    public async Task InsecureExistingFileAclIsRejectedAndPreserved()
    {
        var initialization = await InitializeAsync();
        Assert.True(initialization.Succeeded);
        var original = await File.ReadAllBytesAsync(_filePath);
        try
        {
            AllowWorldWriteFile(_filePath);
            var result = await InitializeAsync();
            Assert.False(result.Succeeded);
            Assert.Equal(PersistenceCodes.Denied, result.Code);
            Assert.Null(result.Store);
            Assert.Null(result.Record);
            Assert.Equal(original, await File.ReadAllBytesAsync(_filePath));
        }
        finally
        {
            ProtectFile(_filePath);
        }
    }

    [Fact]
    public async Task NullDaclExistingFileIsRejectedAndPreserved()
    {
        var initialization = await InitializeAsync();
        Assert.True(initialization.Succeeded);
        var original = await File.ReadAllBytesAsync(_filePath);
        try
        {
            SetNullDacl(_filePath);

            var result = await InitializeAsync();

            Assert.False(result.Succeeded);
            Assert.Equal(PersistenceCodes.Denied, result.Code);
            Assert.Null(result.Store);
            Assert.Null(result.Record);
            Assert.Equal(original, await File.ReadAllBytesAsync(_filePath));
        }
        finally
        {
            ProtectFile(_filePath);
        }
    }

    [Fact]
    public async Task ExistingStoreRejectsAclChangedAfterInitialization()
    {
        var initialization = await InitializeAsync();
        Assert.True(initialization.Succeeded);
        var original = await File.ReadAllBytesAsync(_filePath);
        try
        {
            AllowWorldWriteFile(_filePath);
            var load = await initialization.Store!.ReadAsync(Target);
            Assert.Equal(NotificationPreferenceStoreReadStatus.Denied, load.Status);
            var commit = await CommitAsync(initialization.Store!,
                NotificationPreferences.DefaultOff.WithEnabled(NotificationChannel.LocalInApp, true), 1);
            Assert.False(commit.Succeeded);
            Assert.Equal(original, await File.ReadAllBytesAsync(_filePath));
        }
        finally { ProtectFile(_filePath); }
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) ProtectDirectory(_directory);
        if (Directory.Exists(_root))
        {
            ProtectDirectory(_root);
            Directory.Delete(_root, recursive: true);
        }
    }

    private Task<LocalNotificationPreferenceStoreInitializationResult> InitializeAsync(
        CancellationToken cancellationToken = default) =>
        new LocalNotificationPreferenceStoreInitializer(Target, _directory, "preferences.store", TimeSpan.FromSeconds(2))
            .InitializeAsync(cancellationToken);

    private static async Task<NotificationPreferenceCommitResult> CommitAsync(
        INotificationPreferenceStore store,
        NotificationPreferences proposed,
        long expectedRevision)
    {
        var request = new NotificationPreferencesCommitRequest(Target, expectedRevision, proposed);
        var encoded = NotificationPreferencesCodec.Serialize(proposed);
        return await new NotificationPreferenceCoordinator(store).CommitAsync(
            request,
            new NotificationPreferencesCommitConfirmation(
                Target,
                expectedRevision,
                encoded.Bytes,
                Confirmed: true));
    }

    private static void ProtectDirectory(
        string path,
        bool includeStandardWindowsPrincipals = false,
        bool includeReadOnlyUsers = false)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new DirectorySecurity();
        security.SetOwner(identity.User!);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new(
            identity.User!,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        if (includeStandardWindowsPrincipals)
        {
            security.AddAccessRule(new(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            security.AddAccessRule(new(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }
        if (includeReadOnlyUsers)
            security.AddAccessRule(new(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security);
    }

    private static void AllowWorldWrite(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new DirectorySecurity();
        security.SetOwner(identity.User!);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new(
            identity.User!,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.WriteData,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security);
    }

    private static void ProtectFile(string path) => SetFileAcl(path, worldWrite: false);

    private static void AllowReadOnlyUsersFile(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetOwner(identity.User!);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute,
            AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
    }

    private static void AllowWorldWriteFile(string path) => SetFileAcl(path, worldWrite: true);

    private static void SetNullDacl(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var descriptor = new RawSecurityDescriptor(
            ControlFlags.DiscretionaryAclPresent,
            identity.User,
            null,
            null,
            null);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        var security = new FileSecurity();
        security.SetSecurityDescriptorBinaryForm(bytes, AccessControlSections.Access);
        new FileInfo(path).SetAccessControl(security);
    }

    private static void SetFileAcl(string path, bool worldWrite)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetOwner(identity.User!);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        if (worldWrite)
            security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.WriteData, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);
}
