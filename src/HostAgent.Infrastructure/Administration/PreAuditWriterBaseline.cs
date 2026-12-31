using System.Globalization;
using System.Text.Json;
using HostAgent.Infrastructure.Pipes;

namespace HostAgent.Infrastructure.Administration;

internal sealed record PreAuditBaselineEvidence(Guid PriorOperationId,Version Version,string MsiSha256,string ManifestSha256,
    string SourceCommit,string SourceTree,DateTimeOffset ObservedAtUtc);

// Only the exact independently validated prior package is supported. A matching
// ProductCode and image hashes alone are not prior MSI/version proof: the
// protected pre-install witness must also attest the actual registered version
// and externally pinned old MSI and manifest before the current upgrade.
internal static class PreAuditWriterBaseline
{
    internal static readonly InstallerBinaryIdentity InternalPrebeta121=new(
        new Guid("b24c3ad4-e6b5-488a-8322-ebb9a6699652"),
        "07654A8748FD76660FCA9321E4862D900F6CFAA0E5D532ECB7C2960277D4268C",
        "F7FA932A2338FAE1A6576A360E955E88CCC8765E16F096F0C118D6761C22360B");
    internal static readonly Version BaselineVersion=new(1,2,21);
    internal const string BaselineMsiSha256="4C46BAE270D86169CEA8C76EA968C99E229648AC022525D300DF430E745D2127";
    internal const string BaselineManifestSha256="4242A712333B59EDF2F2118E2973566D9E242BE5ECADABA5FB80D2F4B3EF9634";
    internal const string BaselineSourceCommit="e59f21ed0c0b8f3c9d7d1e3d4380dc4c6bbfaab0";
    internal const string BaselineSourceTree="90d8b4bdeedd338f60ab42acbe9577b9e8a22142";

    internal static bool IsApprovedFirstActivation(ServiceWriterActivationEvidence evidence)
    {
        if(evidence.InstallPurpose==PolicyGenerationJournalV2RecordPurpose.FreshInstall)
            return evidence.Prior is null&&evidence.Baseline is null;
        return evidence.InstallPurpose==PolicyGenerationJournalV2RecordPurpose.Upgrade&&
            evidence.Prior is { } prior&&prior.Identity==InternalPrebeta121&&prior.OperationId!=Guid.Empty&&
            evidence.Baseline is { } baseline&&MatchesBaseline(prior,baseline)&&
            baseline.ObservedAtUtc<=evidence.Installation.CommittedAtUtc&&
            evidence.Installation.Identity.ProductCode!=prior.Identity.ProductCode&&
            evidence.Installation.InstallOperationId!=prior.OperationId&&evidence.Installation.ProductVersion>BaselineVersion;
    }

    private static bool MatchesBaseline(PriorCommittedSecretWriter prior,PreAuditBaselineEvidence baseline)=>
        prior.Identity==InternalPrebeta121&&prior.OperationId==baseline.PriorOperationId&&prior.OperationId!=Guid.Empty&&
        baseline.Version==BaselineVersion&&baseline.MsiSha256==BaselineMsiSha256&&baseline.ManifestSha256==BaselineManifestSha256&&
        baseline.SourceCommit==BaselineSourceCommit&&baseline.SourceTree==BaselineSourceTree&&
        baseline.ObservedAtUtc.Offset==TimeSpan.Zero&&baseline.ObservedAtUtc>DateTimeOffset.UnixEpoch&&
        prior.UpgradePreflightAtUtc is { } captured&&captured.Offset==TimeSpan.Zero&&baseline.ObservedAtUtc<=captured;

    internal static PreAuditBaselineEvidence? Parse(byte[] bytes,PriorCommittedSecretWriter prior)
    {
        try
        {
            if(bytes.Length is <1 or >2048)return null;
            using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=2});
            var root=document.RootElement;
            HelperProtocol.Exact(root,"format","purpose","productCode","productVersion","serviceSha256","helperSha256","priorOperationId",
                "msiSha256","manifestSha256","sourceCommit","sourceTree","observedAtUtc");
            if(root.GetProperty("format").GetInt32()!=1||root.GetProperty("purpose").GetString()!="hostagent-preaudit-baseline"||
                root.GetProperty("productCode").GetString()!=prior.Identity.ProductCode.ToString("D")||
                root.GetProperty("serviceSha256").GetString()!=prior.Identity.ServiceBinarySha256||
                root.GetProperty("helperSha256").GetString()!=prior.Identity.HelperBinarySha256||
                root.GetProperty("priorOperationId").GetString()!=prior.OperationId.ToString("D")||
                root.GetProperty("productVersion").GetString()!=BaselineVersion.ToString(3))return null;
            var at=root.GetProperty("observedAtUtc").GetString();
            if(!DateTimeOffset.TryParseExact(at,"O",CultureInfo.InvariantCulture,DateTimeStyles.None,out var observed)||
                observed.ToString("O",CultureInfo.InvariantCulture)!=at)return null;
            var evidence=new PreAuditBaselineEvidence(prior.OperationId,BaselineVersion,root.GetProperty("msiSha256").GetString()!,
                root.GetProperty("manifestSha256").GetString()!,root.GetProperty("sourceCommit").GetString()!,
                root.GetProperty("sourceTree").GetString()!,observed);
            return MatchesBaseline(prior,evidence)?evidence:null;
        }
        catch(Exception){return null;}
    }
}
