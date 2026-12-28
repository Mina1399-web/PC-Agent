using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace HostAgent.IncidentReportCenter;

public sealed class IncidentExportConsentCoordinator
{
    public const int MaxDestinationIdentityLength = 256;
    public const int MaxPayloadBytes = 64 * 1024;
    public static TimeSpan MinimumPendingLifetime => TimeSpan.FromSeconds(1);
    public static TimeSpan MaximumPendingLifetime => TimeSpan.FromMinutes(10);
    public static TimeSpan DefaultPendingLifetime => TimeSpan.FromMinutes(2);

    private static readonly ConditionalWeakTable<IncidentExportApprovedPayload, object> IssuedPayloads = new();
    internal static bool IsIssuedPayload(IncidentExportApprovedPayload payload) => IssuedPayloads.TryGetValue(payload, out _);
    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Guid _coordinatorId = Guid.NewGuid();
    private PendingPreparation? _pending;

    public IncidentExportConsentCoordinator(Func<DateTimeOffset>? utcNow = null)
    {
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
    }

    public IncidentExportPreparation Prepare(
        IncidentReportSource source,
        ReportLanguage language,
        IncidentExportDestinationIdentity destinationIdentity,
        TimeSpan? pendingLifetime = null)
    {
        lock (_gate)
        {
            _pending = null;
            if (source is null) throw new ArgumentNullException(nameof(source));
            if (destinationIdentity is null) throw new ArgumentNullException(nameof(destinationIdentity));
            var lifetime = pendingLifetime ?? DefaultPendingLifetime;
            if (lifetime < MinimumPendingLifetime || lifetime > MaximumPendingLifetime)
                throw new ArgumentOutOfRangeException(nameof(pendingLifetime));
            if (source.Evidence is null)
                throw new ArgumentException("The evidence list is required.", nameof(source));
            var nowUtc = UtcNow();
            var expiry = nowUtc.Add(lifetime);
            // Match the existing canonical preview evidence limit before allocation.
            if (source.Evidence.Count > 24) throw new ArgumentException("The evidence count exceeds the preview limit.", nameof(source));
            var snapshot = source with { Evidence = source.Evidence.Take(25).ToArray() };
            var preview = IncidentReportPreviewBuilder.Build(snapshot, language, nowUtc);
            var bytes = Encoding.UTF8.GetBytes(preview.JsonPreview);
            if (bytes.Length > MaxPayloadBytes)
                throw new ArgumentException("The canonical payload exceeds the in-memory limit.", nameof(source));
            var preparation = new IncidentExportPreparation(
                _coordinatorId, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
                ImmutableArray.CreateRange(SHA256.HashData(bytes)), destinationIdentity.Digest,
                new IncidentExportDisplay(preview), nowUtc, expiry);
            _pending = new PendingPreparation(preparation, ImmutableArray.CreateRange(bytes));
            return preparation;
        }
    }

    public IncidentExportConsentGrant GrantConsent(
        IncidentExportPreparation preparation,
        IncidentExportDestinationIdentity destinationIdentity)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        ArgumentNullException.ThrowIfNull(destinationIdentity);
        lock (_gate)
        {
            var nowUtc = UtcNow();
            var pending = GetCurrentOrThrow(preparation, nowUtc);
            if (!FixedEquals(pending.Preparation.DestinationDigest, destinationIdentity.Digest))
                throw new ArgumentException("The destination identity does not match.", nameof(destinationIdentity));
            var nonce = ImmutableArray.CreateRange(RandomNumberGenerator.GetBytes(32));
            pending.ConsentNonce = nonce;
            return new IncidentExportConsentGrant(
                _coordinatorId, pending.Preparation.PreparationId,
                pending.Preparation.PayloadDigest, pending.Preparation.DestinationDigest,
                nonce, nowUtc, pending.Preparation.ExpiresAtUtc);
        }
    }

    public IncidentExportConfirmationResult Confirm(
        IncidentExportPreparation? preparation,
        IncidentExportConsentGrant? consent,
        IncidentExportDestinationIdentity? destinationIdentity)
    {
        if (preparation is null || destinationIdentity is null)
            return IncidentExportConfirmationResult.Denied(IncidentExportDenialReason.MalformedRequest);
        if (consent is null)
            return IncidentExportConfirmationResult.Denied(IncidentExportDenialReason.ConsentRequired);
        lock (_gate)
        {
            var pending = _pending;
            if (pending is null)
                return IncidentExportConfirmationResult.NotReady(IncidentExportDenialReason.NoPendingPreparation);
            if (preparation.CoordinatorId != _coordinatorId)
                return IncidentExportConfirmationResult.Denied(IncidentExportDenialReason.ForeignPreparation);
            if (preparation.PreparationId != pending.Preparation.PreparationId)
                return IncidentExportConfirmationResult.Denied(IncidentExportDenialReason.ReplacedPreparation);
            if (!FixedEquals(preparation.PayloadDigest, pending.Preparation.PayloadDigest))
                return IncidentExportConfirmationResult.Denied(IncidentExportDenialReason.PayloadDigestMismatch);
            if (!ReferenceEquals(preparation, pending.Preparation))
                return IncidentExportConfirmationResult.Denied(IncidentExportDenialReason.MalformedRequest);
            var nowUtc = UtcNow();
            if (nowUtc < pending.Preparation.PreparedAtUtc || nowUtc >= pending.Preparation.ExpiresAtUtc)
            {
                _pending = null;
                return IncidentExportConfirmationResult.Denied(IncidentExportDenialReason.PreparationExpired);
            }
            var expectedNonce = pending.ConsentNonce;
            pending.ConsentNonce = default;
            if (consent.CoordinatorId != _coordinatorId)
                return IncidentExportConfirmationResult.Denied(IncidentExportDenialReason.ForeignConsent);
            if (consent.PreparationId != pending.Preparation.PreparationId
                || !FixedEquals(consent.Nonce, expectedNonce))
                return IncidentExportConfirmationResult.Denied(IncidentExportDenialReason.ConsentMismatch);
            if (nowUtc < consent.GrantedAtUtc || consent.ExpiresAtUtc != pending.Preparation.ExpiresAtUtc)
                return IncidentExportConfirmationResult.Denied(IncidentExportDenialReason.ConsentMismatch);
            if (!FixedEquals(consent.PayloadDigest, pending.Preparation.PayloadDigest))
                return IncidentExportConfirmationResult.Denied(IncidentExportDenialReason.PayloadDigestMismatch);
            if (!FixedEquals(consent.DestinationDigest, pending.Preparation.DestinationDigest)
                || !FixedEquals(destinationIdentity.Digest, pending.Preparation.DestinationDigest))
                return IncidentExportConfirmationResult.Denied(IncidentExportDenialReason.DestinationMismatch);
            _pending = null;
            var approved = new IncidentExportApprovedPayload(pending.Preparation, pending.PayloadBytes, nowUtc);
            IssuedPayloads.Add(approved, new object());
            return IncidentExportConfirmationResult.Approved(approved);
        }
    }

    public bool CancelPending()
    {
        lock (_gate)
        {
            var hadPending = _pending is not null;
            _pending = null;
            return hadPending;
        }
    }

    private PendingPreparation GetCurrentOrThrow(IncidentExportPreparation preparation, DateTimeOffset nowUtc)
    {
        if (preparation.CoordinatorId != _coordinatorId)
            throw new ArgumentException("The preparation belongs to another coordinator.", nameof(preparation));
        var pending = _pending;
        if (pending is null || pending.Preparation.PreparationId != preparation.PreparationId
            || !FixedEquals(pending.Preparation.PayloadDigest, preparation.PayloadDigest)
            || !ReferenceEquals(preparation, pending.Preparation))
            throw new InvalidOperationException("The preparation is no longer current.");
        if (nowUtc < pending.Preparation.PreparedAtUtc || nowUtc >= pending.Preparation.ExpiresAtUtc)
        {
            _pending = null;
            throw new InvalidOperationException("The preparation has expired.");
        }
        return pending;
    }

    private DateTimeOffset UtcNow() => _utcNow().ToUniversalTime();
    private static bool FixedEquals(ImmutableArray<byte> left, ImmutableArray<byte> right)
        => !left.IsDefault && !right.IsDefault && left.Length == right.Length
            && CryptographicOperations.FixedTimeEquals(left.AsSpan(), right.AsSpan());

    private sealed class PendingPreparation(IncidentExportPreparation preparation, ImmutableArray<byte> payloadBytes)
    {
        public IncidentExportPreparation Preparation { get; } = preparation;
        public ImmutableArray<byte> PayloadBytes { get; } = payloadBytes;
        public ImmutableArray<byte> ConsentNonce { get; set; }
    }
}
public sealed class IncidentExportDestinationIdentity
{
    private IncidentExportDestinationIdentity(ImmutableArray<byte> digest) => Digest = digest;
    internal ImmutableArray<byte> Digest { get; }

    public static IncidentExportDestinationIdentity FromOpaqueToken(string token)
    {
        if (token is null) throw new ArgumentNullException(nameof(token));
        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("The destination identity token is required.", nameof(token));
        if (token.Length > IncidentExportConsentCoordinator.MaxDestinationIdentityLength)
            throw new ArgumentException("The destination identity token exceeds the limit.", nameof(token));
        foreach (var character in token)
            if (char.IsControl(character))
                throw new ArgumentException("The destination identity token contains a control character.", nameof(token));
        return new IncidentExportDestinationIdentity(
            ImmutableArray.CreateRange(SHA256.HashData(new UTF8Encoding(false, true).GetBytes(token))));
    }
}

public sealed class IncidentExportPreparation
{
    internal IncidentExportPreparation(
        Guid coordinatorId, string preparationId, ImmutableArray<byte> payloadDigest,
        ImmutableArray<byte> destinationDigest, IncidentExportDisplay display,
        DateTimeOffset preparedAtUtc, DateTimeOffset expiresAtUtc)
    {
        CoordinatorId = coordinatorId;
        PreparationId = preparationId;
        PayloadDigest = payloadDigest;
        DestinationDigest = destinationDigest;
        PayloadSha256 = Convert.ToHexString(payloadDigest.AsSpan());
        Display = display;
        PreparedAtUtc = preparedAtUtc;
        ExpiresAtUtc = expiresAtUtc;
    }

    internal Guid CoordinatorId { get; }
    internal ImmutableArray<byte> PayloadDigest { get; }
    internal ImmutableArray<byte> DestinationDigest { get; }
    public string PreparationId { get; }
    public string PayloadSha256 { get; }
    public IncidentExportDisplay Display { get; }
    public DateTimeOffset PreparedAtUtc { get; }
    public DateTimeOffset ExpiresAtUtc { get; }
}

public sealed class IncidentExportDisplay
{
    internal IncidentExportDisplay(IncidentReportPreview preview)
    {
        FormatVersion = preview.FormatVersion;
        JsonPreview = preview.JsonPreview;
        Summary = preview.Summary;
        IncludedFields = ImmutableArray.CreateRange(preview.IncludedFields);
        ExcludedFields = ImmutableArray.CreateRange(preview.ExcludedFields);
        DestinationDisplay = preview.DestinationDisplay;
        ConfirmationRequired = preview.ConfirmationRequired;
        Language = preview.Language;
    }

    public string FormatVersion { get; }
    public string JsonPreview { get; }
    public IncidentReportSummary Summary { get; }
    public ImmutableArray<IncidentReportField> IncludedFields { get; }
    public ImmutableArray<IncidentReportOmission> ExcludedFields { get; }
    public string DestinationDisplay { get; }
    public bool ConfirmationRequired { get; }
    public ReportLanguage Language { get; }
}

public sealed class IncidentExportConsentGrant
{
    internal IncidentExportConsentGrant(
        Guid coordinatorId, string preparationId, ImmutableArray<byte> payloadDigest,
        ImmutableArray<byte> destinationDigest, ImmutableArray<byte> nonce,
        DateTimeOffset grantedAtUtc, DateTimeOffset expiresAtUtc)
    {
        CoordinatorId = coordinatorId;
        PreparationId = preparationId;
        PayloadDigest = payloadDigest;
        DestinationDigest = destinationDigest;
        Nonce = nonce;
        PayloadSha256 = Convert.ToHexString(payloadDigest.AsSpan());
        GrantedAtUtc = grantedAtUtc;
        ExpiresAtUtc = expiresAtUtc;
    }

    internal Guid CoordinatorId { get; }
    internal ImmutableArray<byte> PayloadDigest { get; }
    internal ImmutableArray<byte> DestinationDigest { get; }
    internal ImmutableArray<byte> Nonce { get; }
    public string PreparationId { get; }
    public string PayloadSha256 { get; }
    public DateTimeOffset GrantedAtUtc { get; }
    public DateTimeOffset ExpiresAtUtc { get; }
}

public sealed class IncidentExportApprovedPayload
{
    internal IncidentExportApprovedPayload(
        IncidentExportPreparation preparation, ImmutableArray<byte> utf8Bytes, DateTimeOffset approvedAtUtc)
    {
        PreparationId = preparation.PreparationId;
        PayloadSha256 = preparation.PayloadSha256;
        PayloadDigest = preparation.PayloadDigest;
        DestinationDigest = preparation.DestinationDigest;
        Display = preparation.Display;
        PreparedAtUtc = preparation.PreparedAtUtc;
        ExpiresAtUtc = preparation.ExpiresAtUtc;
        ApprovedAtUtc = approvedAtUtc;
        Utf8Bytes = utf8Bytes;
    }

    public string PreparationId { get; }
    public string PayloadSha256 { get; }
    internal ImmutableArray<byte> PayloadDigest { get; }
    internal ImmutableArray<byte> DestinationDigest { get; }
    public IncidentExportDisplay Display { get; }
    public ImmutableArray<byte> Utf8Bytes { get; }
    public DateTimeOffset PreparedAtUtc { get; }
    public DateTimeOffset ExpiresAtUtc { get; }
    public DateTimeOffset ApprovedAtUtc { get; }
}

public enum IncidentExportConfirmationStatus { Approved, Denied, NotReady }

public enum IncidentExportDenialReason
{
    None, NoPendingPreparation, ForeignPreparation, ReplacedPreparation,
    PayloadDigestMismatch, PreparationExpired, ConsentRequired, ForeignConsent,
    ConsentMismatch, DestinationMismatch, MalformedRequest
}

public sealed class IncidentExportConfirmationResult
{
    private IncidentExportConfirmationResult(
        IncidentExportConfirmationStatus status, IncidentExportDenialReason denialReason,
        IncidentExportApprovedPayload? payload)
    {
        Status = status;
        DenialReason = denialReason;
        Payload = payload;
    }

    public IncidentExportConfirmationStatus Status { get; }
    public IncidentExportDenialReason DenialReason { get; }
    public IncidentExportApprovedPayload? Payload { get; }

    internal static IncidentExportConfirmationResult Approved(IncidentExportApprovedPayload payload)
        => new(IncidentExportConfirmationStatus.Approved, IncidentExportDenialReason.None, payload);
    internal static IncidentExportConfirmationResult Denied(IncidentExportDenialReason reason)
        => new(IncidentExportConfirmationStatus.Denied, reason, null);
    internal static IncidentExportConfirmationResult NotReady(IncidentExportDenialReason reason)
        => new(IncidentExportConfirmationStatus.NotReady, reason, null);
}