using System.Security.Principal;
using System.ServiceProcess;
using System.Globalization;
using System.Text.Json;
using HostAgent.Cli;
using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Remediation;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Dashboard;
using HostAgent.Infrastructure.Security;
using HostAgent.Infrastructure.Storage;

string? serviceResultPipe=null;
if(args.Length>=2&&args[^2]=="--result-pipe")
{
    serviceResultPipe=args[^1];args=args[..^2];
    if(serviceResultPipe.Length is <1 or >180||!serviceResultPipe.StartsWith("HostAgent.Result.",StringComparison.Ordinal)
        ||!serviceResultPipe.All(c=>char.IsAsciiLetterOrDigit(c)||c is '.' or '-'))return 2;
}
if(args.Length==0||args is ["--help"]){Console.WriteLine(CliApplication.Usage);return 0;}
using var identity=WindowsIdentity.GetCurrent();
if(args.Length > 0 && args[0] == "--installer-bootstrap")
{
    if(!identity.IsSystem){Console.Error.WriteLine("installer_requires_system");return 1;}
    if(args.Length != 4 || !InstallationBootstrap.TryParseProductCodeToken(args[1], out var productCode) ||
        !Guid.TryParseExact(args[2], "D", out var bootstrapOperationId) || bootstrapOperationId == Guid.Empty)
    { Console.Error.WriteLine("installer_product_identity_invalid"); return 1; }
    if(!InstallationBootstrap.TryParseInitialModeToken(args[3], out var initialMode))
    { Console.Error.WriteLine("installer_initial_mode_invalid"); return 1; }
    try
    {
        var monitor=(SecurityIdentifier)new NTAccount("NT SERVICE","HostAgent").Translate(typeof(SecurityIdentifier));
        var serviceBinaryPath = InstalledPolicyIdentityFile.ReadServiceBinaryPath("HostAgent")
            ?? throw new InvalidDataException("installer_service_binary_unavailable");
        var helperBinaryPath = InstalledPolicyIdentityFile.ReadServiceBinaryPath("HostAgent.Helper")
            ?? throw new InvalidDataException("installer_helper_binary_unavailable");
        var installedIdentity = new InstallerBinaryIdentity(productCode,
            InstalledPolicyIdentityFile.HashBinary(serviceBinaryPath),
            InstalledPolicyIdentityFile.HashBinary(helperBinaryPath));
        InstallationBootstrap.Provision(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            monitor, identity.User!, installedIdentity, serviceBinaryPath, helperBinaryPath, bootstrapOperationId, initialMode);
        return 0;
    }
    catch(InstallationBootstrapRecoveryRequiredException error)
    {Console.Error.WriteLine("installer_bootstrap_recovery_required:"+error.Reason);return 1;}
    catch{Console.Error.WriteLine("installer_bootstrap_failed");return 1;}
}
if(args.Length > 0 && args[0] == "--installer-rollback")
{
    if(!identity.IsSystem){Console.Error.WriteLine("installer_requires_system");return 1;}
    if(args.Length != 3 || !InstallationBootstrap.TryParseProductCodeToken(args[1], out var rollbackProductCode) ||
        !Guid.TryParseExact(args[2], "D", out var rollbackOperationId) || rollbackOperationId == Guid.Empty)
    { Console.Error.WriteLine("installer_product_identity_invalid"); return 1; }
    try
    {
        var monitor=(SecurityIdentifier)new NTAccount("NT SERVICE","HostAgent").Translate(typeof(SecurityIdentifier));
        var serviceBinaryPath = InstalledPolicyIdentityFile.ReadServiceBinaryPath("HostAgent")
            ?? throw new InvalidDataException("installer_service_binary_unavailable");
        var helperBinaryPath = InstalledPolicyIdentityFile.ReadServiceBinaryPath("HostAgent.Helper")
            ?? throw new InvalidDataException("installer_helper_binary_unavailable");
        var targetIdentity = new InstallerBinaryIdentity(rollbackProductCode,
            InstalledPolicyIdentityFile.HashBinary(serviceBinaryPath),
            InstalledPolicyIdentityFile.HashBinary(helperBinaryPath));
        FreshInstallBootstrapProof.Invalidate(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),identity.User!,rollbackOperationId);
        InstallationBootstrap.RollbackUpgrade(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            monitor, identity.User!, targetIdentity, rollbackOperationId, serviceBinaryPath, helperBinaryPath);
        return 0;
    }
    catch{Console.Error.WriteLine("installer_rollback_failed");return 1;}
}
if(!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
{Console.Error.WriteLine(CliAccessMessages.AdministratorRequired);return 1;}
try
{
    if(args[0]=="observe-fresh-installation")
    {
        if(serviceResultPipe is not null||args.Length!=1){Console.Error.WriteLine("invalid_usage");return 2;}
        if(!SecretFreshInstallPreflight.ProvesFreshInstall()){Console.Error.WriteLine("fresh_install_unverified");return 1;}
        Console.WriteLine(JsonSerializer.Serialize(new{status="fresh_install_observed"}));return 0;
    }
    if(args[0]=="observe-writer-upgrade")
    {
        if(serviceResultPipe is not null||args.Length!=2||!Version.TryParse(args[1],out var target)||target.Build<0||target.Revision!=-1||target.ToString(3)!=args[1]){Console.Error.WriteLine("invalid_usage");return 2;}
        var result=SecretRegisteredWriterObserver.ObserveUpgrade(target,out var reason);
        if(result is null){Console.Error.WriteLine("registered_upgrade_unverified:"+reason);return 1;}
        var observed=result.Installation;
        Console.WriteLine(JsonSerializer.Serialize(new{status="registered_writer_observed",activationRoute=result.Route,productCode=observed.ProductCode.ToString("D"),
            productVersion=observed.ProductVersion.ToString(3),serviceSha256=observed.ServiceSha256,helperSha256=observed.HelperSha256,
            installOperationId=observed.InstallOperationId.ToString("D"),installPurpose=observed.InstallPurpose.ToString(),
            installerPreflightAtUtc=observed.InstallerPreflightAtUtc.ToString("O",CultureInfo.InvariantCulture),priorOperationId=observed.PriorOperationId?.ToString("D")}));
        return 0;
    }
    if(args[0]=="observe-writer-installation")
    {
        if(serviceResultPipe is not null||args.Length!=1){Console.Error.WriteLine("invalid_usage");return 2;}
        var observed=SecretRegisteredWriterObserver.Observe();
        if(observed is null){Console.Error.WriteLine("registered_writer_unverified");return 1;}
        Console.WriteLine(JsonSerializer.Serialize(new{status="registered_writer_observed",productCode=observed.ProductCode.ToString("D"),
            productVersion=observed.ProductVersion.ToString(3),serviceSha256=observed.ServiceSha256,helperSha256=observed.HelperSha256,
            installOperationId=observed.InstallOperationId.ToString("D"),installPurpose=observed.InstallPurpose.ToString(),
            installerPreflightAtUtc=observed.InstallerPreflightAtUtc.ToString("O",System.Globalization.CultureInfo.InvariantCulture),
            priorOperationId=observed.PriorOperationId?.ToString("D")}));
        return 0;
    }
    if(args[0]=="inspect-policy-recorded")
    {
        if(!CliApplication.IsRecordedEpochInspectionCommand(args,serviceResultPipe is not null))
        { Console.Error.WriteLine("invalid_usage"); return 2; }
        var result=PolicyDiagnosticInspection.InspectRecordedEpoch(args[1],args[2],args[3],operatorQuiescenceDeclared:true);
        Console.WriteLine(JsonSerializer.Serialize(result));
        return CliApplication.RecordedEpochInspectionExitCode(result);
    }
    var sid=(SecurityIdentifier)new NTAccount("NT SERVICE","HostAgent").Translate(typeof(SecurityIdentifier));
    var system=new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null);
    var programData=Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    if(args[0]=="inspect-policy-fresh")
    {
        if(serviceResultPipe is not null || args.Length != 5 || args[4] != "--quiescent")
        { Console.Error.WriteLine("invalid_usage"); return 2; }
        var result=PolicyDiagnosticInspection.InspectFresh(args[1],args[2],args[3],operatorQuiescenceDeclared:true);
        Console.WriteLine(JsonSerializer.Serialize(result));
        return result.Status == PolicyDiagnosticInspectionStatus.StableFreshContentOnly ? 0 : 1;
    }
    if(args[0]=="inspect-policy-active")
    {
        if(serviceResultPipe is not null || args.Length != 6 || args[5] != "--quiescent" ||
            !ulong.TryParse(args[4],NumberStyles.None,CultureInfo.InvariantCulture,out var expectedGeneration) ||
            expectedGeneration < 2 || expectedGeneration.ToString(CultureInfo.InvariantCulture) != args[4])
        { Console.Error.WriteLine("invalid_usage"); return 2; }
        var result=PolicyDiagnosticInspection.InspectActive(args[1],args[2],args[3],expectedGeneration,
            operatorQuiescenceDeclared:true);
        Console.WriteLine(JsonSerializer.Serialize(result));
        return result.Status == PolicyDiagnosticInspectionStatus.StableActiveContentOnly ? 0 : 1;
    }
    if(args[0]=="inspect-policy-upgraded")
    {
        if(!CliApplication.IsUpgradedInspectionCommand(args,serviceResultPipe is not null))
        { Console.Error.WriteLine("invalid_usage"); return 2; }
        var result=PolicyDiagnosticInspection.InspectUpgraded(args[1],args[2],args[3],args[4],args[5],args[6],
            operatorQuiescenceDeclared:true);
        Console.WriteLine(JsonSerializer.Serialize(result));
        return result.Status == PolicyDiagnosticInspectionStatus.StableUpgradedContentOnly ? 0 : 1;
    }
    if(args[0]=="configure")
    {
        ulong requestedGeneration=0;
        var retryStart=args.Length==3&&args[1]=="retry-start"&&
            ulong.TryParse(args[2],NumberStyles.None,CultureInfo.InvariantCulture,out requestedGeneration)&&
            requestedGeneration>0&&requestedGeneration.ToString(CultureInfo.InvariantCulture)==args[2];
        if(!retryStart&&!OperatorConfiguration.IsValidConfigurationCommand(args))
        {Console.Error.WriteLine("invalid_usage");Console.Error.WriteLine(CliApplication.Usage);return 2;}
        var exactConfirmation=retryStart?$"RETRY START {args[2]}":$"APPLY {args[1]} {args[2]} {args[3]}";
        Console.WriteLine(retryStart
            ? "This verifies the committed policy generation and starts only stopped Host Agent services, Helper before Service."
            : "This stops both Host Agent services, commits the journaled policy, and starts Helper before Service.");
        Console.WriteLine("Type exactly: "+exactConfirmation);
        var accepted=string.Equals(Console.ReadLine(),exactConfirmation,StringComparison.Ordinal);
        var lifecycle=ProductServiceLifecycle.Native();
        var workflow=new ConfigurationWorkflow(_=>accepted,
            ()=>OperatorConfiguration.TryEnterTransaction(programData,sid),
            (acceptedStop,confirmedStop)=>lifecycle.StopRunningAsync(acceptedStop,confirmedStop,CancellationToken.None).GetAwaiter().GetResult(),
            command=>OperatorConfiguration.Apply(programData,sid,system,identity.User!.Value,command),
            ()=>OperatorConfiguration.ReadActivePolicyGeneration(programData,sid),
            ()=>lifecycle.RunAsync(start:true,CancellationToken.None).GetAwaiter().GetResult(),
            lifecycle.DescribeStates,
            lifecycle.CaptureRunningServices,
            running=>lifecycle.RestorePreviouslyRunningAsync(running,CancellationToken.None).GetAwaiter().GetResult(),
            ()=>lifecycle.StartMissingAsync(CancellationToken.None).GetAwaiter().GetResult());
        var result=retryStart?workflow.RetryStart(args,requestedGeneration):workflow.Run(args);
        Console.WriteLine("configuration_"+result.ToString().ToLowerInvariant());
        if(workflow.LastPolicyGeneration is { } generation) Console.WriteLine("policy_generation="+generation);
        if(workflow.LastFailure is { } failure) Console.WriteLine("failure_type="+failure);
        if(workflow.LastServiceStates is { } serviceStates) Console.WriteLine("service_states="+serviceStates);
        return result is ConfigurationWorkflowStatus.Applied or ConfigurationWorkflowStatus.NoChange or
            ConfigurationWorkflowStatus.ServicesStartedForCommittedPolicy?0:1;
    }
    var client=new AdminPipeClient("HostAgent.Admin.v1",sid,TimeSpan.FromSeconds(30));
    using var cancellation=new CancellationTokenSource();
    Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;cancellation.Cancel();};
    if(OperatorConfiguration.IsPolicyMutationCommand(args))
    {
        Console.Error.WriteLine("policy_configuration_changes_unavailable");
        return 1;
    }
    string? recoveryService=null;
    string? recoveryDiagnosis=null;
    Guid? recoveryRequestId=null;
    async ValueTask<string> CheckGuidedRecovery(string incidentId,string serviceName,CancellationToken token)
    {
        using var reply=JsonDocument.Parse(await client.SendAsync(AdminProtocol.Request("incident",new{incidentId}),token));
        var root=reply.RootElement;
        if(!root.GetProperty("ok").GetBoolean())throw new UnauthorizedAccessException("incident_not_actionable");
        var data=root.GetProperty("data");
        var cause=data.GetProperty("rootCause");
        var now=DateTimeOffset.UtcNow;
        if(cause.GetProperty("code").GetString()!="service_crash"||
            !string.Equals(cause.GetProperty("subject").GetString(),serviceName,StringComparison.OrdinalIgnoreCase)||
            data.GetProperty("state").GetString() is not ("Detected" or "Active" or "Acknowledged")||
            data.GetProperty("confidence").GetInt32() is <80 or >100||
            !ViewFreshness.IsFresh(data.GetProperty("observedAtUtc").GetDateTimeOffset(),now))
            throw new UnauthorizedAccessException("incident_not_actionable");
        var sources=data.GetProperty("evidence").EnumerateArray()
            .Where(item=>ViewFreshness.IsFresh(item.GetProperty("observedAtUtc").GetDateTimeOffset(),now))
            .Select(item=>item.GetProperty("source").GetString()).ToArray();
        if(!sources.Contains("eventlog.service-crash")||!sources.Contains("service.state_change"))
            throw new UnauthorizedAccessException("service_crash_not_corroborated");
        using var service=new ServiceController(serviceName);
        if(service.Status!=ServiceControllerStatus.Stopped)
            throw new UnauthorizedAccessException("service_is_no_longer_stopped");
        return data.GetProperty("diagnosisId").GetString()!;
    }

    if(args[0]=="review-service-crash" && args.Length is 3 or 4)
    {
        var incidentId=args[1];
        var serviceName=args[2];
        if(args.Length==4)
        {
            if(!Guid.TryParseExact(args[3],"D",out var parsedRequestId)||parsedRequestId==Guid.Empty)return 2;
            recoveryRequestId=parsedRequestId;
        }
        if(!Guid.TryParseExact(incidentId,"N",out var id)||id==Guid.Empty||
            serviceName.Length is <1 or >128||
            !serviceName.All(c=>char.IsAsciiLetterOrDigit(c)||c is '.' or '-' or '_'))
            return 2;
        recoveryDiagnosis=await CheckGuidedRecovery(incidentId,serviceName,cancellation.Token);
        var directory=HostAgentDataDirectory.EnsureSecure(Path.Combine(programData,"HostAgent.Helper"),system);
        var path=Path.Combine(directory,"helper.json");
        HelperProtectedFiles.ValidateExisting(path,system);
        var config=HelperConfiguration.LoadSafe(path);
        if(!config.ConfigurationAvailable||config.ReadOnly||config.Shadow||config.KillSwitch)
            throw new UnauthorizedAccessException("approval_disabled");
        var registration=config.Services.SingleOrDefault(item=>
            item.ServiceName.Equals(serviceName,StringComparison.OrdinalIgnoreCase)&&
            item.EnabledOperations.Contains(HelperOperation.StartService));
        if(registration is null){Console.Error.WriteLine("service_start_not_registered");return 1;}
        recoveryService=serviceName;
        args=recoveryRequestId is { } requestId
            ? ["propose-and-review",incidentId,nameof(HelperOperation.StartService),registration.Id,requestId.ToString("D")]
            : ["propose-and-review",incidentId,nameof(HelperOperation.StartService),registration.Id];
    }

    void CheckRecoveryBinding(HelperOperationRequest request,OperationBinding binding)
    {
        if(recoveryService is not null && (request.Operation!=HelperOperation.StartService||
            request.DiagnosisId!=recoveryDiagnosis||
            (recoveryRequestId is { } expectedRequestId && request.RequestId!=expectedRequestId)||
            !string.Equals(binding.ServiceName,recoveryService,StringComparison.OrdinalIgnoreCase)))
            throw new UnauthorizedAccessException("service_recovery_target_changed");
    }

    HostAgent.Core.Models.Remediation.ApprovedTarget? displayedTarget=null;
    HostAgent.Core.Models.Remediation.ApprovedTarget? approvedTarget=null;
    Guid? displayedRequestId=null;
    Guid? approvedRequestId=null;
    async ValueTask<HostAgent.Core.Models.Remediation.OperationApproval> Approve(HostAgent.Core.Models.Remediation.HelperOperationRequest request,CancellationToken token)
    {
        var directory=HostAgentDataDirectory.EnsureSecure(Path.Combine(programData,"HostAgent.Helper"),system);
        var configurationPath=Path.Combine(directory,"helper.json");var database=Path.Combine(directory,"helper-journal.db");
        foreach(var path in new[]{configurationPath,database,database+"-wal",database+"-shm",database+"-journal"})HelperProtectedFiles.ValidateExisting(path,system);
        var config=HelperConfiguration.LoadSafe(configurationPath);
        if(!config.ConfigurationAvailable||config.ReadOnly||config.Shadow||config.KillSwitch||File.Exists(Path.Combine(directory,"disable-remediation"))||
            new HelperAllowlist(config.Services,config.Processes).Resolve(request) is null)throw new UnauthorizedAccessException("approval_disabled");
        var binding=new HelperAllowlist(config.Services,config.Processes).Resolve(request)!;
        CheckRecoveryBinding(request,binding);
        if(recoveryService is not null && recoveryDiagnosis!=await CheckGuidedRecovery(request.IncidentId,recoveryService,token))
            throw new UnauthorizedAccessException("service_recovery_evidence_changed");
        if(displayedTarget is null||displayedRequestId!=request.RequestId)throw new InvalidDataException("approval_target_not_displayed");
        var currentTarget=new HostAgent.Core.Models.Remediation.ApprovedTarget(binding.ServiceName,binding.ExecutablePath,binding.Sha256);
        if(request.Operation is HelperOperation.StartService or HelperOperation.StopService or HelperOperation.RestartService)
            currentTarget=HelperAllowlist.RequireDisplayedServiceTargetMatch(request,binding,displayedTarget);
        await using var journal=new SqliteHelperJournal(database,config.ApproverSids);
        var approval=await new ApprovalIssuer(journal,identity.User!.Value,TimeProvider.System).CreateAsync(request,displayedTarget,
            currentTarget,token);
        approvedTarget=currentTarget;
        approvedRequestId=request.RequestId;
        return approval;
    }
    ValueTask<string?> Confirm(string requestId,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(Console.IsInputRedirected)throw new InvalidOperationException("interactive_confirmation_required");
        Console.Write("Approve this exact operation by typing "+requestId+": ");
        return ValueTask.FromResult(Console.ReadLine());
    }
    ValueTask<string> Describe(HostAgent.Core.Models.Remediation.HelperOperationRequest request,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var directory=HostAgentDataDirectory.EnsureSecure(Path.Combine(programData,"HostAgent.Helper"),system);
        var path=Path.Combine(directory,"helper.json");HelperProtectedFiles.ValidateExisting(path,system);
        var config=HelperConfiguration.LoadSafe(path);
        if(!config.ConfigurationAvailable)throw new InvalidDataException("configuration_unavailable");
        var binding=new HelperAllowlist(config.Services,config.Processes).Resolve(request)??throw new InvalidDataException("target_not_registered");
        CheckRecoveryBinding(request,binding);
        displayedTarget=new(binding.ServiceName,binding.ExecutablePath,binding.Sha256);displayedRequestId=request.RequestId;
        return ValueTask.FromResult("Resolved local target: "+System.Text.Json.JsonSerializer.Serialize(binding));
    }
    async ValueTask PublishServiceReceipt(HelperOperationRequest request,ServiceActionReceiptOutcome outcome,
        HelperResult? result,DateTimeOffset recordedAt,CancellationToken token)
    {
        var target=outcome==ServiceActionReceiptOutcome.NotPerformed
            ? displayedRequestId==request.RequestId?displayedTarget:null
            : approvedRequestId==request.RequestId?approvedTarget:null;
        if(serviceResultPipe is null||request.Parameters is not ServiceParameters service||request.RequestId==Guid.Empty
            ||target?.ServiceName is not { Length: > 0 } canonicalServiceName)return;
        var receipt=new ServiceActionReceipt(ServiceActionReceipt.CurrentSchemaVersion,request.RequestId,request.Operation,
            service.ServiceId,canonicalServiceName,request.RequestId,outcome,result,recordedAt,
            outcome==ServiceActionReceiptOutcome.HelperResult?recordedAt:null);
        await ServiceActionReceiptClient.SendAsync(serviceResultPipe,receipt,token);
    }
    var app=new CliApplication(client.SendAsync,ReadSecret,Confirm,Approve,Console.Out,Path.Combine(programData,"HostAgent.Operator"),
        describe:Describe,serviceReceipt:PublishServiceReceipt);
    return await app.RunAsync(args,cancellation.Token);
}
catch{Console.Error.WriteLine("operator_startup_failed");return 1;}

static async ValueTask<string?> ReadSecret(CancellationToken token)
{
    if(Console.IsInputRedirected)throw new InvalidOperationException("interactive_secret_required");
    Console.Write("Secret (masked; Esc cancels): ");var buffer=new char[4096];var count=0;
    try
    {
        while(true)
        {
            token.ThrowIfCancellationRequested();
            if(!Console.KeyAvailable){await Task.Delay(50,token);continue;}
            var key=Console.ReadKey(intercept:true);
            if(key.Key==ConsoleKey.Escape){Console.WriteLine();return null;}
            if(key.Key==ConsoleKey.Enter){Console.WriteLine();return new string(buffer,0,count);}
            if(key.Key==ConsoleKey.Backspace){if(count>0){buffer[--count]='\0';Console.Write("\b \b");}continue;}
            if(!char.IsControl(key.KeyChar)&&count<buffer.Length){buffer[count++]=key.KeyChar;Console.Write('*');}
        }
    }
    finally{Array.Clear(buffer);}
}
