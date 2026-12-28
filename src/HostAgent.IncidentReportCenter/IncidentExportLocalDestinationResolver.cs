using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HostAgent.IncidentReportCenter;

/// <summary>
/// Bounded, read-only resolver that binds an explicit trusted caller selection of an existing
/// local directory plus a new canonical JSON file name to a fresh, issuer-owned destination
/// ticket. It consumes point-in-time, read-only filesystem evidence only: it never creates,
/// writes, renames, deletes or overwrites anything, exposes no picker or UI, and does not
/// authorize or perform a write. The observations here are not race-proof against a concurrent
/// or privileged writer; a future independently reviewed exclusive-create writer must revalidate
/// the exact directory and ticket before any create-new operation.
/// </summary>
internal sealed class IncidentExportLocalDestinationResolver
{
    internal const int MaxDirectoryPathLength = 512;
    internal const int MaxFileNameLength = 128;
    private const int MaxTokenLength = IncidentExportConsentCoordinator.MaxDestinationIdentityLength;
    private const string TokenPrefix = "iedl1:";
    private const string JsonExtension = ".json";

    internal static TimeSpan MaximumObservationAge => TimeSpan.FromSeconds(30);
    internal static TimeSpan MaximumClockSkew => TimeSpan.Zero;
    internal static TimeSpan MinimumTicketLifetime => TimeSpan.FromSeconds(1);
    internal static TimeSpan MaximumTicketLifetime => TimeSpan.FromMinutes(10);
    internal static TimeSpan DefaultTicketLifetime => TimeSpan.FromMinutes(2);

    private static readonly char[] InvalidPathSegmentCharacters = ['<', '>', '"', '|', '?', '*'];
    private readonly ConditionalWeakTable<IncidentExportLocalDestinationTicket, object> _issuedTickets = new();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly IIncidentExportLocalDestinationEvidenceSource _evidenceSource;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Guid _resolverId = Guid.NewGuid();

    internal IncidentExportLocalDestinationResolver(
        IIncidentExportLocalDestinationEvidenceSource? evidenceSource = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _evidenceSource = evidenceSource ?? CreateWindowsEvidenceSource();
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
    }

    private static IIncidentExportLocalDestinationEvidenceSource CreateWindowsEvidenceSource()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        return new WindowsIncidentExportLocalDestinationEvidenceSource();
    }

    /// <summary>
    /// Resolves a single explicit caller selection into an opaque destination identity and ticket.
    /// Denials never carry the selected path, file name or token; they expose only a reason code.
    /// </summary>
    internal IncidentExportLocalDestinationResolution Resolve(
        string? directoryPath,
        string? fileName,
        TimeSpan? lifetime = null)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || string.IsNullOrWhiteSpace(fileName))
            return Denied(IncidentExportLocalDestinationDenialReason.MissingRequest);

        if (!TryValidateCanonicalDirectoryPath(directoryPath, out var canonicalDirectory, out var pathReason))
            return Denied(pathReason);
        if (!TryValidateCanonicalFileName(fileName, out var nameReason))
            return Denied(nameReason);

        var ticketLifetime = lifetime ?? DefaultTicketLifetime;
        if (ticketLifetime < MinimumTicketLifetime || ticketLifetime > MaximumTicketLifetime)
            return Denied(IncidentExportLocalDestinationDenialReason.LifetimeInvalid);

        var startedAtUtc = _utcNow();

        IncidentExportLocalDestinationEvidence? evidence;
        try
        {
            evidence = _evidenceSource.ReadEvidence(canonicalDirectory, fileName);
        }
        catch (UnauthorizedAccessException) { return Denied(IncidentExportLocalDestinationDenialReason.EvidenceMissing); }
        catch (IOException) { return Denied(IncidentExportLocalDestinationDenialReason.EvidenceMissing); }
        catch (NotSupportedException) { return Denied(IncidentExportLocalDestinationDenialReason.EvidenceMissing); }
        catch (System.Security.SecurityException) { return Denied(IncidentExportLocalDestinationDenialReason.EvidenceMissing); }

        var nowUtc = _utcNow();
        if (nowUtc < startedAtUtc || nowUtc - startedAtUtc > MaximumObservationAge)
            return Denied(IncidentExportLocalDestinationDenialReason.EvidenceStale);
        if (evidence is null)
            return Denied(IncidentExportLocalDestinationDenialReason.EvidenceMissing);
        if (!evidence.Complete)
            return Denied(IncidentExportLocalDestinationDenialReason.EvidenceIncomplete);
        if (!evidence.DirectoryExists)
            return Denied(IncidentExportLocalDestinationDenialReason.DirectoryMissing);
        if (!evidence.IsDirectory)
            return Denied(IncidentExportLocalDestinationDenialReason.DirectoryNotTrusted);
        if (evidence.IsReparsePoint)
            return Denied(IncidentExportLocalDestinationDenialReason.ReparsePointLeaf);
        if (evidence.AncestorReparsePoint)
            return Denied(IncidentExportLocalDestinationDenialReason.ReparsePointAncestor);
        if (!evidence.IsFixedLocalVolume)
            return Denied(IncidentExportLocalDestinationDenialReason.DirectoryPathNotLocalFixed);
        if (!evidence.DirectoryTrusted)
            return Denied(IncidentExportLocalDestinationDenialReason.DirectoryNotTrusted);
        if (evidence.LeafExists)
            return Denied(IncidentExportLocalDestinationDenialReason.LeafAlreadyExists);
        if (!string.Equals(evidence.FinalDirectoryPath, canonicalDirectory, StringComparison.Ordinal) ||
            !string.Equals(evidence.RequestedFileName, fileName, StringComparison.Ordinal))
            return Denied(IncidentExportLocalDestinationDenialReason.EvidenceChanged);
        if (evidence.DirectoryFileId == 0 || evidence.VolumeSerialNumber == 0)
            return Denied(IncidentExportLocalDestinationDenialReason.EvidenceIncomplete);
        if (evidence.ObservedAtUtc > nowUtc)
            return Denied(IncidentExportLocalDestinationDenialReason.EvidenceFromFuture);
        if (evidence.ObservedAtUtc < startedAtUtc || nowUtc - evidence.ObservedAtUtc > MaximumObservationAge)
            return Denied(IncidentExportLocalDestinationDenialReason.EvidenceStale);

        if (nowUtc > DateTimeOffset.MaxValue - ticketLifetime)
            return Denied(IncidentExportLocalDestinationDenialReason.LifetimeInvalid);
        var identity = BuildIdentity(evidence, canonicalDirectory, fileName);
        var ticket = new IncidentExportLocalDestinationTicket(
            _resolverId,
            canonicalDirectory,
            fileName,
            evidence.VolumeSerialNumber,
            evidence.DirectoryFileId,
            evidence.ObservedAtUtc,
            identity,
            nowUtc,
            nowUtc + ticketLifetime);
        _issuedTickets.Add(ticket, new object());
        return IncidentExportLocalDestinationResolution.Success(ticket);
    }

    /// <summary>
    /// Returns true only for the exact, immutable ticket instance this resolver issued. A ticket
    /// from another resolver, a reconstructed ticket or null is rejected by reference ownership.
    /// </summary>
    internal bool IsIssuedTicket(IncidentExportLocalDestinationTicket? ticket)
    {
        if (ticket is null) return false;
        var now = _utcNow();
        return ticket.IssuerId == _resolverId && _issuedTickets.TryGetValue(ticket, out _) &&
               now >= ticket.IssuedAtUtc && now < ticket.ExpiresAtUtc;
    }

    /// <summary>
    /// Revalidates the exact, unexpired, resolver-issued ticket against fresh, complete
    /// evidence for its canonical directory and new leaf name. This is a read-only check;
    /// it does not issue a new ticket, reserve a destination, or authorize a write.
    /// </summary>
    internal IncidentExportLocalDestinationEvidence? Revalidate(
        IncidentExportLocalDestinationTicket? ticket,
        out IncidentExportLocalDestinationDenialReason reason)
    {
        reason = IncidentExportLocalDestinationDenialReason.None;
        if (ticket is null || !IsIssuedTicket(ticket))
        {
            reason = IncidentExportLocalDestinationDenialReason.EvidenceIncomplete;
            return null;
        }

        var pathReason = IncidentExportLocalDestinationDenialReason.None;
        var nameReason = IncidentExportLocalDestinationDenialReason.None;
        if (!TryValidateCanonicalDirectoryPath(ticket.CanonicalDirectoryPath, out var canonicalDirectory, out pathReason) ||
            !TryValidateCanonicalFileName(ticket.FileName, out nameReason))
        {
            reason = pathReason != IncidentExportLocalDestinationDenialReason.None ? pathReason : nameReason;
            return null;
        }

        var startedAtUtc = _utcNow();
        IncidentExportLocalDestinationEvidence? evidence;
        try
        {
            evidence = _evidenceSource.ReadEvidence(canonicalDirectory, ticket.FileName);
        }
        catch (UnauthorizedAccessException)
        {
            reason = IncidentExportLocalDestinationDenialReason.EvidenceMissing;
            return null;
        }
        catch (IOException)
        {
            reason = IncidentExportLocalDestinationDenialReason.EvidenceMissing;
            return null;
        }
        catch (NotSupportedException)
        {
            reason = IncidentExportLocalDestinationDenialReason.EvidenceMissing;
            return null;
        }
        catch (System.Security.SecurityException)
        {
            reason = IncidentExportLocalDestinationDenialReason.EvidenceMissing;
            return null;
        }

        var nowUtc = _utcNow();
        if (nowUtc < startedAtUtc || nowUtc - startedAtUtc > MaximumObservationAge || nowUtc >= ticket.ExpiresAtUtc)
        {
            reason = IncidentExportLocalDestinationDenialReason.EvidenceStale;
            return null;
        }

        if (evidence is null || !evidence.Complete)
        {
            reason = IncidentExportLocalDestinationDenialReason.EvidenceIncomplete;
            return null;
        }
        if (!evidence.DirectoryExists || !evidence.IsDirectory || !evidence.DirectoryTrusted)
        {
            reason = IncidentExportLocalDestinationDenialReason.DirectoryNotTrusted;
            return null;
        }
        if (evidence.IsReparsePoint)
        {
            reason = IncidentExportLocalDestinationDenialReason.ReparsePointLeaf;
            return null;
        }
        if (evidence.AncestorReparsePoint)
        {
            reason = IncidentExportLocalDestinationDenialReason.ReparsePointAncestor;
            return null;
        }
        if (!evidence.IsFixedLocalVolume)
        {
            reason = IncidentExportLocalDestinationDenialReason.DirectoryPathNotLocalFixed;
            return null;
        }
        if (evidence.LeafExists)
        {
            reason = IncidentExportLocalDestinationDenialReason.LeafAlreadyExists;
            return null;
        }
        if (!string.Equals(evidence.FinalDirectoryPath, ticket.CanonicalDirectoryPath, StringComparison.Ordinal) ||
            !string.Equals(evidence.RequestedFileName, ticket.FileName, StringComparison.Ordinal))
        {
            reason = IncidentExportLocalDestinationDenialReason.EvidenceChanged;
            return null;
        }
        if (evidence.VolumeSerialNumber != ticket.DirectoryVolumeSerialNumber ||
            evidence.DirectoryFileId != ticket.DirectoryFileId)
        {
            reason = IncidentExportLocalDestinationDenialReason.EvidenceChanged;
            return null;
        }
        if (evidence.ObservedAtUtc < ticket.IssuedAtUtc || evidence.ObservedAtUtc < startedAtUtc ||
            evidence.ObservedAtUtc > nowUtc ||
            nowUtc - evidence.ObservedAtUtc > MaximumObservationAge)
        {
            reason = IncidentExportLocalDestinationDenialReason.EvidenceStale;
            return null;
        }

        return evidence;
    }

    private static IncidentExportLocalDestinationResolution Denied(
        IncidentExportLocalDestinationDenialReason reason) =>
        IncidentExportLocalDestinationResolution.Denied(reason);

    private IncidentExportDestinationIdentity BuildIdentity(
        IncidentExportLocalDestinationEvidence evidence,
        string canonicalDirectory,
        string fileName)
    {
        var binding =
            TokenPrefix + "|" +
            evidence.VolumeSerialNumber.ToString("X8", CultureInfo.InvariantCulture) + "|" +
            evidence.DirectoryFileId.ToString("X16", CultureInfo.InvariantCulture) + "|" +
            canonicalDirectory + "|" +
            fileName + "|" + _resolverId.ToString("N") + "|" + Guid.NewGuid().ToString("N");
        var token = TokenPrefix + Convert.ToHexString(SHA256.HashData(StrictUtf8.GetBytes(binding)));
        if (token.Length > MaxTokenLength)
            throw new InvalidOperationException("The bounded destination token exceeded its limit.");
        return IncidentExportDestinationIdentity.FromOpaqueToken(token);
    }

    private static bool TryValidateCanonicalDirectoryPath(
        string directoryPath,
        out string canonicalPath,
        out IncidentExportLocalDestinationDenialReason reason)
    {
        canonicalPath = string.Empty;
        if (directoryPath.Length > MaxDirectoryPathLength)
        {
            reason = IncidentExportLocalDestinationDenialReason.DirectoryPathTooLong;
            return false;
        }

        foreach (var character in directoryPath)
        {
            if (char.IsControl(character))
            {
                reason = IncidentExportLocalDestinationDenialReason.DirectoryPathNotCanonical;
                return false;
            }
        }

        if (!Path.IsPathFullyQualified(directoryPath))
        {
            reason = IncidentExportLocalDestinationDenialReason.DirectoryPathNotAbsolute;
            return false;
        }

        if (directoryPath.StartsWith('/') || directoryPath.Contains("//", StringComparison.Ordinal))
        {
            reason = IncidentExportLocalDestinationDenialReason.DirectoryPathNotLocalFixed;
            return false;
        }

        var root = Path.GetPathRoot(directoryPath);
        if (root is null || root.Length != 3 || !char.IsAsciiLetterUpper(root[0]) ||
            root[1] != ':' || root[2] != '\\')
        {
            reason = IncidentExportLocalDestinationDenialReason.DirectoryPathNotLocalFixed;
            return false;
        }

        var remainder = directoryPath[3..];
        if (remainder.Length == 0 || remainder[^1] is '\\' or '/')
        {
            reason = IncidentExportLocalDestinationDenialReason.DirectoryPathNotCanonical;
            return false;
        }

        foreach (var segment in remainder.Split('\\', StringSplitOptions.None))
        {
            if (!IsCanonicalPathSegment(segment))
            {
                reason = IncidentExportLocalDestinationDenialReason.DirectoryPathNotCanonical;
                return false;
            }
        }

        string fullPath;
        try { fullPath = Path.GetFullPath(directoryPath); }
        catch (ArgumentException) { reason = IncidentExportLocalDestinationDenialReason.DirectoryPathNotCanonical; return false; }
        catch (NotSupportedException) { reason = IncidentExportLocalDestinationDenialReason.DirectoryPathNotCanonical; return false; }
        catch (PathTooLongException) { reason = IncidentExportLocalDestinationDenialReason.DirectoryPathTooLong; return false; }

        if (!string.Equals(fullPath, directoryPath, StringComparison.Ordinal))
        {
            reason = IncidentExportLocalDestinationDenialReason.DirectoryPathNotCanonical;
            return false;
        }

        canonicalPath = directoryPath;
        reason = IncidentExportLocalDestinationDenialReason.None;
        return true;
    }

    private static bool IsCanonicalPathSegment(string segment)
    {
        if (segment.Length == 0 || segment.Length > 255 || segment.Contains('~') || !IsValidUnicode(segment)) return false;
        if (IsReservedWindowsDeviceName(segment.Split('.')[0].TrimEnd(' ').ToUpperInvariant())) return false;
        if (segment is "." or "..") return false;
        if (segment[^1] is '.' or ' ') return false;
        foreach (var character in segment)
        {
            if (character is ':' or '/' or '\\') return false;
            if (Array.IndexOf(InvalidPathSegmentCharacters, character) >= 0) return false;
        }
        return true;
    }

    private static bool TryValidateCanonicalFileName(
        string fileName,
        out IncidentExportLocalDestinationDenialReason reason)
    {
        if (fileName.Length > MaxFileNameLength)
        {
            reason = IncidentExportLocalDestinationDenialReason.FileNameTooLong;
            return false;
        }

        if (!IsValidUnicode(fileName) || fileName.Contains('~'))
        {
            reason = IncidentExportLocalDestinationDenialReason.FileNameNotCanonical;
            return false;
        }
        if (fileName is "." or "..")
        {
            reason = IncidentExportLocalDestinationDenialReason.FileNameNotCanonical;
            return false;
        }

        foreach (var character in fileName)
        {
            if (char.IsControl(character))
            {
                reason = IncidentExportLocalDestinationDenialReason.FileNameInvalid;
                return false;
            }
            if (Array.IndexOf(InvalidPathSegmentCharacters, character) >= 0)
            {
                reason = IncidentExportLocalDestinationDenialReason.FileNameInvalid;
                return false;
            }
        }

        if (fileName.Contains(':'))
        {
            reason = IncidentExportLocalDestinationDenialReason.FileNameHasAds;
            return false;
        }

        if (fileName.Contains('\\') || fileName.Contains('/'))
        {
            reason = IncidentExportLocalDestinationDenialReason.FileNameInvalid;
            return false;
        }

        if (fileName[^1] is '.' or ' ')
        {
            reason = IncidentExportLocalDestinationDenialReason.FileNameNotCanonical;
            return false;
        }

        if (fileName.Length <= JsonExtension.Length ||
            !fileName.EndsWith(JsonExtension, StringComparison.OrdinalIgnoreCase))
        {
            reason = IncidentExportLocalDestinationDenialReason.FileNameNotJson;
            return false;
        }

        var stem = fileName.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (IsReservedWindowsDeviceName(stem))
        {
            reason = IncidentExportLocalDestinationDenialReason.FileNameReserved;
            return false;
        }

        reason = IncidentExportLocalDestinationDenialReason.None;
        return true;
    }

    private static bool IsValidUnicode(string text)
    {
        try { _ = StrictUtf8.GetByteCount(text); return true; }
        catch (EncoderFallbackException) { return false; }
    }

    private static bool IsReservedWindowsDeviceName(string stem) => stem is
        "CON" or "PRN" or "AUX" or "NUL" or "CLOCK$" or "CONIN$" or "CONOUT$" or
        "COM¹" or "COM²" or "COM³" or "LPT¹" or "LPT²" or "LPT³" or
        "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or
        "COM6" or "COM7" or "COM8" or "COM9" or
        "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or
        "LPT6" or "LPT7" or "LPT8" or "LPT9";
}

internal enum IncidentExportLocalDestinationResolutionStatus
{
    Resolved,
    Denied
}

internal enum IncidentExportLocalDestinationDenialReason
{
    None,
    MissingRequest,
    DirectoryPathTooLong,
    DirectoryPathNotAbsolute,
    DirectoryPathNotLocalFixed,
    DirectoryPathNotCanonical,
    FileNameInvalid,
    FileNameTooLong,
    FileNameReserved,
    FileNameHasAds,
    FileNameNotCanonical,
    FileNameNotJson,
    LifetimeInvalid,
    EvidenceMissing,
    EvidenceIncomplete,
    EvidenceChanged,
    DirectoryMissing,
    DirectoryNotTrusted,
    ReparsePointLeaf,
    ReparsePointAncestor,
    LeafAlreadyExists,
    EvidenceFromFuture,
    EvidenceStale
}

internal sealed class IncidentExportLocalDestinationResolution
{
    private IncidentExportLocalDestinationResolution(
        IncidentExportLocalDestinationResolutionStatus status,
        IncidentExportLocalDestinationDenialReason denialReason,
        IncidentExportLocalDestinationTicket? ticket)
    {
        Status = status;
        DenialReason = denialReason;
        Ticket = ticket;
    }

    internal IncidentExportLocalDestinationResolutionStatus Status { get; }
    internal IncidentExportLocalDestinationDenialReason DenialReason { get; }
    internal IncidentExportLocalDestinationTicket? Ticket { get; }
    internal bool IsResolved => Status == IncidentExportLocalDestinationResolutionStatus.Resolved;

    internal static IncidentExportLocalDestinationResolution Success(IncidentExportLocalDestinationTicket ticket) =>
        new(IncidentExportLocalDestinationResolutionStatus.Resolved,
            IncidentExportLocalDestinationDenialReason.None, ticket);

    internal static IncidentExportLocalDestinationResolution Denied(
        IncidentExportLocalDestinationDenialReason reason) =>
        new(IncidentExportLocalDestinationResolutionStatus.Denied, reason, null);

    public override string ToString() =>
        "IncidentExportLocalDestinationResolution(" + Status + ", " + DenialReason + ")";
}

/// <summary>
/// Immutable, issuer-owned ticket. The canonical path and file name are internal so a future
/// writer can revalidate the exact directory; only the opaque digest identity is usable as a
/// destination reference. The ticket authorizes nothing on its own and is matched by reference.
/// </summary>
internal sealed class IncidentExportLocalDestinationTicket
{
    internal IncidentExportLocalDestinationTicket(
        Guid issuerId,
        string canonicalDirectoryPath,
        string fileName,
        uint directoryVolumeSerialNumber,
        ulong directoryFileId,
        DateTimeOffset observedAtUtc,
        IncidentExportDestinationIdentity destinationIdentity,
        DateTimeOffset issuedAtUtc,
        DateTimeOffset expiresAtUtc)
    {
        IssuerId = issuerId;
        CanonicalDirectoryPath = canonicalDirectoryPath;
        FileName = fileName;
        DirectoryVolumeSerialNumber = directoryVolumeSerialNumber;
        DirectoryFileId = directoryFileId;
        ObservedAtUtc = observedAtUtc;
        DestinationIdentity = destinationIdentity;
        IssuedAtUtc = issuedAtUtc;
        ExpiresAtUtc = expiresAtUtc;
    }

    internal Guid IssuerId { get; }
    internal string CanonicalDirectoryPath { get; }
    internal string FileName { get; }
    internal uint DirectoryVolumeSerialNumber { get; }
    internal ulong DirectoryFileId { get; }
    internal DateTimeOffset ObservedAtUtc { get; }
    internal IncidentExportDestinationIdentity DestinationIdentity { get; }
    internal DateTimeOffset IssuedAtUtc { get; }
    internal DateTimeOffset ExpiresAtUtc { get; }

    public override string ToString() => "IncidentExportLocalDestinationTicket(verified local destination)";
}

/// <summary>
/// Point-in-time, read-only evidence about a selected directory and the requested new leaf file.
/// This is a snapshot of observations, not a reservation or a guarantee that the directory will
/// not change before an eventual exclusive-create writer revalidates it.
/// </summary>
internal sealed record IncidentExportLocalDestinationEvidence
{
    internal IncidentExportLocalDestinationEvidence(
        string finalDirectoryPath,
        string requestedFileName,
        bool directoryExists,
        bool isDirectory,
        bool isReparsePoint,
        bool ancestorReparsePoint,
        bool isFixedLocalVolume,
        bool directoryTrusted,
        bool leafExists,
        uint volumeSerialNumber,
        ulong directoryFileId,
        DateTimeOffset observedAtUtc,
        bool complete)
    {
        FinalDirectoryPath = finalDirectoryPath;
        RequestedFileName = requestedFileName;
        DirectoryExists = directoryExists;
        IsDirectory = isDirectory;
        IsReparsePoint = isReparsePoint;
        AncestorReparsePoint = ancestorReparsePoint;
        IsFixedLocalVolume = isFixedLocalVolume;
        DirectoryTrusted = directoryTrusted;
        LeafExists = leafExists;
        VolumeSerialNumber = volumeSerialNumber;
        DirectoryFileId = directoryFileId;
        ObservedAtUtc = observedAtUtc;
        Complete = complete;
    }

    internal string FinalDirectoryPath { get; init; }
    internal string RequestedFileName { get; init; }
    internal bool DirectoryExists { get; init; }
    internal bool IsDirectory { get; init; }
    internal bool IsReparsePoint { get; init; }
    internal bool AncestorReparsePoint { get; init; }
    internal bool IsFixedLocalVolume { get; init; }
    internal bool DirectoryTrusted { get; init; }
    internal bool LeafExists { get; init; }
    internal uint VolumeSerialNumber { get; init; }
    internal ulong DirectoryFileId { get; init; }
    internal DateTimeOffset ObservedAtUtc { get; init; }
    internal bool Complete { get; init; }

    public override string ToString() => "IncidentExportLocalDestinationEvidence(read-only observation)";
}

internal interface IIncidentExportLocalDestinationEvidenceSource
{
    IncidentExportLocalDestinationEvidence? ReadEvidence(string canonicalDirectoryPath, string fileName);
}

/// <summary>
/// Read-only Windows evidence source. It opens the selected directory for metadata only, reads
/// its stable identity and trust boundary, and confirms the requested leaf is absent. It performs
/// no writes. These observations remain point-in-time and are not race-proof.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsIncidentExportLocalDestinationEvidenceSource
    : IIncidentExportLocalDestinationEvidenceSource
{
    private const uint FileReadAttributes = 0x80;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x80;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;

    private static readonly FileSystemRights WriteRights =
        FileSystemRights.WriteData | FileSystemRights.AppendData |
        FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories |
        FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes |
        FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
    private static readonly SecurityIdentifier LocalSystemSid =
        new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdministratorsSid =
        new(WellKnownSidType.BuiltinAdministratorsSid, null);

    public IncidentExportLocalDestinationEvidence? ReadEvidence(string canonicalDirectoryPath, string fileName)
    {
        if (canonicalDirectoryPath is null || fileName is null || !OperatingSystem.IsWindows()) return null;

        var observedAtUtc = DateTimeOffset.UtcNow;
        IncidentExportLocalDestinationEvidence Observation(
            string finalPath, bool exists = true, bool directory = true,
            bool reparse = false, bool ancestorReparse = false, bool local = false,
            bool trusted = false, bool leafExists = false, uint volume = 0,
            ulong fileId = 0, bool complete = true) =>
            new(finalPath, fileName, exists, directory, reparse, ancestorReparse, local,
                trusted, leafExists, volume, fileId, observedAtUtc, complete);

        if (!IsFixedLocalVolume(canonicalDirectoryPath))
            return Observation(canonicalDirectoryPath);
        if (HasReparseAncestor(canonicalDirectoryPath))
            return Observation(canonicalDirectoryPath, ancestorReparse: true);
        if (!Directory.Exists(canonicalDirectoryPath))
            return Observation(canonicalDirectoryPath, exists: false);

        // Hold the metadata handle throughout the observations, without delete-sharing.
        // This is NOT a guarantee that every ancestor or the leaf stays unchanged.
        using var handle = OpenMetadata(canonicalDirectoryPath, FileShare.ReadWrite);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var initial))
            return Observation(canonicalDirectoryPath, complete: false);
        if ((initial.FileAttributes & (uint)FileAttributes.Directory) == 0)
            return Observation(canonicalDirectoryPath, directory: false);
        if ((initial.FileAttributes & (uint)FileAttributes.ReparsePoint) != 0)
            return Observation(canonicalDirectoryPath, reparse: true);
        if (!TryReadFinalPath(handle, out var finalPath) ||
            !string.Equals(finalPath, canonicalDirectoryPath, StringComparison.Ordinal))
            return Observation(finalPath, local: true, trusted: true);
        if (!GetFileInformationByHandleEx(handle, FileCaseSensitiveInfo, out var caseFlags, sizeof(uint)) ||
            caseFlags != 0)
            return Observation(finalPath, local: true, complete: false);

        var trusted = IsTrustedDirectory(new DirectoryInfo(canonicalDirectoryPath));
        if (!trusted)
            return Observation(finalPath, local: true);

        // A metadata-only OPEN_EXISTING succeeds for files, directories and reparse
        // leaves (including dangling symlinks). Only ERROR_FILE_NOT_FOUND proves
        // an absent leaf; access denied, sharing violations and ambiguous errors
        // are not equivalent to absence.
        using var leaf = OpenMetadata(Path.Combine(canonicalDirectoryPath, fileName),
            FileShare.ReadWrite | FileShare.Delete);
        var leafError = Marshal.GetLastPInvokeError();
        if (!leaf.IsInvalid)
            return Observation(finalPath, local: true, trusted: true, leafExists: true);
        if (leafError != ErrorFileNotFound)
            return Observation(finalPath, local: true, complete: false);

        using var reopened = OpenMetadata(canonicalDirectoryPath, FileShare.ReadWrite);
        if (reopened.IsInvalid || !GetFileInformationByHandle(reopened, out var actual) ||
            initial.VolumeSerialNumber != actual.VolumeSerialNumber || FileId(initial) != FileId(actual) ||
            initial.FileAttributes != actual.FileAttributes ||
            !TryReadFinalPath(reopened, out var finalAgain) ||
            !string.Equals(finalPath, finalAgain, StringComparison.Ordinal) ||
            HasReparseAncestor(canonicalDirectoryPath) || !IsFixedLocalVolume(canonicalDirectoryPath))
            return Observation(finalPath, local: true, complete: false);

        return Observation(finalPath, local: true, trusted: true,
            volume: actual.VolumeSerialNumber, fileId: FileId(actual));
    }

    private const int ErrorFileNotFound = 2;
    private const int FileCaseSensitiveInfo = 23;
    private static SafeFileHandle OpenMetadata(string path, FileShare share) =>
        OpenDirectoryMetadata(path, FileReadAttributes, (uint)share, IntPtr.Zero,
            OpenExisting, FileAttributeNormal | FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);

    private static ulong FileId(ByHandleFileInformation info) =>
        ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;

    private static bool TryReadFinalPath(SafeFileHandle handle, out string path)
    {
        // FILE_NAME_NORMALIZED | VOLUME_NAME_DOS. Reject aliases rather than
        // manufacturing requested-path evidence from the original argument.
        var buffer = new StringBuilder(1024);
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        path = string.Empty;
        if (length == 0 || length >= buffer.Capacity) return false;
        var nativePath = buffer.ToString();
        if (!nativePath.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            nativePath.Length < 7 || nativePath[5] != ':' || nativePath[6] != '\\') return false;
        path = nativePath[4..];
        return true;
    }

    private static bool HasReparseAncestor(string directoryPath)
    {
        var parent = Path.GetDirectoryName(directoryPath);
        if (parent is null) return true;
        var root = Path.GetPathRoot(parent);
        if (root is null || root.Length != 3) return true;
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return true;

        var current = root;
        foreach (var segment in parent[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            var attributes = File.GetAttributes(current);
            if ((attributes & FileAttributes.Directory) == 0 ||
                (attributes & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsFixedLocalVolume(string directoryPath)
    {
        var root = Path.GetPathRoot(directoryPath);
        if (root is null || root.Length != 3) return false;
        try
        {
            var drive = new DriveInfo(root);
            // The BY_HANDLE_FILE_INFORMATION 64-bit index is authoritative for
            // NTFS. ReFS and arbitrary alternative filesystems are not accepted.
            if (drive.DriveType != DriveType.Fixed ||
                !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)) return false;
            var target = new StringBuilder(1024);
            var count = QueryDosDevice(root[..2], target, target.Capacity);
            // SUBST, network redirectors and DOS-device aliases are excluded.
            var mapping = target.ToString();
            const string prefix = @"\Device\HarddiskVolume";
            return count > 0 && mapping.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                   mapping.Length > prefix.Length &&
                   mapping[prefix.Length..].All(char.IsAsciiDigit);
        }
        catch (ArgumentException) { return false; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool IsTrustedDirectory(DirectoryInfo info)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User is null) return false;
        var security = info.GetAccessControl();
        if (!identity.User.Equals(security.GetOwner(typeof(SecurityIdentifier)))) return false;
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if ((descriptor.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0 ||
            descriptor.DiscretionaryAcl is null) return false;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(
                     includeExplicit: true, includeInherited: true, targetType: typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Deny) continue;
            if (IsTrustedWritePrincipal(rule.IdentityReference, identity)) continue;
            if ((rule.FileSystemRights & WriteRights) != 0 ||
                ((uint)rule.FileSystemRights & 0x50000000u) != 0) return false;
        }
        return true;
    }

    private static bool IsTrustedWritePrincipal(IdentityReference principal, WindowsIdentity identity) =>
        identity.User!.Equals(principal) ||
        LocalSystemSid.Equals(principal) ||
        AdministratorsSid.Equals(principal);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenDirectoryMetadata(
        string path, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle file, out ByHandleFileInformation information);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint pathLength, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string deviceName, StringBuilder targetPath, int capacity);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out uint information, int size);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public ulong CreationTime;
        public ulong LastAccessTime;
        public ulong LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
}
