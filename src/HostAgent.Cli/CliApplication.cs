using System.Text.Json;
using System.Security.Principal;
using System.Security.Cryptography;
using HostAgent.Core.Contracts;
using HostAgent.Core.Models.Remediation;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Dashboard;
using HostAgent.Infrastructure.Pipes;
using HostAgent.Infrastructure.Security;
namespace HostAgent.Cli;
public sealed class CliApplication(Func<byte[],CancellationToken,ValueTask<byte[]>> send,
    Func<CancellationToken,ValueTask<string?>> readSecret,Func<string,CancellationToken,ValueTask<string?>> confirm,
    Func<HelperOperationRequest,CancellationToken,ValueTask<OperationApproval>> approve,TextWriter output,string proposalDirectory,
    SecurityIdentifier? directoryIdentity=null,Func<HelperOperationRequest,CancellationToken,ValueTask<string>>? describe=null,
    Func<HelperOperationRequest,ServiceActionReceiptOutcome,HelperResult?,DateTimeOffset,CancellationToken,ValueTask>? serviceReceipt=null)
{
    private Guid? _savedProposal;
    private HelperOperationRequest? _savedRequest;
    private readonly Func<HelperOperationRequest,ServiceActionReceiptOutcome,HelperResult?,DateTimeOffset,CancellationToken,ValueTask>? _serviceReceipt=serviceReceipt;
    public const string Usage="""
        Host Agent V1 local operator CLI (run as administrator except --help)
          --help
          status [--verbose] | incidents | incident <incident-id>
          secret-set <PushoverToken|PushoverUser|HeartbeatUrl>  (server challenge, type SET <name>, then masked prompt; verified readback)
          secret-recover <PushoverToken|PushoverUser|HeartbeatUrl> <original-correlation-guid>  (server challenge, masked readback only)
          configure <Shadow|Confirmation> <on|off> <on|off>  (Pushover, then heartbeat)
          Example: configure Confirmation off off
          Type exactly: APPLY Confirmation off off
          Example: configure Shadow off off
          Type exactly: APPLY Shadow off off
          configure retry-start <policy-generation>  (verify Active generation, start only missing services)
          observe-writer-installation  (read-only registered installation evidence; not activation)
          inspect-policy-fresh <product-guid> <service-sha256> <helper-sha256> --quiescent  (read-only acceptance evidence; external quiescence required)
          inspect-policy-active <product-guid> <service-sha256> <helper-sha256> <expected-generation> --quiescent  (read-only post-configure evidence; external quiescence required)
          inspect-policy-recorded <product-guid> <service-sha256> <helper-sha256> --quiescent  (recorded observation only; independent quiescence required; not authority)
          inspect-policy-upgraded <new-product-guid> <new-service-sha256> <new-helper-sha256> <prior-product-guid> <prior-service-sha256> <prior-helper-sha256> --quiescent  (read-only first-upgrade evidence; external quiescence required)
          network-probes <on|off>  (default off; gateway/1.1.1.1 ICMP and example.com DNS)
          allow-service <alias> <service-name> <comma-separated StartService,StopService,RestartService>
          allow-process <alias> <absolute-executable>
          remove-service <alias> | remove-process <alias>
          propose <incident-id> <StartService|StopService|RestartService> <alias> [request-guid for StartService correlation]
          propose <incident-id> TerminateProcess <alias> <pid> <start-utc-ticks>
          approve-execute <request-guid>  (review and type exact GUID)
          propose-and-review <incident-id> <operation> <alias> [request-guid | pid start-utc-ticks [request-guid]]
          kill-switch <on|off>  (interactive configuration, preserves outbound settings)
        """;
    public static bool IsRecordedEpochInspectionCommand(string[] args, bool serviceResultPipe) =>
        !serviceResultPipe && args.Length == 5 && args[0] == "inspect-policy-recorded" && args[4] == "--quiescent" &&
        Guid.TryParseExact(args[1], "D", out var product) && product != Guid.Empty &&
        IsSha256(args[2]) && IsSha256(args[3]);

    private static bool IsSha256(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    public static int RecordedEpochInspectionExitCode(PolicyDiagnosticEpochResult result) =>
        result.Status == PolicyDiagnosticEpochStatus.StableRecordedCommitmentOnly &&
        result.Format is 2 or 3 && result.RecordCount > 0 && result.Generation > 0 ? 0 : 1;
    public static bool IsUpgradedInspectionCommand(string[] args, bool serviceResultPipe) =>
        !serviceResultPipe && args.Length == 8 && args[0] == "inspect-policy-upgraded" && args[7] == "--quiescent";

    public async ValueTask<int> RunAsync(string[] args,CancellationToken token)
    {
        byte[]? payload=null;
        Guid? expectedExecutionRequestId=null;
        try
        {
            if(args.Length==0||args is ["--help"]){await output.WriteLineAsync(Usage);return 0;}
            if(args[0] is "secret-set" or "secret-recover")return await RunSecretCommandAsync(args,token);
            if(args[0]=="propose-and-review" && args.Length is 4 or 5 or 6 or 7)
            {
                _savedProposal=null;
                var proposed=await RunAsync(["propose",..args.Skip(1)],token);
                if(proposed!=0||_savedProposal is not {} saved)return proposed==0?1:proposed;
                return await RunAsync(["approve-execute",saved.ToString("D")],token);
            }
            switch(args[0])
            {
                case "status" when args is ["status", "--verbose"]:
                    payload=AdminProtocol.Request("status",new{verbose=true});break;
                case "status" or "incidents" when args.Length==1:
                    payload=AdminProtocol.Request(args[0],new{});break;
                case "incident" when args.Length==2:
                    if(!Guid.TryParseExact(args[1],"N",out var incidentId)||incidentId==Guid.Empty)return Invalid();
                    payload=AdminProtocol.Request("incident",new{incidentId=incidentId.ToString("N")});break;
                case "propose" when args.Length is 4 or 5 or 6 or 7:
                    if(!Enum.TryParse<HelperOperation>(args[2],false,out var operation)||!Enum.IsDefined(operation)||operation.ToString()!=args[2])return Invalid();
                    object parameters;
                    if(operation==HelperOperation.TerminateProcess)
                    {
                        if(args.Length is not (6 or 7)||!int.TryParse(args[4],out var pid)||!long.TryParse(args[5],out var ticks))return Invalid();
                        parameters=new{processId=args[3],pid,startTimeUtcTicks=ticks};
                        if(args.Length==7 && (!Guid.TryParseExact(args[6],"D",out var requestId)||requestId==Guid.Empty))return Invalid();
                        if(args.Length==7)payload=AdminProtocol.Request("propose",new{requestId=Guid.ParseExact(args[6],"D"),incidentId=args[1],operation=operation.ToString(),parameters});
                        else payload=AdminProtocol.Request("propose",new{incidentId=args[1],operation=operation.ToString(),parameters});
                    }
                    else
                    {
                        if(args.Length is not (4 or 5))return Invalid();
                        parameters=new{serviceId=args[3]};
                        if(args.Length==5)
                        {
                            if(!Guid.TryParseExact(args[4],"D",out var requestId)||requestId==Guid.Empty)return Invalid();
                            payload=AdminProtocol.Request("propose",new{requestId,incidentId=args[1],operation=operation.ToString(),parameters});
                        }
                        else payload=AdminProtocol.Request("propose",new{incidentId=args[1],operation=operation.ToString(),parameters});
                    }
                    break;
                case "approve-execute" when args.Length==2:
                    if(!Guid.TryParseExact(args[1],"D",out var id)||id==Guid.Empty)return Invalid();
                    expectedExecutionRequestId=id;
                    var root=SecureProposals();
                    var path=Path.Combine(root,id.ToString("D")+".json");
                    HelperProtectedFiles.ValidateExisting(path,Identity());
                    using(var stream=File.OpenRead(path))
                    {
                        if(stream.Length is <=0 or >16384)throw new InvalidDataException();
                        var bytes=new byte[(int)stream.Length];await stream.ReadExactlyAsync(bytes,token);
                        var request=HelperProtocol.ParseRequest(bytes);
                        if(request.RequestId!=id||request.ApprovalId is not null)throw new InvalidDataException();
                        await output.WriteLineAsync(JsonSerializer.Serialize(JsonSerializer.Deserialize<JsonElement>(bytes)));
                        await output.WriteLineAsync("Request SHA-256: "+HelperProtocol.Digest(request));
                        if(describe is not null)await output.WriteLineAsync(await describe(request,token));
                        var answer=await confirm(id.ToString("D"),token);
                        if(answer!=id.ToString("D"))
                        {
                            await ReportNotPerformed(request,token);
                            await output.WriteLineAsync("approval_cancelled");return 1;
                        }
                        OperationApproval approval;
                        try{approval=await approve(request,token);}
                        catch
                        {
                            await ReportNotPerformed(request,token);
                            throw;
                        }
                        payload=AdminProtocol.Request("execute",new{request=JsonSerializer.Deserialize<JsonElement>(
                            HelperProtocol.SerializeRequest(request with{ApprovalId=approval.ApprovalId})),approval});
                    }
                    break;
                default:return Invalid();
            }
            using var result=JsonDocument.Parse(await send(payload,token),new JsonDocumentOptions{MaxDepth=12});
            var response=result.RootElement;
            var ok=response.GetProperty("ok").GetBoolean();
            // A successful transport is not proof that any approved Helper operation succeeded.
            if(args[0]=="approve-execute"&&ok)
            {
                var data=response.GetProperty("data");
                if(expectedExecutionRequestId is not { } expected
                    || data.GetProperty("result").GetString()!=HelperResult.Succeeded.ToString()
                    || data.GetProperty("requestId").GetGuid()!=expected)
                {
                    await output.WriteLineAsync("operation_result_unverified");
                    return 1;
                }
                    if(_savedRequest is { Operation: HelperOperation.StartService or HelperOperation.StopService or HelperOperation.RestartService } serviceRequest
                        && _serviceReceipt is not null)
                    {
                        var helperResult=Enum.Parse<HelperResult>(data.GetProperty("result").GetString()!,false);
                        await _serviceReceipt(serviceRequest,ServiceActionReceiptOutcome.HelperResult,helperResult,DateTimeOffset.UtcNow,token);
                    }
            }
            else if(args[0]=="approve-execute"&&!ok&&_savedRequest is { Operation: HelperOperation.StartService or HelperOperation.StopService or HelperOperation.RestartService } deniedServiceRequest
                &&_serviceReceipt is not null&&response.TryGetProperty("data",out var deniedData)
                &&deniedData.TryGetProperty("result",out var deniedResult)
                &&Enum.TryParse<HelperResult>(deniedResult.GetString(),false,out var helperDenial)
                &&helperDenial==HelperResult.Denied
                &&expectedExecutionRequestId is { } deniedExpected
                &&deniedData.TryGetProperty("requestId",out var deniedRequestId)
                &&deniedRequestId.GetGuid()==deniedExpected)
            {
                await _serviceReceipt(deniedServiceRequest,ServiceActionReceiptOutcome.HelperResult,helperDenial,
                    DateTimeOffset.UtcNow,token);
            }
            if(args[0]=="propose"&&ok)
            {
                var request=HelperProtocol.ParseRequest(JsonSerializer.SerializeToUtf8Bytes(response.GetProperty("data")));
                if(!ProposalMatchesArguments(request,args))
                {
                    await output.WriteLineAsync("proposal_result_unverified");
                    return 1;
                }
                var root=SecureProposals();
                var path=Path.Combine(root,request.RequestId.ToString("D")+".json");
                await using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                await file.WriteAsync(HelperProtocol.SerializeRequest(request),token);file.Flush(true);
                await output.WriteLineAsync("Proposal: "+request.RequestId.ToString("D"));
                _savedProposal=request.RequestId;_savedRequest=request;
            }
            await output.WriteLineAsync(response.GetRawText());
            return ok?0:1;
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){await output.WriteLineAsync("operator_cancelled");return 1;}
        catch{await output.WriteLineAsync("operator_action_failed");return 1;}
        finally{if(payload is not null)CryptographicOperations.ZeroMemory(payload);}
    }
    private async ValueTask<int> RunSecretCommandAsync(string[] args,CancellationToken token)
    {
        byte[]? request=null;byte[]? reply=null;var submitted=false;
        var recover=args[0]=="secret-recover";
        var uncertain=recover?"secret_recovery_indeterminate":"secret_write_indeterminate";
        try
        {
            if(args.Length!=(recover?3:2)||
                !Enum.TryParse<SecretName>(args[1],false,out var name)||!Enum.IsDefined(name)||name.ToString()!=args[1])return Invalid();
            string? original=null;
            if(recover)
            {
                if(!Guid.TryParseExact(args[2],"D",out var id)||id==Guid.Empty||id.ToString("D")!=args[2])return Invalid();
                original=id.ToString("D");
            }
            var operation=recover?"recover":"set";
            var phrase=recover?$"RECOVER {name} {original}":$"SET {name}";
            request=AdminProtocol.Request("secret-command-challenge",new{operation,name=name.ToString(),originalCorrelationId=original});
            reply=await send(request,token);
            string challengeId;
            using(var challenge=JsonDocument.Parse(reply,new JsonDocumentOptions{MaxDepth=4}))
            {
                var response=challenge.RootElement;
                if(!SecretFields(response,"version","ok","code","data")||response.GetProperty("version").GetInt32()!=1)
                {await output.WriteLineAsync("secret_challenge_unavailable");return 1;}
                if(!response.GetProperty("ok").GetBoolean())
                {
                    await output.WriteLineAsync(response.GetProperty("code").GetString()=="secret_activation_required"
                        ?"secret_activation_required":"secret_challenge_unavailable");return 1;
                }
                var data=response.GetProperty("data");
                if(response.GetProperty("code").GetString()!="secret_confirmation_required"||
                    !SecretFields(data,"challengeId","typedConfirmation")||data.GetProperty("typedConfirmation").GetString()!=phrase||
                    !TrySecretGuid(data.GetProperty("challengeId"),out challengeId))
                {await output.WriteLineAsync("secret_challenge_unavailable");return 1;}
            }
            CryptographicOperations.ZeroMemory(request);request=null;
            CryptographicOperations.ZeroMemory(reply);reply=null;
            if(!string.Equals(await confirm(phrase,token),phrase,StringComparison.Ordinal))
            {await output.WriteLineAsync("secret_confirmation_cancelled");return 1;}
            var value=await readSecret(token);
            if(string.IsNullOrWhiteSpace(value)||System.Text.Encoding.UTF8.GetByteCount(value)>4096)
            {await output.WriteLineAsync("secret_input_cancelled");return 1;}
            token.ThrowIfCancellationRequested();
            request=AdminProtocol.Request("secret-command-execute",new{operation,name=name.ToString(),originalCorrelationId=original,
                challengeId,typedConfirmation=phrase,value});
            submitted=true;
            reply=await send(request,token);
            using var result=JsonDocument.Parse(reply,new JsonDocumentOptions{MaxDepth=4});
            var responseRoot=result.RootElement;
            if(!SecretFields(responseRoot,"version","ok","code","data")||responseRoot.GetProperty("version").GetInt32()!=1)
            {await output.WriteLineAsync(uncertain);return 1;}
            var ok=responseRoot.GetProperty("ok").GetBoolean();
            var code=responseRoot.GetProperty("code").GetString();
            var resultData=responseRoot.GetProperty("data");
            string? correlation=null;
            if(resultData.ValueKind!=JsonValueKind.Null)
            {
                if(!SecretFields(resultData,"correlationId")||!TrySecretGuid(resultData.GetProperty("correlationId"),out var resolved)||
                    (recover&&resolved!=original))
                {await output.WriteLineAsync(uncertain);return 1;}
                correlation=resolved;
            }
            var verified=ok&&correlation is not null&&code==(recover?"secret_recovery_verified":"secret_verified");
            if(verified)
            {await output.WriteLineAsync(recover?"secret_recovery_verified":"secret_saved_verified");return 0;}
            // Fixed codes and validated correlation only; never raw server data,
            // credential content or exception details, and never retry a write.
            var outcome=!ok&&code is ("secret_activation_required" or "secret_busy" or "secret_audit_unavailable" or "secret_blocked")
                ?code:!ok&&recover&&code=="secret_recovery_not_verified"&&correlation is not null
                ?"secret_recovery_not_verified":uncertain;
            await output.WriteLineAsync(outcome);
            if(correlation is not null)await output.WriteLineAsync("Correlation: "+correlation);
            return 1;
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested)
        {await output.WriteLineAsync(submitted?uncertain:"operator_cancelled");return 1;}
        catch(Exception)
        {await output.WriteLineAsync(submitted?uncertain:"secret_challenge_unavailable");return 1;}
        finally
        {
            if(request is not null)CryptographicOperations.ZeroMemory(request);
            if(reply is not null)CryptographicOperations.ZeroMemory(reply);
        }
    }

    private static bool SecretFields(JsonElement root,params string[] names)
    {
        if(root.ValueKind!=JsonValueKind.Object)return false;
        var properties=root.EnumerateObject().Select(property=>property.Name).ToArray();
        return properties.Length==names.Length&&properties.Distinct(StringComparer.Ordinal).Count()==names.Length&&
            !properties.Except(names,StringComparer.Ordinal).Any();
    }

    private static bool TrySecretGuid(JsonElement input,out string value)
    {
        value="";
        return input.ValueKind==JsonValueKind.String&&Guid.TryParseExact(input.GetString(),"D",out var id)&&id!=Guid.Empty&&
            (value=id.ToString("D"))==input.GetString();
    }

    private SecurityIdentifier Identity()=>directoryIdentity??new(WellKnownSidType.LocalSystemSid,null);
    private ValueTask ReportNotPerformed(HelperOperationRequest request,CancellationToken token) =>
        request.Operation is HelperOperation.StartService or HelperOperation.StopService or HelperOperation.RestartService
            ? _serviceReceipt?.Invoke(request,ServiceActionReceiptOutcome.NotPerformed,null,DateTimeOffset.UtcNow,token)
                ?? ValueTask.CompletedTask
            : ValueTask.CompletedTask;
    private static bool ProposalMatchesArguments(HelperOperationRequest request,string[] args)
    {
        if(args.Length is not (4 or 5 or 6 or 7)
            || !string.Equals(request.IncidentId,args[1],StringComparison.Ordinal)
            || !Enum.TryParse<HelperOperation>(args[2],false,out var operation)
            || request.Operation!=operation)
            return false;
        if(operation==HelperOperation.TerminateProcess)
        {
            if(args.Length is not (6 or 7)
                || !int.TryParse(args[4],out var pid)
                || !long.TryParse(args[5],out var ticks)
                || request.Parameters is not ProcessParameters process
                || process.ProcessId!=args[3] || process.Pid!=pid || process.StartTimeUtcTicks!=ticks)
                return false;
            return args.Length==6 || (Guid.TryParseExact(args[6],"D",out var processRequestId)
                && processRequestId!=Guid.Empty && request.RequestId==processRequestId);
        }
        return request.Parameters is ServiceParameters service && service.ServiceId==args[3]
            && (args.Length==4 || (args.Length==5 && Guid.TryParseExact(args[4],"D",out var serviceRequestId)
                && serviceRequestId!=Guid.Empty && request.RequestId==serviceRequestId));
    }
    private string SecureProposals()=>HostAgentDataDirectory.EnsureSecure(proposalDirectory,Identity());
    private int Invalid(){output.WriteLine("invalid_usage");output.WriteLine(Usage);return 2;}
}
