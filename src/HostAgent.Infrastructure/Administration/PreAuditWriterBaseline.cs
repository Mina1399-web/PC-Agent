namespace HostAgent.Infrastructure.Administration;

// Deliberately closed first-activation migration allowlist. A prior writer is
// not pre-audit merely because the activation tables are absent or its version
// seems old. Bind the exact independently validated pre-audit package identity.
// The internal 1.2.21 package was built from e59f21ed0c0b8f3c9d7d1e3d4380dc4c6bbfaab0,
// with MSI SHA 4C46BAE270D86169CEA8C76EA968C99E229648AC022525D300DF430E745D2127
// and manifest SHA 4242A712333B59EDF2F2118E2973566D9E242BE5ECADABA5FB80D2F4B3EF9634.
// That source predates the audited writer; it cannot have legitimately activated
// this schema. This one exact migration is not blanket permission for 1.2.21.
internal static class PreAuditWriterBaseline
{
    internal static readonly InstallerBinaryIdentity InternalPrebeta121=new(
        new Guid("b24c3ad4-e6b5-488a-8322-ebb9a6699652"),
        "07654A8748FD76660FCA9321E4862D900F6CFAA0E5D532ECB7C2960277D4268C",
        "F7FA932A2338FAE1A6576A360E955E88CCC8765E16F096F0C118D6761C22360B");

    internal static bool IsApprovedFirstActivation(ServiceWriterActivationEvidence evidence)
    {
        if(evidence.InstallPurpose==PolicyGenerationJournalV2RecordPurpose.FreshInstall)
            return evidence.Prior is null;
        return evidence.InstallPurpose==PolicyGenerationJournalV2RecordPurpose.Upgrade&&
            evidence.Prior is { } prior&&prior.Identity==InternalPrebeta121&&prior.OperationId!=Guid.Empty&&
            evidence.Installation.Identity.ProductCode!=prior.Identity.ProductCode&&
            evidence.Installation.InstallOperationId!=prior.OperationId&&evidence.Installation.ProductVersion>new Version(1,2,21);
    }
}
