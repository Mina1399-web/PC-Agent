using System.Security.AccessControl;
using System.Security.Principal;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Security;
using Xunit;
namespace HostAgent.Infrastructure.Tests;
public sealed class InstallationBootstrapTests
{
    private static void StageProof(string root, SecurityIdentifier sid, InstallerBinaryIdentity identity,
        string serviceBinary, string helperBinary, Guid operationId, OperatingMode mode = OperatingMode.Shadow) =>
        FreshInstallBootstrapProof.StageForTest(root, sid, identity, operationId, mode, serviceBinary, helperBinary);

    [Fact]
    public void Fresh_install_proof_creation_reads_back_expected_owner_and_inherited_file_acl()
    {
        var root=Path.Combine(Path.GetTempPath(),"bootstrap-proof-file-acl-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var sid=WindowsIdentity.GetCurrent().User!;
            var (identity,serviceBinary,helperBinary)=CreateIdentity(root);
            var operationId=Guid.NewGuid();
            StageProof(root,sid,identity,serviceBinary,helperBinary,operationId);

            var proofPath=Path.Combine(root,"HostAgent.Bootstrap",operationId.ToString("N")+".pending.json");
            var security=new FileInfo(proofPath).GetAccessControl(AccessControlSections.Access|AccessControlSections.Owner);
            Assert.Equal(sid,security.GetOwner(typeof(SecurityIdentifier)));
            Assert.False(security.AreAccessRulesProtected);
            var rules=security.GetAccessRules(includeExplicit:true,includeInherited:true,typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>().ToArray();
            var rule=Assert.Single(rules);
            Assert.Equal(sid,rule.IdentityReference);
            Assert.Equal(AccessControlType.Allow,rule.AccessControlType);
            Assert.True((rule.FileSystemRights&FileSystemRights.FullControl)==FileSystemRights.FullControl);
            Assert.True(rule.IsInherited);
        }
        finally{Directory.Delete(root,true);}
    }

    // Defect: first install cannot create valid protected defaults, or repair overwrites operator configuration/data.
    [Fact]
    public void Provisioning_creates_valid_protected_shadow_defaults_and_preserves_existing_files()
    {
        var root=Path.Combine(Path.GetTempPath(),"bootstrap-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var sid=WindowsIdentity.GetCurrent().User!;
            InstallationBootstrap.Provision(root,sid,sid);
            var servicePath=Path.Combine(root,"HostAgent","service.json");
            var helperPath=Path.Combine(root,"HostAgent.Helper","helper.json");
            var service=ServiceConfiguration.LoadSafe(servicePath,sid);var helper=HelperConfiguration.LoadSafe(helperPath);
            Assert.True(service.ConfigurationAvailable);Assert.Equal(OperatingMode.Shadow,service.Mode);Assert.True(service.ReadOnly);
            Assert.False(service.EnablePushover);Assert.False(service.EnableHeartbeat);
            Assert.True(helper.ConfigurationAvailable);Assert.True(helper.Shadow);Assert.True(helper.ReadOnly);
            Assert.Empty(helper.Services);Assert.Empty(helper.Processes);Assert.Empty(helper.ApproverSids);
            var before=File.ReadAllBytes(servicePath);File.WriteAllText(Path.Combine(root,"HostAgent","preserved.db"),"preserved");
            InstallationBootstrap.Provision(root,sid,sid);
            Assert.Equal(before,File.ReadAllBytes(servicePath));Assert.Equal("preserved",File.ReadAllText(Path.Combine(root,"HostAgent","preserved.db")));
            HelperProtectedFiles.ValidateExisting(servicePath,sid);HelperProtectedFiles.ValidateExisting(helperPath,sid);
        }
        finally{Directory.Delete(root,true);}
    }

    [Theory]
    [InlineData(OperatingMode.Shadow, true, true)]
    [InlineData(OperatingMode.Confirmation, false, false)]
    public void Fresh_install_provisions_selected_identity_bound_mode_and_committed_active_chain_once(
        OperatingMode initialMode, bool expectedReadOnly, bool expectedHelperShadow)
    {
        var root=Path.Combine(Path.GetTempPath(),"bootstrap-v2-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var sid=WindowsIdentity.GetCurrent().User!;
            var serviceBinary=Path.Combine(root,"HostAgent.exe");
            var helperBinary=Path.Combine(root,"HostAgent.Helper.exe");
            File.WriteAllBytes(serviceBinary,[1,2,3,4]);
            File.WriteAllBytes(helperBinary,[5,6,7,8]);
            var identity=new InstallerBinaryIdentity(Guid.NewGuid(),InstalledPolicyIdentityFile.HashBinary(serviceBinary),
                InstalledPolicyIdentityFile.HashBinary(helperBinary));

            var operationId=Guid.NewGuid();StageProof(root,sid,identity,serviceBinary,helperBinary,operationId,initialMode);
            InstallationBootstrap.Provision(root,sid,sid,identity,serviceBinary,helperBinary,operationId,initialMode);

            var policyDirectory=Path.Combine(root,"HostAgent");
            var helperDirectory=Path.Combine(root,"HostAgent.Helper");
            var servicePath=Path.Combine(policyDirectory,"service.json");
            var helperPath=Path.Combine(helperDirectory,"helper.json");
            var identityPath=Path.Combine(policyDirectory,"policy-install-identity.json");
            var journalPath=Path.Combine(policyDirectory,"policy-generation.journal");
            Assert.Equal(identity,InstalledPolicyIdentityFile.Read(identityPath,sid,helperBinary,serviceBinary));
            var serviceConfiguration=ServiceConfiguration.LoadSafe(servicePath,sid);
            var helperConfiguration=HelperConfiguration.LoadSafe(helperPath);
            Assert.True(serviceConfiguration.ConfigurationAvailable);
            Assert.Equal(initialMode,serviceConfiguration.Mode);
            Assert.Equal(expectedReadOnly,serviceConfiguration.ReadOnly);
            Assert.False(serviceConfiguration.KillSwitch);
            Assert.False(serviceConfiguration.EnablePushover);
            Assert.False(serviceConfiguration.EnableHeartbeat);
            Assert.True(helperConfiguration.ConfigurationAvailable);
            Assert.Equal(expectedHelperShadow,helperConfiguration.Shadow);
            Assert.Equal(expectedReadOnly,helperConfiguration.ReadOnly);
            Assert.False(helperConfiguration.KillSwitch);
            Assert.Empty(helperConfiguration.Services);
            Assert.Empty(helperConfiguration.Processes);
            Assert.Empty(helperConfiguration.ApproverSids);
            var store=new PolicyGenerationJournalV2FileStore(journalPath,sid);
            var read=store.Read();
            var chain=Assert.IsType<PolicyGenerationJournalV2Chain>(read.Version2Chain);
            Assert.False(chain.RecoveryRequired);
            Assert.Null(chain.PendingRecord);
            Assert.Equal(1UL,chain.EffectivePolicyGeneration);
            Assert.Equal(PolicyGenerationJournalV2RecordPurpose.FreshInstall,chain.Records[0].RecordPurpose);
            Assert.Equal(PolicyGenerationJournalV2RecordKind.PendingInstaller,chain.Records[0].RecordKind);
            Assert.Equal(PolicyGenerationJournalV2RecordPurpose.InstallerCommit,chain.Records[1].RecordPurpose);
            Assert.Equal(PolicyGenerationJournalV2RecordKind.Active,chain.Records[1].RecordKind);
            Assert.Equal(identity,chain.ActivePolicy!.InstalledIdentity);
            var pair=InstallerProjectionPairParser.Capture(File.ReadAllBytes(servicePath),File.ReadAllBytes(helperPath),identity);
            Assert.Equal(pair.Service!.RawFileSha256,chain.ActivePolicy.ServiceProjectionSha256);
            Assert.Equal(pair.Helper!.RawFileSha256,chain.ActivePolicy.HelperProjectionSha256);
            Assert.True(pair.CanonicalPolicyPayload.AsSpan().SequenceEqual(chain.ActivePolicy.CanonicalPolicyPayload.AsSpan()));

            var receipt=File.ReadAllBytes(identityPath);
            var journal=File.ReadAllBytes(journalPath);
            InstallationBootstrap.Provision(root,sid,sid,identity,serviceBinary,helperBinary,Guid.NewGuid(),OperatingMode.Shadow);
            Assert.Equal(receipt,File.ReadAllBytes(identityPath));
            Assert.Equal(journal,File.ReadAllBytes(journalPath));
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public void Fresh_bootstrap_proof_missing_expired_mismatched_and_replayed_fail_before_policy_write()
    {
        foreach (var scenario in new[] { "missing", "expired", "future_issued", "purpose", "version", "product", "operation", "mode", "service_hash", "helper_hash", "replay" })
        {
            var root=Path.Combine(Path.GetTempPath(),"bootstrap-proof-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
            try
            {
                var sid=WindowsIdentity.GetCurrent().User!;
                var (identity,serviceBinary,helperBinary)=CreateIdentity(root);
                var operation=Guid.NewGuid();var mode=OperatingMode.Confirmation;
            var proofDirectory=Path.Combine(root,"HostAgent.Bootstrap");
                if(scenario!="missing")
                    FreshInstallBootstrapProof.StageForTest(root,sid,identity,operation,mode,serviceBinary,helperBinary,
                        scenario=="expired"?DateTimeOffset.UtcNow.AddMinutes(-10):
                        scenario=="future_issued"?DateTimeOffset.UtcNow.AddMinutes(1):DateTimeOffset.UtcNow);
            if(scenario=="version")
                Assert.Equal(sid,new DirectoryInfo(proofDirectory).GetAccessControl(AccessControlSections.Owner)
                    .GetOwner(typeof(SecurityIdentifier)));
                if(scenario is "purpose" or "version")
                {
                    var proofPath=Path.Combine(root,"HostAgent.Bootstrap",operation.ToString("N")+".pending.json");
                    var proofText=File.ReadAllText(proofPath);
                    proofText=scenario=="purpose"?proofText.Replace("FreshInstall","Upgrade",StringComparison.Ordinal):proofText.Replace("\"Version\":1","\"Version\":2",StringComparison.Ordinal);
                    File.WriteAllText(proofPath,proofText);
                }
                if(scenario=="replay")
                {
                    FreshInstallBootstrapProof.Consume(root,sid,identity,operation,mode,serviceBinary,helperBinary);
                }
                var expectedIdentity=identity;var expectedOperation=operation;var expectedMode=mode;
                if(scenario=="product") expectedIdentity=identity with { ProductCode=Guid.NewGuid() };
                if(scenario=="operation") expectedOperation=Guid.NewGuid();
                if(scenario=="mode") expectedMode=OperatingMode.Shadow;
                if(scenario=="service_hash"){File.WriteAllBytes(serviceBinary,[11]);expectedIdentity=identity with { ServiceBinarySha256=InstalledPolicyIdentityFile.HashBinary(serviceBinary) };}
                if(scenario=="helper_hash"){File.WriteAllBytes(helperBinary,[12]);expectedIdentity=identity with { HelperBinarySha256=InstalledPolicyIdentityFile.HashBinary(helperBinary) };}
                var failure=Assert.Throws<InstallationBootstrapRecoveryRequiredException>(()=>
                    InstallationBootstrap.Provision(root,sid,sid,expectedIdentity,serviceBinary,helperBinary,expectedOperation,expectedMode));
                Assert.Equal("policy_generation_fresh_install_proof_invalid",failure.Reason);
                Assert.False(File.Exists(Path.Combine(root,"HostAgent","service.json")));
                Assert.False(File.Exists(Path.Combine(root,"HostAgent.Helper","helper.json")));
                Assert.False(File.Exists(Path.Combine(root,"HostAgent","policy-generation.journal")));
            }
            finally{Directory.Delete(root,true);}
        }
    }

    [Fact]
    public void Fresh_bootstrap_proof_is_consumed_once_and_cleanup_is_operation_scoped()
    {
        var root=Path.Combine(Path.GetTempPath(),"bootstrap-proof-race-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var sid=WindowsIdentity.GetCurrent().User!;
            var (identity,serviceBinary,helperBinary)=CreateIdentity(root);
            var operation=Guid.NewGuid();FreshInstallBootstrapProof.StageForTest(root,sid,identity,operation,OperatingMode.Shadow,serviceBinary,helperBinary);
            FreshInstallBootstrapProof.Consume(root,sid,identity,operation,OperatingMode.Shadow,serviceBinary,helperBinary);
            Assert.Throws<InvalidDataException>(()=>FreshInstallBootstrapProof.Consume(root,sid,identity,operation,
                OperatingMode.Shadow,serviceBinary,helperBinary));
            Assert.Throws<InvalidDataException>(()=>FreshInstallBootstrapProof.StageForTest(root,sid,identity,operation,
                OperatingMode.Shadow,serviceBinary,helperBinary));

            var otherOperation=Guid.NewGuid();FreshInstallBootstrapProof.StageForTest(root,sid,identity,otherOperation,OperatingMode.Shadow,serviceBinary,helperBinary);
            FreshInstallBootstrapProof.InvalidateForTest(root,sid,operation);
            FreshInstallBootstrapProof.Consume(root,sid,identity,otherOperation,OperatingMode.Shadow,serviceBinary,helperBinary);
        }
        finally{Directory.Delete(root,true);}
    }

    [Theory]
    [InlineData("Shadow", true, OperatingMode.Shadow)]
    [InlineData("Confirmation", true, OperatingMode.Confirmation)]
    [InlineData("shadow", false, OperatingMode.Shadow)]
    [InlineData("confirmation", false, OperatingMode.Shadow)]
    [InlineData("", false, OperatingMode.Shadow)]
    [InlineData(" ", false, OperatingMode.Shadow)]
    [InlineData("0", false, OperatingMode.Shadow)]
    [InlineData("2", false, OperatingMode.Shadow)]
    [InlineData(null, false, OperatingMode.Shadow)]
    public void Initial_mode_token_is_a_closed_case_sensitive_contract(string? token, bool expectedValid,
        OperatingMode expectedMode)
    {
        Assert.Equal(expectedValid, InstallationBootstrap.TryParseInitialModeToken(token, out var actualMode));
        Assert.Equal(expectedMode, actualMode);
    }

    [Theory]
    [InlineData("{24381333-0909-4444-A555-901922223333}", true)]
    [InlineData("24381333-0909-4444-A555-901922223333", true)]
    [InlineData("2438133309094444A555901922223333", false)]
    [InlineData("{00000000-0000-0000-0000-000000000000}", false)]
    [InlineData("bad-guid", false)]
    [InlineData(null, false)]
    public void Product_code_token_accepts_only_msi_braced_or_canonical_guid(string? token, bool expectedValid)
    {
        Assert.Equal(expectedValid, InstallationBootstrap.TryParseProductCodeToken(token, out var productCode));
        if (expectedValid) Assert.NotEqual(Guid.Empty, productCode);
        else Assert.Equal(Guid.Empty, productCode);
    }

    [Fact]
    public void Undefined_initial_mode_is_rejected_before_creating_installation_state()
    {
        var root=Path.Combine(Path.GetTempPath(),"bootstrap-invalid-mode-"+Guid.NewGuid().ToString("N"));
        var sid=WindowsIdentity.GetCurrent().User!;
        var identity=new InstallerBinaryIdentity(Guid.NewGuid(),new string('A',64),new string('B',64));
        Assert.Throws<InvalidDataException>(()=>InstallationBootstrap.Provision(root,sid,sid,identity,
            Path.Combine(root,"HostAgent.exe"),Path.Combine(root,"HostAgent.Helper.exe"),Guid.NewGuid(),(OperatingMode)2));
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void Interrupted_after_projection_creation_preserves_files_and_refuses_unproven_resume()
    {
        var root=Path.Combine(Path.GetTempPath(),"bootstrap-interrupted-projections-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var sid=WindowsIdentity.GetCurrent().User!;
            var (identity,serviceBinary,helperBinary)=CreateIdentity(root);
            var operationId=Guid.NewGuid();StageProof(root,sid,identity,serviceBinary,helperBinary,operationId);
            Assert.Throws<IOException>(()=>InstallationBootstrap.Provision(root,sid,sid,identity,serviceBinary,helperBinary,
                operationId,phase=>
                {
                    if(phase==InstallationBootstrapPhase.ProjectionsProvisioned)throw new IOException("injected_after_projections");
                }));

            var servicePath=Path.Combine(root,"HostAgent","service.json");
            var helperPath=Path.Combine(root,"HostAgent.Helper","helper.json");
            var serviceBefore=File.ReadAllBytes(servicePath);
            var helperBefore=File.ReadAllBytes(helperPath);
            Assert.Throws<InstallationBootstrapRecoveryRequiredException>(()=>InstallationBootstrap.Provision(root,sid,sid,identity,serviceBinary,helperBinary));
            Assert.Equal(serviceBefore,File.ReadAllBytes(servicePath));
            Assert.Equal(helperBefore,File.ReadAllBytes(helperPath));
            Assert.False(File.Exists(Path.Combine(root,"HostAgent","policy-install-identity.json")));
            Assert.False(File.Exists(Path.Combine(root,"HostAgent","policy-generation.journal")));
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public void Interrupted_after_fresh_proof_claim_resumes_only_the_same_transaction_before_projection_write()
    {
        var root=Path.Combine(Path.GetTempPath(),"bootstrap-interrupted-proof-claim-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var sid=WindowsIdentity.GetCurrent().User!;
            var (identity,serviceBinary,helperBinary)=CreateIdentity(root);
            var operationId=Guid.NewGuid();StageProof(root,sid,identity,serviceBinary,helperBinary,operationId);
            var proofDirectory=Path.Combine(root,"HostAgent.Bootstrap");
            var pendingPath=Path.Combine(proofDirectory,operationId.ToString("N")+".pending.json");
            var inProgressPath=Path.Combine(proofDirectory,operationId.ToString("N")+".in-progress.json");
            var consumedPath=Path.Combine(proofDirectory,operationId.ToString("N")+".consumed.json");

            Assert.Throws<IOException>(()=>InstallationBootstrap.Provision(root,sid,sid,identity,serviceBinary,helperBinary,
                operationId,phase=>
                {
                    if(phase==InstallationBootstrapPhase.ProofClaimed)throw new IOException("injected_after_proof_claim");
                }));

            Assert.False(File.Exists(pendingPath));
            Assert.True(File.Exists(inProgressPath));
            Assert.False(File.Exists(consumedPath));
            Assert.False(File.Exists(Path.Combine(root,"HostAgent","service.json")));
            Assert.False(File.Exists(Path.Combine(root,"HostAgent.Helper","helper.json")));
            Assert.False(File.Exists(Path.Combine(root,"HostAgent","policy-generation.journal")));

            var wrongOperation=Guid.NewGuid();
            Assert.Throws<InstallationBootstrapRecoveryRequiredException>(()=>InstallationBootstrap.Provision(root,sid,sid,
                identity,serviceBinary,helperBinary,wrongOperation));
            Assert.True(File.Exists(inProgressPath));
            Assert.False(File.Exists(Path.Combine(root,"HostAgent","service.json")));

            InstallationBootstrap.Provision(root,sid,sid,identity,serviceBinary,helperBinary,operationId);

            Assert.False(File.Exists(inProgressPath));
            Assert.True(File.Exists(consumedPath));
            var chain=Assert.IsType<PolicyGenerationJournalV2Chain>(new PolicyGenerationJournalV2FileStore(
                Path.Combine(root,"HostAgent","policy-generation.journal"),sid).Read().Version2Chain);
            Assert.Equal(operationId,chain.Records[0].CorrelationId);
            Assert.Equal(identity,InstalledPolicyIdentityFile.Read(Path.Combine(root,"HostAgent","policy-install-identity.json"),
                sid,helperBinary,serviceBinary));
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public void Fresh_bootstrap_proof_refuses_wrong_directory_owner_and_receipt_acl()
    {
        var systemSid=new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null);
        var currentSid=WindowsIdentity.GetCurrent().User!;
        var directorySecurity=new DirectorySecurity();
        directorySecurity.SetOwner(currentSid);
        directorySecurity.SetAccessRuleProtection(isProtected:true,preserveInheritance:false);
        directorySecurity.AddAccessRule(new FileSystemAccessRule(systemSid,FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        Assert.Throws<UnauthorizedAccessException>(()=>FreshInstallBootstrapProof.ValidateDirectorySecurity(directorySecurity,systemSid));

        var fileSecurity=new FileSecurity();
        fileSecurity.SetOwner(systemSid);
        fileSecurity.SetAccessRuleProtection(isProtected:true,preserveInheritance:false);
        fileSecurity.AddAccessRule(new FileSystemAccessRule(currentSid,FileSystemRights.FullControl,AccessControlType.Allow));
        Assert.Throws<UnauthorizedAccessException>(()=>FreshInstallBootstrapProof.ValidateProofFileSecurity(fileSecurity,systemSid));
    }

    [Fact]
    public void Interrupted_after_durable_fresh_journal_recovers_only_matching_identity_receipt()
    {
        var root=Path.Combine(Path.GetTempPath(),"bootstrap-interrupted-journal-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var sid=WindowsIdentity.GetCurrent().User!;
            var (identity,serviceBinary,helperBinary)=CreateIdentity(root);
            var operationId=Guid.NewGuid();StageProof(root,sid,identity,serviceBinary,helperBinary,operationId);
            Assert.Throws<IOException>(()=>InstallationBootstrap.Provision(root,sid,sid,identity,serviceBinary,helperBinary,
                operationId,phase=>
                {
                    if(phase==InstallationBootstrapPhase.JournalCommitted)throw new IOException("injected_after_journal");
                }));

            var identityPath=Path.Combine(root,"HostAgent","policy-install-identity.json");
            var journalPath=Path.Combine(root,"HostAgent","policy-generation.journal");
            Assert.False(File.Exists(identityPath));
            var journalBefore=File.ReadAllBytes(journalPath);
            InstallationBootstrap.Provision(root,sid,sid,identity,serviceBinary,helperBinary);

            Assert.Equal(identity,InstalledPolicyIdentityFile.Read(identityPath,sid,helperBinary,serviceBinary));
            Assert.Equal(journalBefore,File.ReadAllBytes(journalPath));
            var chain=Assert.IsType<PolicyGenerationJournalV2Chain>(new PolicyGenerationJournalV2FileStore(journalPath,sid).Read().Version2Chain);
            Assert.False(chain.RecoveryRequired);
            Assert.Null(chain.PendingRecord);
            Assert.Equal(identity,chain.ActivePolicy!.InstalledIdentity);
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public void Fresh_journal_reconstructs_missing_identity_after_rollback_with_new_operation_id()
    {
        var root=Path.Combine(Path.GetTempPath(),"bootstrap-journal-retry-new-operation-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var sid=WindowsIdentity.GetCurrent().User!;
            var (identity,serviceBinary,helperBinary)=CreateIdentity(root);
            var originalOperation=Guid.NewGuid();
            StageProof(root,sid,identity,serviceBinary,helperBinary,originalOperation);
            Assert.Throws<IOException>(()=>InstallationBootstrap.Provision(root,sid,sid,identity,serviceBinary,helperBinary,
                originalOperation,phase=>
                {
                    if(phase==InstallationBootstrapPhase.JournalCommitted)throw new IOException("injected_after_fresh_journal");
                }));

            var servicePath=Path.Combine(root,"HostAgent","service.json");
            var helperPath=Path.Combine(root,"HostAgent.Helper","helper.json");
            var journalPath=Path.Combine(root,"HostAgent","policy-generation.journal");
            var serviceBefore=File.ReadAllBytes(servicePath);
            var helperBefore=File.ReadAllBytes(helperPath);
            var journalBefore=File.ReadAllBytes(journalPath);
            FreshInstallBootstrapProof.InvalidateForTest(root,sid,originalOperation);
            var retryOperation=Guid.NewGuid();
            StageProof(root,sid,identity,serviceBinary,helperBinary,retryOperation);

            InstallationBootstrap.Provision(root,sid,sid,identity,serviceBinary,helperBinary,retryOperation);

            Assert.Equal(serviceBefore,File.ReadAllBytes(servicePath));
            Assert.Equal(helperBefore,File.ReadAllBytes(helperPath));
            Assert.Equal(journalBefore,File.ReadAllBytes(journalPath));
            Assert.Equal(identity,InstalledPolicyIdentityFile.Read(Path.Combine(root,"HostAgent","policy-install-identity.json"),
                sid,helperBinary,serviceBinary));
            Assert.False(File.Exists(Path.Combine(root,"HostAgent.Bootstrap",retryOperation.ToString("N")+".pending.json")));
            var chain=Assert.IsType<PolicyGenerationJournalV2Chain>(new PolicyGenerationJournalV2FileStore(journalPath,sid).Read().Version2Chain);
            Assert.Equal(originalOperation,chain.Records[0].CorrelationId);
            Assert.Equal(identity,chain.ActivePolicy!.InstalledIdentity);
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public void Fresh_journal_does_not_ignore_an_existing_mismatched_original_proof()
    {
        var root=Path.Combine(Path.GetTempPath(),"bootstrap-journal-mismatched-proof-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var sid=WindowsIdentity.GetCurrent().User!;
            var (identity,serviceBinary,helperBinary)=CreateIdentity(root);
            var operationId=Guid.NewGuid();StageProof(root,sid,identity,serviceBinary,helperBinary,operationId);
            Assert.Throws<IOException>(()=>InstallationBootstrap.Provision(root,sid,sid,identity,serviceBinary,helperBinary,
                operationId,phase=>
                {
                    if(phase==InstallationBootstrapPhase.JournalCommitted)throw new IOException("injected_after_fresh_journal");
                }));

            var journalPath=Path.Combine(root,"HostAgent","policy-generation.journal");
            var servicePath=Path.Combine(root,"HostAgent","service.json");
            var helperPath=Path.Combine(root,"HostAgent.Helper","helper.json");
            var journalBefore=File.ReadAllBytes(journalPath);
            var serviceBefore=File.ReadAllBytes(servicePath);
            var helperBefore=File.ReadAllBytes(helperPath);
            var inProgressPath=Path.Combine(root,"HostAgent.Bootstrap",operationId.ToString("N")+".in-progress.json");
            File.WriteAllText(inProgressPath,"{}");

            Assert.Throws<InstallationBootstrapRecoveryRequiredException>(()=>InstallationBootstrap.Provision(root,sid,sid,
                identity,serviceBinary,helperBinary,Guid.NewGuid()));

            Assert.Equal(journalBefore,File.ReadAllBytes(journalPath));
            Assert.Equal(serviceBefore,File.ReadAllBytes(servicePath));
            Assert.Equal(helperBefore,File.ReadAllBytes(helperPath));
            Assert.False(File.Exists(Path.Combine(root,"HostAgent","policy-install-identity.json")));
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public void Fresh_receipt_recovery_read_failure_is_typed_and_preserves_existing_files()
    {
        var root=Path.Combine(Path.GetTempPath(),"bootstrap-recovery-read-failure-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var sid=WindowsIdentity.GetCurrent().User!;
            var (identity,serviceBinary,helperBinary)=CreateIdentity(root);
            var operationId=Guid.NewGuid();StageProof(root,sid,identity,serviceBinary,helperBinary,operationId);
            Assert.Throws<IOException>(()=>InstallationBootstrap.Provision(root,sid,sid,identity,serviceBinary,helperBinary,
                operationId,phase=>
                {
                    if(phase==InstallationBootstrapPhase.JournalCommitted)throw new IOException("injected_after_journal");
                }));

            var servicePath=Path.Combine(root,"HostAgent","service.json");
            var helperPath=Path.Combine(root,"HostAgent.Helper","helper.json");
            var journalPath=Path.Combine(root,"HostAgent","policy-generation.journal");
            var serviceBefore=File.ReadAllBytes(servicePath);
            var helperBefore=File.ReadAllBytes(helperPath);
            File.WriteAllBytes(journalPath,[1]);
            var corruptJournalBefore=File.ReadAllBytes(journalPath);

            var error=Assert.Throws<InstallationBootstrapRecoveryRequiredException>(()=>
                InstallationBootstrap.Provision(root,sid,sid,identity,serviceBinary,helperBinary));

            Assert.Equal("policy_generation_bootstrap_recovery_read_failed",error.Reason);
            Assert.Equal(serviceBefore,File.ReadAllBytes(servicePath));
            Assert.Equal(helperBefore,File.ReadAllBytes(helperPath));
            Assert.Equal(corruptJournalBefore,File.ReadAllBytes(journalPath));
            Assert.False(File.Exists(Path.Combine(root,"HostAgent","policy-install-identity.json")));
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public void Interrupted_after_identity_receipt_is_idempotent_without_rewriting_chain_or_pair()
    {
        var root=Path.Combine(Path.GetTempPath(),"bootstrap-interrupted-identity-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var sid=WindowsIdentity.GetCurrent().User!;
            var (identity,serviceBinary,helperBinary)=CreateIdentity(root);
            var operationId=Guid.NewGuid();StageProof(root,sid,identity,serviceBinary,helperBinary,operationId);
            Assert.Throws<IOException>(()=>InstallationBootstrap.Provision(root,sid,sid,identity,serviceBinary,helperBinary,
                operationId,phase=>
                {
                    if(phase==InstallationBootstrapPhase.IdentityCommitted)throw new IOException("injected_after_identity");
                }));

            var servicePath=Path.Combine(root,"HostAgent","service.json");
            var helperPath=Path.Combine(root,"HostAgent.Helper","helper.json");
            var identityPath=Path.Combine(root,"HostAgent","policy-install-identity.json");
            var journalPath=Path.Combine(root,"HostAgent","policy-generation.journal");
            var before=(File.ReadAllBytes(servicePath),File.ReadAllBytes(helperPath),File.ReadAllBytes(identityPath),File.ReadAllBytes(journalPath));
            InstallationBootstrap.Provision(root,sid,sid,identity,serviceBinary,helperBinary);
            Assert.Equal(before.Item1,File.ReadAllBytes(servicePath));
            Assert.Equal(before.Item2,File.ReadAllBytes(helperPath));
            Assert.Equal(before.Item3,File.ReadAllBytes(identityPath));
            Assert.Equal(before.Item4,File.ReadAllBytes(journalPath));
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public void Upgrade_preserves_active_policy_and_installer_rollback_restores_previous_identity()
    {
        var root=Path.Combine(Path.GetTempPath(),"bootstrap-upgrade-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var sid=WindowsIdentity.GetCurrent().User!;
            var serviceBinary=Path.Combine(root,"HostAgent.exe");
            var helperBinary=Path.Combine(root,"HostAgent.Helper.exe");
            var sourceService=new byte[]{1,2,3};var sourceHelper=new byte[]{4,5,6};
            File.WriteAllBytes(serviceBinary,sourceService);File.WriteAllBytes(helperBinary,sourceHelper);
            var sourceIdentity=new InstallerBinaryIdentity(Guid.NewGuid(),InstalledPolicyIdentityFile.HashBinary(serviceBinary),
                InstalledPolicyIdentityFile.HashBinary(helperBinary));
            var freshOperationId=Guid.NewGuid();StageProof(root,sid,sourceIdentity,serviceBinary,helperBinary,freshOperationId,OperatingMode.Confirmation);
            InstallationBootstrap.Provision(root,sid,sid,sourceIdentity,serviceBinary,helperBinary,freshOperationId,OperatingMode.Confirmation);
            var servicePath=Path.Combine(root,"HostAgent","service.json");
            var helperPath=Path.Combine(root,"HostAgent.Helper","helper.json");
            var serviceBeforeUpgrade=File.ReadAllBytes(servicePath);
            var helperBeforeUpgrade=File.ReadAllBytes(helperPath);

            File.WriteAllBytes(serviceBinary,[7,8,9]);File.WriteAllBytes(helperBinary,[10,11,12]);
            var targetIdentity=new InstallerBinaryIdentity(Guid.NewGuid(),InstalledPolicyIdentityFile.HashBinary(serviceBinary),
                InstalledPolicyIdentityFile.HashBinary(helperBinary));
            var operationId=Guid.NewGuid();
            InstallationBootstrap.Provision(root,sid,sid,targetIdentity,serviceBinary,helperBinary,operationId,OperatingMode.Shadow);

            var policyDirectory=Path.Combine(root,"HostAgent");
            var journalPath=Path.Combine(policyDirectory,"policy-generation.journal");
            var store=new PolicyGenerationJournalV2FileStore(journalPath,sid);
            var upgraded=Assert.IsType<PolicyGenerationJournalV2Chain>(store.Read().Version2Chain);
            Assert.False(upgraded.RecoveryRequired);Assert.Equal(targetIdentity,upgraded.ActivePolicy!.InstalledIdentity);
            Assert.Equal(1UL,upgraded.EffectivePolicyGeneration);
            Assert.Equal(PolicyGenerationJournalV2RecordPurpose.Upgrade,upgraded.Records[^2].RecordPurpose);
            Assert.Equal(serviceBeforeUpgrade,File.ReadAllBytes(servicePath));
            Assert.Equal(helperBeforeUpgrade,File.ReadAllBytes(helperPath));
            Assert.Equal(OperatingMode.Confirmation,ServiceConfiguration.LoadSafe(servicePath,sid).Mode);
            Assert.False(HelperConfiguration.LoadSafe(helperPath).Shadow);

            InstallationBootstrap.RollbackUpgrade(root,sid,sid,targetIdentity,operationId,serviceBinary,helperBinary);
            File.WriteAllBytes(serviceBinary,sourceService);File.WriteAllBytes(helperBinary,sourceHelper);
            var rolledBack=Assert.IsType<PolicyGenerationJournalV2Chain>(store.Read().Version2Chain);
            Assert.False(rolledBack.RecoveryRequired);Assert.Equal(sourceIdentity,rolledBack.ActivePolicy!.InstalledIdentity);
            Assert.Equal(1UL,rolledBack.EffectivePolicyGeneration);
            Assert.Equal(sourceIdentity,InstalledPolicyIdentityFile.Read(Path.Combine(policyDirectory,"policy-install-identity.json"),
                sid,helperBinary,serviceBinary));
            Assert.Equal(PolicyGenerationJournalV2RecordPurpose.UpgradeRollback,rolledBack.Records[^1].RecordPurpose);
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public void Existing_legacy_configuration_without_identity_and_journal_is_preserved_and_refused()
    {
        var root=Path.Combine(Path.GetTempPath(),"bootstrap-v2-legacy-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var sid=WindowsIdentity.GetCurrent().User!;
            InstallationBootstrap.Provision(root,sid,sid);
            var servicePath=Path.Combine(root,"HostAgent","service.json");
            var helperPath=Path.Combine(root,"HostAgent.Helper","helper.json");
            var serviceBefore=File.ReadAllBytes(servicePath);
            var helperBefore=File.ReadAllBytes(helperPath);
            var serviceBinary=Path.Combine(root,"HostAgent.exe");
            var helperBinary=Path.Combine(root,"HostAgent.Helper.exe");
            File.WriteAllBytes(serviceBinary,[1]);
            File.WriteAllBytes(helperBinary,[2]);
            var identity=new InstallerBinaryIdentity(Guid.NewGuid(),InstalledPolicyIdentityFile.HashBinary(serviceBinary),
                InstalledPolicyIdentityFile.HashBinary(helperBinary));

            Assert.Throws<InvalidDataException>(()=>InstallationTreeSecurity.ValidatePolicyUpgradeState(root));

            Assert.Throws<InstallationBootstrapRecoveryRequiredException>(()=>InstallationBootstrap.Provision(root,sid,sid,identity,serviceBinary,helperBinary));

            Assert.Equal(serviceBefore,File.ReadAllBytes(servicePath));
            Assert.Equal(helperBefore,File.ReadAllBytes(helperPath));
            Assert.False(File.Exists(Path.Combine(root,"HostAgent","policy-generation.journal")));
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public void Upgrade_state_preflight_requires_all_v2_file_paths_and_refuses_missing_state_read_only()
    {
        var root=Path.Combine(Path.GetTempPath(),"bootstrap-upgrade-preflight-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            Assert.Throws<InvalidDataException>(()=>InstallationTreeSecurity.ValidatePolicyUpgradeState(root));
            var servicePath=Path.Combine(root,"HostAgent","service.json");
            var helperPath=Path.Combine(root,"HostAgent.Helper","helper.json");
            Directory.CreateDirectory(Path.GetDirectoryName(servicePath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(helperPath)!);
            File.WriteAllText(servicePath,"legacy-service-bytes");
            File.WriteAllText(helperPath,"legacy-helper-bytes");
            var serviceBefore=File.ReadAllBytes(servicePath);
            var helperBefore=File.ReadAllBytes(helperPath);

            Assert.Throws<InvalidDataException>(()=>InstallationTreeSecurity.ValidatePolicyUpgradeState(root));
            Assert.Equal(serviceBefore,File.ReadAllBytes(servicePath));
            Assert.Equal(helperBefore,File.ReadAllBytes(helperPath));

            File.WriteAllText(Path.Combine(root,"HostAgent","policy-install-identity.json"),"identity");
            File.WriteAllText(Path.Combine(root,"HostAgent","policy-generation.journal"),"journal");
            InstallationTreeSecurity.ValidatePolicyUpgradeState(root);
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public void Upgrade_state_preflight_refuses_unreadable_metadata_without_treating_it_as_absent()
    {
        var root=Path.Combine(Path.GetTempPath(),"bootstrap-upgrade-metadata-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var servicePath=Path.Combine(root,"HostAgent","service.json");
            var helperPath=Path.Combine(root,"HostAgent.Helper","helper.json");
            Directory.CreateDirectory(Path.GetDirectoryName(servicePath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(helperPath)!);
            File.WriteAllText(servicePath,"service");
            File.WriteAllText(helperPath,"helper");
            File.WriteAllText(Path.Combine(root,"HostAgent","policy-install-identity.json"),"identity");
            File.WriteAllText(Path.Combine(root,"HostAgent","policy-generation.journal"),"journal");

            Assert.Throws<UnauthorizedAccessException>(()=>InstallationTreeSecurity.ValidatePolicyUpgradeState(root,path=>
                string.Equals(path,helperPath,StringComparison.OrdinalIgnoreCase)
                    ? throw new UnauthorizedAccessException("metadata_access_denied")
                    : File.GetAttributes(path)));
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public void Upgrade_state_preflight_refuses_reparse_parent_before_inspecting_policy_files()
    {
        var root=Path.Combine(Path.GetTempPath(),"bootstrap-upgrade-reparse-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var serviceDirectory=Path.Combine(root,"HostAgent");
            var helperDirectory=Path.Combine(root,"HostAgent.Helper");
            Directory.CreateDirectory(serviceDirectory);
            Directory.CreateDirectory(helperDirectory);
            File.WriteAllText(Path.Combine(serviceDirectory,"service.json"),"service");
            File.WriteAllText(Path.Combine(helperDirectory,"helper.json"),"helper");
            File.WriteAllText(Path.Combine(serviceDirectory,"policy-install-identity.json"),"identity");
            File.WriteAllText(Path.Combine(serviceDirectory,"policy-generation.journal"),"journal");
            var sawPolicyFile=false;

            Assert.Throws<InvalidDataException>(()=>InstallationTreeSecurity.ValidatePolicyUpgradeState(root,path=>
            {
                if (string.Equals(path,serviceDirectory,StringComparison.OrdinalIgnoreCase))
                    return FileAttributes.Directory | FileAttributes.ReparsePoint;
                if (path.EndsWith(".json",StringComparison.OrdinalIgnoreCase) || path.EndsWith(".journal",StringComparison.OrdinalIgnoreCase))
                    sawPolicyFile=true;
                return File.GetAttributes(path);
            }));
            Assert.False(sawPolicyFile);
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public void Existing_partial_identity_and_journal_state_is_refused_without_reseeding()
    {
        var root=Path.Combine(Path.GetTempPath(),"bootstrap-v2-partial-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var sid=WindowsIdentity.GetCurrent().User!;
            var serviceBinary=Path.Combine(root,"HostAgent.exe");
            var helperBinary=Path.Combine(root,"HostAgent.Helper.exe");
            File.WriteAllBytes(serviceBinary,[1,2,3]);
            File.WriteAllBytes(helperBinary,[4,5,6]);
            var identity=new InstallerBinaryIdentity(Guid.NewGuid(),InstalledPolicyIdentityFile.HashBinary(serviceBinary),
                InstalledPolicyIdentityFile.HashBinary(helperBinary));
            var operationId=Guid.NewGuid();StageProof(root,sid,identity,serviceBinary,helperBinary,operationId);
            InstallationBootstrap.Provision(root,sid,sid,identity,serviceBinary,helperBinary,operationId,OperatingMode.Shadow);

            var journalPath=Path.Combine(root,"HostAgent","policy-generation.journal");
            File.Delete(journalPath);
            Assert.Throws<InstallationBootstrapRecoveryRequiredException>(()=>InstallationBootstrap.Provision(root,sid,sid,identity,serviceBinary,helperBinary));

            Assert.True(File.Exists(Path.Combine(root,"HostAgent","policy-install-identity.json")));
            Assert.False(File.Exists(journalPath));
        }
        finally{Directory.Delete(root,true);}
    }
    [Fact]
    public void Existing_unprotected_directory_is_refused_without_changing_permissions_or_files()
    {
        var root=Path.Combine(Path.GetTempPath(),"bootstrap-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(Path.Combine(root,"HostAgent"));
        try
        {
            var sid=WindowsIdentity.GetCurrent().User!;
            Assert.Throws<UnauthorizedAccessException>(()=>InstallationBootstrap.Provision(root,sid,sid));
            Assert.Empty(Directory.GetFiles(Path.Combine(root,"HostAgent")));
        }
        finally{Directory.Delete(root,true);}
    }

    private static (InstallerBinaryIdentity Identity,string ServiceBinary,string HelperBinary) CreateIdentity(string root)
    {
        var serviceBinary=Path.Combine(root,"HostAgent.exe");
        var helperBinary=Path.Combine(root,"HostAgent.Helper.exe");
        File.WriteAllBytes(serviceBinary,[21,22,23]);
        File.WriteAllBytes(helperBinary,[31,32,33]);
        return (new InstallerBinaryIdentity(Guid.NewGuid(),InstalledPolicyIdentityFile.HashBinary(serviceBinary),
            InstalledPolicyIdentityFile.HashBinary(helperBinary)),serviceBinary,helperBinary);
    }
}
