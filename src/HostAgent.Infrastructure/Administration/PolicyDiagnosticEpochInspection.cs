using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using HostAgent.Infrastructure.Security;

namespace HostAgent.Infrastructure.Administration;

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<PolicyDiagnosticEpochStatus>))]
public enum PolicyDiagnosticEpochStatus
{
    InvalidRequest, IdentityUnverified, CaptureUnverified, ContentRejected, Interrupted, StableRecordedCommitmentOnly
}

// Observation only: this never confers authority or substitutes for independently documented quiescence.
public sealed record PolicyDiagnosticEpochResult(PolicyDiagnosticEpochStatus Status,
    int? Format = null, int? RecordCount = null, ulong? Generation = null)
{
    public bool RequiresIndependentQuiescenceEvidence => true;
}

public static partial class PolicyDiagnosticInspection
{
    public static PolicyDiagnosticEpochResult InspectRecordedEpoch(string productCode, string serviceSha256,
        string helperSha256, bool operatorQuiescenceDeclared, CancellationToken cancellationToken = default)
    {
        if (!TryExpectedIdentity(productCode, serviceSha256, helperSha256, out var expected) ||
            !operatorQuiescenceDeclared || !OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            return new(PolicyDiagnosticEpochStatus.InvalidRequest);
        if (cancellationToken.IsCancellationRequested) return new(PolicyDiagnosticEpochStatus.Interrupted);
        try
        {
            using var user = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
                return new(PolicyDiagnosticEpochStatus.InvalidRequest);
            var serviceSid = (SecurityIdentifier)new NTAccount("NT SERVICE", "HostAgent")
                .Translate(typeof(SecurityIdentifier));
            var elapsed = Stopwatch.StartNew();
            // Fixed local synchronous reads. A budget/cancellation refuses late evidence; it does not
            // pretend to abort a synchronous native call or establish quiescence.
            return VerifyAndCaptureRecordedEpoch(expected!, operatorQuiescenceDeclared, VerifyInstalledIdentity,
                () => WindowsPolicyDiagnosticHandleCapture.TryCapture(serviceSid),
                () => cancellationToken.IsCancellationRequested || elapsed.Elapsed > TimeSpan.FromSeconds(10));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception or
            IdentityNotMappedException or InvalidOperationException or ArgumentException or
            System.Security.SecurityException or NotSupportedException)
        { return new(PolicyDiagnosticEpochStatus.IdentityUnverified); }
    }

    internal static PolicyDiagnosticEpochResult VerifyAndCaptureRecordedEpoch(InstallerBinaryIdentity expected,
        bool operatorQuiescenceDeclared, Func<InstallerBinaryIdentity, bool> verifyInstalledIdentity,
        Func<PolicyDiagnosticHandleCapture?> capture, Func<bool> interrupted)
    {
        if (!operatorQuiescenceDeclared || !PolicyGenerationJournalV2PreflightCodec.ValidIdentity(expected))
            return new(PolicyDiagnosticEpochStatus.InvalidRequest);
        try
        {
            if (interrupted()) return new(PolicyDiagnosticEpochStatus.Interrupted);
            if (!verifyInstalledIdentity(expected)) return new(PolicyDiagnosticEpochStatus.IdentityUnverified);
            if (interrupted()) return new(PolicyDiagnosticEpochStatus.Interrupted);
            var first = capture();
            if (interrupted()) return new(PolicyDiagnosticEpochStatus.Interrupted);
            if (first is null) return new(PolicyDiagnosticEpochStatus.CaptureUnverified);
            var second = capture();
            if (interrupted()) return new(PolicyDiagnosticEpochStatus.Interrupted);
            if (second is null) return new(PolicyDiagnosticEpochStatus.CaptureUnverified);
            if (!verifyInstalledIdentity(expected)) return new(PolicyDiagnosticEpochStatus.IdentityUnverified);
            if (interrupted()) return new(PolicyDiagnosticEpochStatus.Interrupted);
            if (!PolicyDiagnosticStableCaptureValidator.CapturesMatch(first, second))
                return new(PolicyDiagnosticEpochStatus.CaptureUnverified);
            if (InstalledPolicyIdentityFile.ParseCaptured(first.Content.Identity.ToArray()) != expected)
                return new(PolicyDiagnosticEpochStatus.ContentRejected);
            var frames = SplitFrames(first.Content.Journal.AsSpan());
            var observation = PolicyGenerationEpochObservationDecoder.Decode(frames);
            var pair = RecordedPolicyPairEvidenceVerifier.Verify(observation, expected,
                first.Content.Service.ToArray(), first.Content.Helper.ToArray());
            if (interrupted()) return new(PolicyDiagnosticEpochStatus.Interrupted);
            if (observation.RecordedCommit is not { } recorded ||
                pair.State != RecordedPolicyPairEvidenceState.SubmittedPairMatchesRecordedCommitment)
                return new(PolicyDiagnosticEpochStatus.ContentRejected);
            return new(PolicyDiagnosticEpochStatus.StableRecordedCommitmentOnly,
                Format: observation.FormatVersion, RecordCount: frames.Count, Generation: recorded.Generation);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception or
            ArgumentException or InvalidOperationException or System.Security.SecurityException or NotSupportedException or OverflowException)
        { return new(PolicyDiagnosticEpochStatus.ContentRejected); }
    }

    // Strict same framing as V2's existing immutable format; no legacy decoder relaxation.
    private static IReadOnlyList<byte[]> SplitFrames(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || bytes.Length > PolicyGenerationJournalV2Codec.MaximumJournalBytes)
            throw new InvalidDataException("policy_epoch_observation_invalid");
        var frames = new List<byte[]>();
        const int overhead = sizeof(uint) + PolicyGenerationJournalV2Codec.ChecksumLength;
        while (!bytes.IsEmpty)
        {
            if (bytes.Length <= overhead) throw new InvalidDataException("policy_epoch_observation_invalid");
            var bodyLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            if (bodyLength == 0 || bodyLength > (uint)(bytes.Length - overhead))
                throw new InvalidDataException("policy_epoch_observation_invalid");
            var frameLength = overhead + checked((int)bodyLength);
            frames.Add(bytes[..frameLength].ToArray());
            bytes = bytes[frameLength..];
        }
        return frames.AsReadOnly();
    }
}
