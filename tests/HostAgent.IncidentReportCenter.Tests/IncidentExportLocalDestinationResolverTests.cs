using System.IO;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace HostAgent.IncidentReportCenter.Tests;

public sealed class IncidentExportLocalDestinationResolverTests
{
    private static readonly DateTimeOffset Now = IncidentExportTestData.Now;
    private const string LeafName = "incident-synthetic.json";

    private static string FixtureDirectory() =>
        Path.Combine(Path.GetTempPath(), "HostAgent.IncidentExportResolver." + Guid.NewGuid().ToString("N"));

    private static IncidentExportLocalDestinationEvidence CompleteEvidence(
        string directory,
        DateTimeOffset observedAtUtc,
        bool leafExists = false,
        string? finalDirectoryPath = null,
        ulong directoryFileId = 0x0000000100000002UL)
        => new(
            finalDirectoryPath ?? directory,
            LeafName,
            directoryExists: true,
            isDirectory: true,
            isReparsePoint: false,
            ancestorReparsePoint: false,
            isFixedLocalVolume: true,
            directoryTrusted: true,
            leafExists,
            volumeSerialNumber: 0x11223344,
            directoryFileId,
            observedAtUtc,
            complete: true);

    private static IncidentExportLocalDestinationResolver Resolver(
        IIncidentExportLocalDestinationEvidenceSource source,
        DateTimeOffset nowUtc) => new(source, () => nowUtc);

    [Fact]
    public void Resolve_binds_opaque_digest_identity_but_exposes_no_secret_in_summary()
    {
        var directory = FixtureDirectory();
        var source = new FakeEvidenceSource(_ => CompleteEvidence(directory, Now));
        var resolver = Resolver(source, Now);

        var resolution = resolver.Resolve(directory, LeafName);

        Assert.Equal(IncidentExportLocalDestinationResolutionStatus.Resolved, resolution.Status);
        Assert.Equal(IncidentExportLocalDestinationDenialReason.None, resolution.DenialReason);
        var ticket = Assert.IsType<IncidentExportLocalDestinationTicket>(resolution.Ticket);
        Assert.Equal(directory, ticket.CanonicalDirectoryPath);
        Assert.Equal(LeafName, ticket.FileName);
        Assert.NotNull(ticket.DestinationIdentity);
        Assert.Equal(1, source.CallCount);

        var publicText = resolution.ToString();
        Assert.DoesNotContain(directory, publicText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("incident-synthetic", publicText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("iedl1:", publicText, StringComparison.OrdinalIgnoreCase);

        var denied = IncidentExportLocalDestinationResolution.Denied(
            IncidentExportLocalDestinationDenialReason.EvidenceMissing);
        Assert.Equal("IncidentExportLocalDestinationResolution(Denied, EvidenceMissing)", denied.ToString());
    }

    [Fact]
    public void Identity_is_unique_to_each_issue_and_ticket_is_matched_by_reference()
    {
        var directory = FixtureDirectory();
        var source = new FakeEvidenceSource(_ => CompleteEvidence(directory, Now, directoryFileId: 0x42));
        var first = Resolver(source, Now);
        var second = Resolver(source, Now);

        var firstTicket = Assert.IsType<IncidentExportLocalDestinationTicket>(first.Resolve(directory, LeafName).Ticket);
        var secondTicket = Assert.IsType<IncidentExportLocalDestinationTicket>(second.Resolve(directory, LeafName).Ticket);

        Assert.NotSame(firstTicket, secondTicket);
        Assert.NotEqual(firstTicket.IssuerId, secondTicket.IssuerId);
        Assert.False(firstTicket.DestinationIdentity.Digest.SequenceEqual(secondTicket.DestinationIdentity.Digest));
        var third = Assert.IsType<IncidentExportLocalDestinationTicket>(first.Resolve(directory, LeafName).Ticket);
        Assert.False(firstTicket.DestinationIdentity.Digest.SequenceEqual(third.DestinationIdentity.Digest));

        Assert.True(first.IsIssuedTicket(firstTicket));
        Assert.False(first.IsIssuedTicket(secondTicket));
        Assert.False(first.IsIssuedTicket(null));

        var rebuilt = new IncidentExportLocalDestinationTicket(
            firstTicket.IssuerId,
            firstTicket.CanonicalDirectoryPath,
            firstTicket.FileName,
            firstTicket.DirectoryVolumeSerialNumber,
            firstTicket.DirectoryFileId,
            firstTicket.ObservedAtUtc,
            firstTicket.DestinationIdentity,
            firstTicket.IssuedAtUtc,
            firstTicket.ExpiresAtUtc);
        Assert.False(first.IsIssuedTicket(rebuilt));
    }

    [Fact]
    public void Rejects_relative_unc_device_and_non_canonical_paths()
    {
        var resolver = NoFeasibleEvidenceResolver(Now);

        var cases = new (string Path, IncidentExportLocalDestinationDenialReason Reason)[]
        {
            ("relative\\folder", IncidentExportLocalDestinationDenialReason.DirectoryPathNotAbsolute),
            ("\\\\server\\share", IncidentExportLocalDestinationDenialReason.DirectoryPathNotLocalFixed),
            ("\\\\?\\C:\\folder", IncidentExportLocalDestinationDenialReason.DirectoryPathNotLocalFixed),
            ("\\\\.\\C:\\folder", IncidentExportLocalDestinationDenialReason.DirectoryPathNotLocalFixed),
            ("C:\\folder\\", IncidentExportLocalDestinationDenialReason.DirectoryPathNotCanonical),
            ("C:\\folder\\.\\child", IncidentExportLocalDestinationDenialReason.DirectoryPathNotCanonical),
            ("C:\\folder\\..\\child", IncidentExportLocalDestinationDenialReason.DirectoryPathNotCanonical),
            ("C:\\folder//child", IncidentExportLocalDestinationDenialReason.DirectoryPathNotLocalFixed),
            ("C:\\folder\\\\child", IncidentExportLocalDestinationDenialReason.DirectoryPathNotCanonical),
            ("C:\\folder\\child.", IncidentExportLocalDestinationDenialReason.DirectoryPathNotCanonical),
            ("C:\\PROGRA~1\\child", IncidentExportLocalDestinationDenialReason.DirectoryPathNotCanonical),
            ("C:\\NUL.txt\\child", IncidentExportLocalDestinationDenialReason.DirectoryPathNotCanonical),
            ("C:\\folder\\a:b", IncidentExportLocalDestinationDenialReason.DirectoryPathNotCanonical)
        };

        foreach (var (path, reason) in cases)
        {
            var resolution = resolver.Resolve(path, LeafName);
            Assert.Equal(IncidentExportLocalDestinationResolutionStatus.Denied, resolution.Status);
            Assert.Equal(reason, resolution.DenialReason);
            Assert.Null(resolution.Ticket);
        }
    }

    [Fact]
    public void Rejects_aliases_ads_reserved_names_and_non_new_leaf_names()
    {
        var resolver = NoFeasibleEvidenceResolver(Now);
        var directory = FixtureDirectory();

        var cases = new (string Name, IncidentExportLocalDestinationDenialReason Reason)[]
        {
            ("incident:stream.json", IncidentExportLocalDestinationDenialReason.FileNameHasAds),
            ("incident.txt", IncidentExportLocalDestinationDenialReason.FileNameNotJson),
            (".json", IncidentExportLocalDestinationDenialReason.FileNameNotJson),
            ("incident.json.", IncidentExportLocalDestinationDenialReason.FileNameNotCanonical),
            ("incident.json ", IncidentExportLocalDestinationDenialReason.FileNameNotCanonical),
            ("..", IncidentExportLocalDestinationDenialReason.FileNameNotCanonical),
            ("bad\\name.json", IncidentExportLocalDestinationDenialReason.FileNameInvalid),
            ("bad/name.json", IncidentExportLocalDestinationDenialReason.FileNameInvalid),
            ("bad*name.json", IncidentExportLocalDestinationDenialReason.FileNameInvalid),
            ("CON.json", IncidentExportLocalDestinationDenialReason.FileNameReserved),
            ("nul.json", IncidentExportLocalDestinationDenialReason.FileNameReserved),
            ("COM1.json", IncidentExportLocalDestinationDenialReason.FileNameReserved),
            ("LPT9.json", IncidentExportLocalDestinationDenialReason.FileNameReserved),
            ("COM¹.json", IncidentExportLocalDestinationDenialReason.FileNameReserved),
            ("LPT².json", IncidentExportLocalDestinationDenialReason.FileNameReserved),
            ("CON .json", IncidentExportLocalDestinationDenialReason.FileNameReserved),
            ("CONIN$.json", IncidentExportLocalDestinationDenialReason.FileNameReserved),
            ("ABCDEF~1.json", IncidentExportLocalDestinationDenialReason.FileNameNotCanonical),
            ("bad\ud800.json", IncidentExportLocalDestinationDenialReason.FileNameNotCanonical)
        };

        foreach (var (name, reason) in cases)
        {
            var resolution = resolver.Resolve(directory, name);
            Assert.Equal(IncidentExportLocalDestinationResolutionStatus.Denied, resolution.Status);
            Assert.Equal(reason, resolution.DenialReason);
        }
    }

    [Fact]
    public void Rejects_reparse_leaf_and_ancestor_missing_and_untrusted_directories()
    {
        var directory = FixtureDirectory();
        var cases = new (IncidentExportLocalDestinationEvidence Evidence, IncidentExportLocalDestinationDenialReason Reason)[]
        {
            (CompleteEvidence(directory, Now) with { IsReparsePoint = true },
                IncidentExportLocalDestinationDenialReason.ReparsePointLeaf),
            (CompleteEvidence(directory, Now) with { AncestorReparsePoint = true },
                IncidentExportLocalDestinationDenialReason.ReparsePointAncestor),
            (CompleteEvidence(directory, Now) with { DirectoryExists = false },
                IncidentExportLocalDestinationDenialReason.DirectoryMissing),
            (CompleteEvidence(directory, Now) with { IsDirectory = false },
                IncidentExportLocalDestinationDenialReason.DirectoryNotTrusted),
            (CompleteEvidence(directory, Now) with { DirectoryTrusted = false },
                IncidentExportLocalDestinationDenialReason.DirectoryNotTrusted),
            (CompleteEvidence(directory, Now) with { IsFixedLocalVolume = false },
                IncidentExportLocalDestinationDenialReason.DirectoryPathNotLocalFixed)
        };

        foreach (var (evidence, reason) in cases)
        {
            var resolver = Resolver(new FakeEvidenceSource(_ => evidence), Now);
            var resolution = resolver.Resolve(directory, LeafName);
            Assert.Equal(IncidentExportLocalDestinationResolutionStatus.Denied, resolution.Status);
            Assert.Equal(reason, resolution.DenialReason);
            Assert.Null(resolution.Ticket);
        }
    }

    [Fact]
    public void Rejects_existing_leaf_stale_future_incomplete_or_changed_evidence()
    {
        var directory = FixtureDirectory();
        var cases = new (IncidentExportLocalDestinationEvidence Evidence, IncidentExportLocalDestinationDenialReason Reason)[]
        {
            (CompleteEvidence(directory, Now, leafExists: true),
                IncidentExportLocalDestinationDenialReason.LeafAlreadyExists),
            (CompleteEvidence(directory, Now - IncidentExportLocalDestinationResolver.MaximumObservationAge - TimeSpan.FromSeconds(1)),
                IncidentExportLocalDestinationDenialReason.EvidenceStale),
            (CompleteEvidence(directory, Now + IncidentExportLocalDestinationResolver.MaximumClockSkew + TimeSpan.FromSeconds(1)),
                IncidentExportLocalDestinationDenialReason.EvidenceFromFuture),
            (CompleteEvidence(directory, Now) with { RequestedFileName = "different.json" },
                IncidentExportLocalDestinationDenialReason.EvidenceChanged),
            (CompleteEvidence(directory, Now) with { VolumeSerialNumber = 0 },
                IncidentExportLocalDestinationDenialReason.EvidenceIncomplete),
            (CompleteEvidence(directory, Now - TimeSpan.FromTicks(1)),
                IncidentExportLocalDestinationDenialReason.EvidenceStale),
            (CompleteEvidence(directory, Now + TimeSpan.FromTicks(1)),
                IncidentExportLocalDestinationDenialReason.EvidenceFromFuture),
            (CompleteEvidence(directory, Now) with { Complete = false },
                IncidentExportLocalDestinationDenialReason.EvidenceIncomplete),
            (CompleteEvidence(directory, Now) with { DirectoryFileId = 0 },
                IncidentExportLocalDestinationDenialReason.EvidenceIncomplete),
            (CompleteEvidence(directory, Now, finalDirectoryPath: FixtureDirectory()),
                IncidentExportLocalDestinationDenialReason.EvidenceChanged)
        };

        foreach (var (evidence, reason) in cases)
        {
            var resolver = Resolver(new FakeEvidenceSource(_ => evidence), Now);
            var resolution = resolver.Resolve(directory, LeafName);
            Assert.Equal(IncidentExportLocalDestinationResolutionStatus.Denied, resolution.Status);
            Assert.Equal(reason, resolution.DenialReason);
        }
    }

    [Fact]
    public void Rejects_invalid_lifetime_and_evidence_source_failures_without_leaking()
    {
        var directory = FixtureDirectory();

        var tooShort = Resolver(new FakeEvidenceSource(_ => CompleteEvidence(directory, Now)), Now)
            .Resolve(directory, LeafName, TimeSpan.Zero);
        Assert.Equal(IncidentExportLocalDestinationDenialReason.LifetimeInvalid, tooShort.DenialReason);

        var tooLong = Resolver(new FakeEvidenceSource(_ => CompleteEvidence(directory, Now)), Now)
            .Resolve(directory, LeafName,
                IncidentExportLocalDestinationResolver.MaximumTicketLifetime + TimeSpan.FromSeconds(1));
        Assert.Equal(IncidentExportLocalDestinationDenialReason.LifetimeInvalid, tooLong.DenialReason);

        var nullEvidence = Resolver(new FakeEvidenceSource(_ => null), Now).Resolve(directory, LeafName);
        Assert.Equal(IncidentExportLocalDestinationDenialReason.EvidenceMissing, nullEvidence.DenialReason);

        var throwing = Resolver(new FakeEvidenceSource(_ => throw new IOException("boom")), Now)
            .Resolve(directory, LeafName);
        Assert.Equal(IncidentExportLocalDestinationDenialReason.EvidenceMissing, throwing.DenialReason);
        Assert.DoesNotContain(directory, throwing.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Ticket_expires_and_slow_or_regressed_clock_fails_closed()
    {
        var directory = FixtureDirectory();
        var now = Now;
        var source = new FakeEvidenceSource(_ => CompleteEvidence(directory, now));
        var resolver = new IncidentExportLocalDestinationResolver(source, () => now);
        var ticket = Assert.IsType<IncidentExportLocalDestinationTicket>(
            resolver.Resolve(directory, LeafName, TimeSpan.FromSeconds(1)).Ticket);
        now = Now.AddSeconds(1);
        Assert.False(resolver.IsIssuedTicket(ticket));
        now = Now.AddTicks(-1);
        Assert.False(resolver.IsIssuedTicket(ticket));

        now = Now;
        source = new FakeEvidenceSource(_ =>
        {
            now += TimeSpan.FromSeconds(31);
            return CompleteEvidence(directory, now);
        });
        resolver = new IncidentExportLocalDestinationResolver(source, () => now);
        Assert.Equal(IncidentExportLocalDestinationDenialReason.EvidenceStale,
            resolver.Resolve(directory, LeafName).DenialReason);

        now = Now;
        source = new FakeEvidenceSource(_ =>
        {
            now -= TimeSpan.FromSeconds(1);
            return CompleteEvidence(directory, now);
        });
        resolver = new IncidentExportLocalDestinationResolver(source, () => now);
        Assert.Equal(IncidentExportLocalDestinationDenialReason.EvidenceStale,
            resolver.Resolve(directory, LeafName).DenialReason);
    }

    [Fact]
    public void Missing_request_is_denied()
    {
        var resolver = NoFeasibleEvidenceResolver(Now);
        Assert.Equal(IncidentExportLocalDestinationDenialReason.MissingRequest,
            resolver.Resolve(null, LeafName).DenialReason);
        Assert.Equal(IncidentExportLocalDestinationDenialReason.MissingRequest,
            resolver.Resolve("  ", LeafName).DenialReason);
        Assert.Equal(IncidentExportLocalDestinationDenialReason.MissingRequest,
            resolver.Resolve("C:\\folder", null).DenialReason);
    }

    [Fact]
    public void Production_resolver_reads_only_an_existing_fixture_directory_without_creating_the_leaf()
    {
        if (!OperatingSystem.IsWindows()) return;

        var directory = FixtureDirectory();
        var info = Directory.CreateDirectory(directory);
        var leaf = Path.Combine(directory, LeafName);
        try
        {
            // Only our uniquely created fixture is modified. Supply a private ACL
            // so the native success assertion cannot silently pass via denial.
            using var user = System.Security.Principal.WindowsIdentity.GetCurrent();
            var security = new System.Security.AccessControl.DirectorySecurity();
            security.SetOwner(user.User!);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                user.User!, System.Security.AccessControl.FileSystemRights.FullControl,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit |
                System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                System.Security.AccessControl.PropagationFlags.None,
                System.Security.AccessControl.AccessControlType.Allow));
            info.SetAccessControl(security);

            var resolver = new IncidentExportLocalDestinationResolver();
            var resolution = resolver.Resolve(directory, LeafName);
            Assert.True(resolution.IsResolved, resolution.ToString());
            var ticket = Assert.IsType<IncidentExportLocalDestinationTicket>(resolution.Ticket);
            Assert.Equal(directory, ticket.CanonicalDirectoryPath);
            Assert.NotEqual(0UL, ticket.DirectoryFileId);
            Assert.True(resolver.IsIssuedTicket(ticket));
            Assert.False(File.Exists(leaf));
            Assert.False(Directory.Exists(leaf));

            // A test-owned file, and then a directory with the same leaf name,
            // must both be denied without changing the existing object.
            File.WriteAllText(leaf, "test-fixture");
            Assert.Equal(IncidentExportLocalDestinationDenialReason.LeafAlreadyExists,
                resolver.Resolve(directory, LeafName).DenialReason);
            Assert.Equal("test-fixture", File.ReadAllText(leaf));
            File.Delete(leaf);
            Directory.CreateDirectory(leaf);
            Assert.Equal(IncidentExportLocalDestinationDenialReason.LeafAlreadyExists,
                resolver.Resolve(directory, LeafName).DenialReason);
            Assert.True(Directory.Exists(leaf));
            Directory.Delete(leaf);
        }
        finally
        {
            if (File.Exists(leaf)) File.Delete(leaf);
            if (Directory.Exists(leaf)) Directory.Delete(leaf);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public void Missing_directory_behind_a_test_owned_junction_is_denied_as_reparse_ancestor()
    {
        if (!OperatingSystem.IsWindows()) return;

        var root = FixtureDirectory();
        var target = Path.Combine(root, "empty-target");
        var junction = Path.Combine(root, "junction");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(junction);
        try
        {
            CreateDirectoryJunction(junction, target);

            var resolution = new IncidentExportLocalDestinationResolver()
                .Resolve(Path.Combine(junction, "missing-leaf"), LeafName);

            Assert.Equal(IncidentExportLocalDestinationResolutionStatus.Denied, resolution.Status);
            Assert.Equal(IncidentExportLocalDestinationDenialReason.ReparsePointAncestor, resolution.DenialReason);
            Assert.False(Directory.Exists(Path.Combine(target, "missing-leaf")));
            Assert.Empty(Directory.GetFileSystemEntries(target));
        }
        finally
        {
            // Directory.Delete on a junction removes the test-owned link itself; it does not
            // recursively traverse the target. The target and root are also test-owned.
            if (Directory.Exists(junction)) Directory.Delete(junction);
            if (Directory.Exists(target)) Directory.Delete(target);
            if (Directory.Exists(root)) Directory.Delete(root);
        }
    }

    private static void CreateDirectoryJunction(string junctionPath, string targetPath)
    {
        const uint GenericWrite = 0x40000000;
        const uint ShareReadWriteDelete = 0x00000007;
        const uint OpenExisting = 3;
        const uint FileFlagOpenReparsePoint = 0x00200000;
        const uint FileFlagBackupSemantics = 0x02000000;
        const uint FsctlSetReparsePoint = 0x000900A4;
        const uint MountPointTag = 0xA0000003;

        var fullTargetPath = Path.GetFullPath(targetPath);
        var substituteName = @"\??\" + fullTargetPath;
        var substituteBytes = System.Text.Encoding.Unicode.GetBytes(substituteName);
        var printBytes = System.Text.Encoding.Unicode.GetBytes(fullTargetPath);
        var pathBufferLength = substituteBytes.Length + sizeof(char) + printBytes.Length + sizeof(char);
        var reparseDataLength = 8 + pathBufferLength;
        var buffer = new byte[8 + reparseDataLength];

        BinaryPrimitives.WriteUInt32LittleEndian(buffer, MountPointTag);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4), checked((ushort)reparseDataLength));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(10), checked((ushort)substituteBytes.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(12), checked((ushort)(substituteBytes.Length + sizeof(char))));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(14), checked((ushort)printBytes.Length));
        substituteBytes.CopyTo(buffer, 16);
        printBytes.CopyTo(buffer, 16 + substituteBytes.Length + sizeof(char));

        using var handle = CreateFile(junctionPath, GenericWrite, ShareReadWriteDelete,
            IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint | FileFlagBackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (!DeviceIoControl(handle, FsctlSetReparsePoint, buffer, checked((uint)buffer.Length),
                IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device, uint controlCode, byte[] inputBuffer, uint inputBufferSize,
        IntPtr outputBuffer, uint outputBufferSize, out uint bytesReturned, IntPtr overlapped);

    private static IncidentExportLocalDestinationResolver NoFeasibleEvidenceResolver(DateTimeOffset nowUtc) =>
        Resolver(new FakeEvidenceSource(_ => null), nowUtc);

    private sealed class FakeEvidenceSource(
        Func<(string Directory, string FileName), IncidentExportLocalDestinationEvidence?> read)
        : IIncidentExportLocalDestinationEvidenceSource
    {
        private int _callCount;

        public int CallCount => _callCount;

        public IncidentExportLocalDestinationEvidence? ReadEvidence(
            string canonicalDirectoryPath, string fileName)
        {
            Interlocked.Increment(ref _callCount);
            return read((canonicalDirectoryPath, fileName));
        }
    }
}
