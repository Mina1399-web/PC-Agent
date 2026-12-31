using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace HostAgent.Infrastructure.Administration;

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<PolicyDiagnosticInspectionStatus>))]
public enum PolicyDiagnosticInspectionStatus
{
    InvalidRequest, IdentityUnverified, CaptureUnverified, ContentRejected, StableFreshContentOnly, StableActiveContentOnly, StableUpgradedContentOnly
}

// This output never claims runtime acceptance or authority. The external operator must
// establish and document quiescence independently; the command only observes stability.
public sealed record PolicyDiagnosticInspectionResult(
    PolicyDiagnosticInspectionStatus Status, bool RequiresIndependentQuiescenceEvidence = true,
    int? Format = null, int? RecordCount = null, ulong? Generation = null,
    string? ServiceSha256 = null, string? HelperSha256 = null,
    string? IdentitySha256 = null, string? JournalSha256 = null,
    PolicyDiagnosticProjectionEvidence? ProjectionEvidence = null,
    PolicyDiagnosticAclEvidence? AclEvidence = null);

/// <summary>Validated descriptors for only the six fixed protected policy objects.
/// No raw ACL, principal or path is emitted. Compare the digest fields between
/// independently quiescent successful inspections.</summary>
public sealed record PolicyDiagnosticAclEvidence(
    bool AclValidated, string ServiceDirectorySha256, string HelperDirectorySha256,
    string ServiceSha256, string HelperSha256, string IdentitySha256, string JournalSha256);

public static partial class PolicyDiagnosticInspection
{
    private const string ProductUpgradeCode = "{E839C131-FD8D-45AA-927E-A2364BD39AE2}";
    private const uint Success = 0, NoMoreItems = 259, MachineContext = 4;

    public static PolicyDiagnosticInspectionResult InspectFresh(
        string productCode, string serviceSha256, string helperSha256, bool operatorQuiescenceDeclared) =>
        Inspect(productCode, serviceSha256, helperSha256, operatorQuiescenceDeclared, null);

    public static PolicyDiagnosticInspectionResult InspectActive(
        string productCode, string serviceSha256, string helperSha256, ulong expectedGeneration,
        bool operatorQuiescenceDeclared) =>
        Inspect(productCode, serviceSha256, helperSha256, operatorQuiescenceDeclared, expectedGeneration);

    public static PolicyDiagnosticInspectionResult InspectUpgraded(
        string productCode, string serviceSha256, string helperSha256,
        string priorProductCode, string priorServiceSha256, string priorHelperSha256,
        bool operatorQuiescenceDeclared)
    {
        if (!TryExpectedIdentity(priorProductCode, priorServiceSha256, priorHelperSha256, out var prior) || prior is null)
            return new(PolicyDiagnosticInspectionStatus.InvalidRequest);
        return Inspect(productCode, serviceSha256, helperSha256, operatorQuiescenceDeclared,
            expectedActiveGeneration: null, expectedPriorIdentity: prior);
    }

    private static PolicyDiagnosticInspectionResult Inspect(
        string productCode, string serviceSha256, string helperSha256, bool operatorQuiescenceDeclared,
        ulong? expectedActiveGeneration, InstallerBinaryIdentity? expectedPriorIdentity = null)
    {
        if (!TryExpectedIdentity(productCode, serviceSha256, helperSha256, out var expected) ||
            !operatorQuiescenceDeclared || expectedActiveGeneration is < 2 ||
            (expectedPriorIdentity is not null && expectedPriorIdentity.ProductCode == expected!.ProductCode) ||
            !OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            return new(PolicyDiagnosticInspectionStatus.InvalidRequest);

        try
        {
            using var user = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
                return new(PolicyDiagnosticInspectionStatus.InvalidRequest);
            var serviceSid = (SecurityIdentifier)new NTAccount("NT SERVICE", "HostAgent")
                .Translate(typeof(SecurityIdentifier));
            return VerifyAndCapture(expected!, operatorQuiescenceDeclared,
                VerifyInstalledIdentity, () => WindowsPolicyDiagnosticHandleCapture.TryCapture(serviceSid),
                expectedActiveGeneration, expectedPriorIdentity);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            Win32Exception or IdentityNotMappedException or InvalidOperationException or ArgumentException or
            System.Security.SecurityException or NotSupportedException)
        { return new(PolicyDiagnosticInspectionStatus.IdentityUnverified); }
    }

    internal static bool TryExpectedIdentity(string productCode, string serviceSha256, string helperSha256,
        out InstallerBinaryIdentity? expected)
    {
        expected = null;
        if (!Guid.TryParseExact(productCode, "D", out var product) || product == Guid.Empty ||
            serviceSha256 is not { Length: 64 } || helperSha256 is not { Length: 64 } ||
            !PolicyGenerationJournalV2Validator.IsSha256(serviceSha256.ToUpperInvariant()) ||
            !PolicyGenerationJournalV2Validator.IsSha256(helperSha256.ToUpperInvariant()))
            return false;
        var identity = new InstallerBinaryIdentity(product, serviceSha256.ToUpperInvariant(), helperSha256.ToUpperInvariant());
        if (!PolicyGenerationJournalV2PreflightCodec.ValidIdentity(identity)) return false;
        expected = identity;
        return true;
    }

    // Testable orchestration; no implicit permission to read. A false external
    // declaration blocks entry, a true declaration is not by itself proof of quiescence.
    internal static PolicyDiagnosticInspectionResult VerifyAndCapture(
        InstallerBinaryIdentity expected, bool operatorQuiescenceDeclared,
        Func<InstallerBinaryIdentity, bool> verifyInstalledIdentity,
        Func<PolicyDiagnosticHandleCapture?> capture, ulong? expectedActiveGeneration = null,
        InstallerBinaryIdentity? expectedPriorIdentity = null)
    {
        if (!operatorQuiescenceDeclared || expectedActiveGeneration is < 2 ||
            !PolicyGenerationJournalV2PreflightCodec.ValidIdentity(expected) ||
            (expectedPriorIdentity is not null && (expectedActiveGeneration is not null ||
                !PolicyGenerationJournalV2PreflightCodec.ValidIdentity(expectedPriorIdentity) ||
                expectedPriorIdentity.ProductCode == expected.ProductCode)))
            return new(PolicyDiagnosticInspectionStatus.InvalidRequest);
        try
        {
            if (!verifyInstalledIdentity(expected))
                return new(PolicyDiagnosticInspectionStatus.IdentityUnverified);
            var first = capture();
            if (first is null) return new(PolicyDiagnosticInspectionStatus.CaptureUnverified);
            var second = capture();
            if (second is null) return new(PolicyDiagnosticInspectionStatus.CaptureUnverified);
            if (!verifyInstalledIdentity(expected))
                return new(PolicyDiagnosticInspectionStatus.IdentityUnverified);
            var validated = expectedPriorIdentity is not null
                ? PolicyDiagnosticStableCaptureValidator.ValidateUpgraded(first, second, expected, expectedPriorIdentity)
                : expectedActiveGeneration is ulong generation
                ? PolicyDiagnosticStableCaptureValidator.ValidateActive(first, second, expected, generation)
                : PolicyDiagnosticStableCaptureValidator.ValidateFresh(first, second, expected);
            if (validated.Status != PolicyDiagnosticStableContentStatus.StableContent ||
                validated.Content is not { ProjectionEvidence: not null } valid)
                return new(validated.Status == PolicyDiagnosticStableContentStatus.ContentRejected
                    ? PolicyDiagnosticInspectionStatus.ContentRejected : PolicyDiagnosticInspectionStatus.CaptureUnverified);
            return new(expectedPriorIdentity is not null ? PolicyDiagnosticInspectionStatus.StableUpgradedContentOnly
                : expectedActiveGeneration is null ? PolicyDiagnosticInspectionStatus.StableFreshContentOnly
                : PolicyDiagnosticInspectionStatus.StableActiveContentOnly, true,
                valid.Format, valid.RecordCount, valid.Generation,
                valid.ServiceSha256, valid.HelperSha256, valid.IdentitySha256, valid.JournalSha256,
                valid.ProjectionEvidence, new PolicyDiagnosticAclEvidence(true,
                    first.Before.ServiceDirectory.SecurityDescriptorSha256!,
                    first.Before.HelperDirectory.SecurityDescriptorSha256!,
                    first.Before.Service.SecurityDescriptorSha256!,
                    first.Before.Helper.SecurityDescriptorSha256!,
                    first.Before.Identity.SecurityDescriptorSha256!,
                    first.Before.Journal.SecurityDescriptorSha256!));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            Win32Exception or IdentityNotMappedException or InvalidOperationException or ArgumentException or
            System.Security.SecurityException or NotSupportedException)
        { return new(PolicyDiagnosticInspectionStatus.CaptureUnverified); }
    }

    internal static bool ProvesNoRelatedProduct() => MsiEnumRelatedProductsW(ProductUpgradeCode, 0, 0, new StringBuilder(39)) == NoMoreItems;

    private static bool VerifyInstalledIdentity(InstallerBinaryIdentity expected) =>
        ReadRegisteredInstalledVersion(expected) is not null;

    // Query only the exact machine-registered product and independently verify
    // its fixed service/helper binaries and configured service image paths.
    // This is registered-state evidence; it never proves msiexec exit success.
    internal static Version? ReadRegisteredInstalledVersion(InstallerBinaryIdentity expected)
    {
        // Related-products enumeration is bounded: exactly one product, installed in
        // machine context. Ambiguity or advertised-only products are not evidence.
        var product = new StringBuilder(39);
        if (MsiEnumRelatedProductsW(ProductUpgradeCode, 0, 0, product) != Success ||
            !Guid.TryParseExact(product.ToString(), "B", out var found) || found != expected.ProductCode ||
            MsiEnumRelatedProductsW(ProductUpgradeCode, 0, 1, new StringBuilder(39)) != NoMoreItems)
            return null;
        var state = new StringBuilder(8);
        uint capacity = (uint)state.Capacity;
        if (MsiGetProductInfoExW(found.ToString("B"), null, MachineContext, "State", state, ref capacity) != Success ||
            state.ToString() != "5")
            return null;
        var versionText = new StringBuilder(32);
        uint versionCapacity = (uint)versionText.Capacity;
        if (MsiGetProductInfoExW(found.ToString("B"), null, MachineContext, "VersionString", versionText, ref versionCapacity) != Success ||
            !Version.TryParse(versionText.ToString(), out var version) || version.Build < 0 || version.Revision != -1 ||
            version.Major > 255 || version.Minor > 255 || version.Build > 65535 || versionText.ToString() != version.ToString(3))
            return null;
        return WindowsPolicyDiagnosticHandleCapture.VerifyFixedInstalledBinaries(expected) ? version : null;
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiEnumRelatedProductsW(string upgradeCode, uint reserved, uint index,
        StringBuilder productCode);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiGetProductInfoExW(string productCode, string? userSid, uint context,
        string property, StringBuilder value, ref uint valueLength);
}
