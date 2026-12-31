using HostAgent.Core.Contracts;
using HostAgent.Infrastructure.Security;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Pipes;
using HostAgent.Core.Models.Remediation;
using System.Text.Json;
namespace HostAgent.Service;
public sealed class AdminDispatcher(IHostAgentStore store,RemediationCoordinator remediation,ServiceConfiguration configuration,
    AgentRuntimeHealth health)
{
    private readonly SecretCommandWireAdapter? _secretWire;
    private readonly Func<CancellationToken,bool>? _activateSecretAudit;

    internal AdminDispatcher(IHostAgentStore store,RemediationCoordinator remediation,ServiceConfiguration configuration,
        AgentRuntimeHealth health,SecretCommandWireAdapter secretWire,Func<CancellationToken,bool> activateSecretAudit)
        :this(store,remediation,configuration,health)
    {
        _secretWire=secretWire??throw new ArgumentNullException(nameof(secretWire));
        _activateSecretAudit=activateSecretAudit??throw new ArgumentNullException(nameof(activateSecretAudit));
    }

    // Only the AdminPipeServer's authenticated actor overload reaches the secret
    // route. No client-supplied actor or activation claim; no raw legacy writer.
    internal async ValueTask<byte[]> DispatchAuthenticatedAsync(AuthenticatedAdminActor actor,byte[] payload,CancellationToken token)
    {
        try
        {
            if(actor?.Sid is null||token.IsCancellationRequested)return AdminProtocol.Reply(false,"control_request_rejected");
            var command=AdminProtocol.Parse(payload).Command;
            if(command is SecretCommandWire.Challenge or SecretCommandWire.Execute)
            {
                if(_secretWire is null)return AdminProtocol.Reply(false,"secret_activation_required");
                // Only an authenticated challenge may stage the durable receipt.
                // Execute and repeated gate checks remain strictly read-only.
                if(command==SecretCommandWire.Challenge&&(_activateSecretAudit is null||!_activateSecretAudit(token)))
                    return AdminProtocol.Reply(false,"secret_activation_required");
                return await _secretWire.DispatchAsync(actor,payload,token);
            }
            return await DispatchAsync(payload,token);
        }
        catch(Exception){return AdminProtocol.Reply(false,"control_request_rejected");}
    }
    public async ValueTask<byte[]> DispatchAsync(byte[] payload,CancellationToken token)
    {
        try
        {
            var message=AdminProtocol.Parse(payload);var body=message.Body;
            switch(message.Command)
            {
                case "status":
                    if (body.TryGetProperty("verbose", out var verbose) && verbose.GetBoolean())
                        return AdminProtocol.Reply(true,"ready",new{mode=configuration.Mode.ToString(),configuration.ReadOnly,
                            configuration.ConfigurationAvailable,degraded=health.Degraded,configuration.EnablePushover,configuration.EnableHeartbeat,
                            health=health.Snapshot().Select(item=>new{component=item.Component,code=item.Code,degraded=item.Degraded})});
                    return AdminProtocol.Reply(true,"ready",new{mode=configuration.Mode.ToString(),configuration.ReadOnly,
                    configuration.ConfigurationAvailable,degraded=health.Degraded,configuration.EnablePushover,configuration.EnableHeartbeat});
                case "incidents":
                    var heads=await store.ReadIncidentSummariesAsync(20,token);
                    return AdminProtocol.Reply(true,"incidents",heads.Select(x=>new
                        {x.IncidentId,state=x.State.ToString(),x.LatestDiagnosis.DiagnosisId,x.LatestDiagnosis.Confidence,severity=x.LatestDiagnosis.Severity.ToString()}));
                case "incident":
                    var incidentId=body.GetProperty("incidentId").GetString();
                    var selected=await store.ReadIncidentSummaryAsync(incidentId!,token);
                    if(selected is null)return AdminProtocol.Reply(false,"incident_not_found");
                    var diagnosis=selected.LatestDiagnosis;
                    var isBugcheck=diagnosis.ProbableRootCause.Code=="windows_bugcheck"
                        ||diagnosis.ProbableRootCause.Code.StartsWith("bugcheck_",StringComparison.Ordinal);
                    var confidenceScope=isBugcheck
                        ? "Confidence describes stop-code classification only; it does not identify the responsible driver."
                        : "Estimated confidence in the probable root cause.";
                    var automaticRepairReason=isBugcheck
                        ? "The crash event does not identify a faulty driver; automatic driver changes are disabled."
                        : configuration.Mode==OperatingMode.Shadow||configuration.ReadOnly
                            ? "Shadow or read-only mode records recommendations but never executes repairs."
                            : "No unattended repair is mapped to this diagnosis; any action needs an exact approved operation.";
                    return AdminProtocol.Reply(true,"incident",new
                    {
                        incidentId=selected.IncidentId,state=selected.State.ToString(),recurrenceCount=selected.RecurrenceCount,
                        diagnosisId=diagnosis.DiagnosisId,observedAtUtc=diagnosis.ObservedAtUtc,severity=diagnosis.Severity.ToString(),
                        confidence=diagnosis.Confidence,confidenceScope,
                        rootCause=new{code=diagnosis.ProbableRootCause.Code,summary=Limit(diagnosis.ProbableRootCause.Summary,512),
                            subject=diagnosis.ProbableRootCause.Subject is null?null:Limit(diagnosis.ProbableRootCause.Subject,256)},
                        evidenceTruncated=diagnosis.Evidence.Count>16,
                        evidence=diagnosis.Evidence.Take(16).Select(item=>new{evidenceId=item.EvidenceId,source=Limit(item.Source,128),
                            observation=Limit(item.Observation,512),numericValue=item.NumericValue,observedAtUtc=item.ObservedAtUtc}),
                        secondarySymptoms=diagnosis.SecondarySymptoms.Take(32),
                        recommendation=new{code=diagnosis.RecommendedRemediation.RecommendationCode,
                            summary=Limit(diagnosis.RecommendedRemediation.Summary,512)},
                        automaticRepair=new{available=false,reason=automaticRepairReason}
                    });
                case "secret-set":
                case SecretCommandWire.Challenge:
                case SecretCommandWire.Execute:
                    return AdminProtocol.Reply(false,"secret_activation_required");
                case "propose":
                    var incident=await store.ReadIncidentSummaryAsync(body.GetProperty("incidentId").GetString()!,token);
                    if(incident is null)return AdminProtocol.Reply(false,"incident_not_found");
                    var request=AdminProtocol.Proposal(body,incident.LatestDiagnosis.DiagnosisId,incident.LatestDiagnosis.Confidence,
                        incident.LatestDiagnosis.Evidence.Select(x=>x.EvidenceId).ToArray());
                    var proposal=await remediation.ProposeAsync(request,null,token);
                    return AdminProtocol.Reply(proposal.Code is "shadow_proposal" or "confirmation_required" or "read_only",proposal.Code,
                        JsonSerializer.Deserialize<JsonElement>(HelperProtocol.SerializeRequest(request)));
                case "execute":
                    var execution=AdminProtocol.Execution(body);
                    var result=await remediation.ProposeAsync(execution.Request,execution.Approval,token);
                    return AdminProtocol.Reply(result.Result==HelperResult.Succeeded,result.Code,new{result=result.Result.ToString(),result.RequestId});
                default:return AdminProtocol.Reply(false,"control_request_rejected");
            }
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
        catch{return AdminProtocol.Reply(false,"control_request_rejected");}
    }
    private static string Limit(string value,int maximum)=>value.Length<=maximum?value:value[..maximum];
}
