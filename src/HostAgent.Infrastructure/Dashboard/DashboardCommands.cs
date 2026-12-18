using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Remediation;
using HostAgent.Infrastructure.Security;
using System.Diagnostics;
using System.Globalization;
namespace HostAgent.Infrastructure.Dashboard;

public static class DashboardCommands
{
    public static string[] ProposalArguments(DashboardSnapshot snapshot,string incidentId,HelperOperation operation,string alias,
        int? pid=null,long? ticks=null,Guid? requestId=null)
    {
        if(snapshot.Mode!="Confirmation"||snapshot.ReadOnly||snapshot.KillSwitch||!ViewFreshness.IsFresh(snapshot.GeneratedAtUtc,DateTimeOffset.UtcNow))
            throw new UnauthorizedAccessException("desktop_operation_disabled");
        if(!Guid.TryParseExact(incidentId,"N",out var id)||id==Guid.Empty||!Enum.IsDefined(operation)
            ||alias.Length is <1 or >64||!alias.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.'))
            throw new InvalidDataException("desktop_operation_invalid");
        var args=new List<string>{"propose-and-review",id.ToString("N"),operation.ToString(),alias};
        if(operation==HelperOperation.TerminateProcess)
        {
            if(pid is not >0||ticks is not >0||ticks>DateTimeOffset.MaxValue.UtcTicks)throw new InvalidDataException("desktop_process_identity_required");
            args.Add(pid.Value.ToString(CultureInfo.InvariantCulture));args.Add(ticks.Value.ToString(CultureInfo.InvariantCulture));
            if(requestId is { } requestGuid)
            {
                if(requestGuid==Guid.Empty)throw new InvalidDataException("desktop_request_id_required");
                args.Add(requestGuid.ToString("D"));
            }
        }
        else
        {
            if(pid is not null||ticks is not null)throw new InvalidDataException("desktop_operation_invalid");
            if(requestId is not { } serviceRequestId||serviceRequestId==Guid.Empty)
                throw new InvalidDataException("desktop_request_id_required");
            args.Add(serviceRequestId.ToString("D"));
        }
        return args.ToArray();
    }
    public static Process? Propose(DashboardSnapshot snapshot,string incidentId,HelperOperation operation,string alias,
        int? pid=null,long? ticks=null,Guid? requestId=null)
        =>LaunchCli(ProposalArguments(snapshot,incidentId,operation,alias,pid,ticks,requestId));
    public static Process? ProposeWithServiceReceipt(DashboardSnapshot snapshot,string incidentId,HelperOperation operation,string alias,
        Guid requestId,string pipeName)
        =>LaunchCli(ProposeWithServiceReceiptArguments(snapshot,incidentId,operation,alias,requestId,pipeName));
    public static string[] ProposeWithServiceReceiptArguments(DashboardSnapshot snapshot,string incidentId,HelperOperation operation,string alias,
        Guid requestId,string pipeName)
    {
        if(operation is not (HelperOperation.StartService or HelperOperation.StopService or HelperOperation.RestartService)
            ||pipeName.Length is <1 or >200||pipeName.Any(char.IsWhiteSpace))throw new InvalidDataException("desktop_service_receipt_invalid");
        var args=ProposalArguments(snapshot,incidentId,operation,alias,requestId:requestId).ToList();
        args.Add("--result-pipe");args.Add(pipeName);
        return args.ToArray();
    }
    public static Process? BlockRepairs()=>LaunchCli(["kill-switch","on"]);
    public static bool CanReviewServiceRecovery(DashboardSnapshot snapshot,ViewIncident incident,DateTimeOffset now)
        =>snapshot.Mode=="Confirmation"&&!snapshot.ReadOnly&&!snapshot.KillSwitch
            &&ViewFreshness.IsFresh(snapshot.GeneratedAtUtc,now)&&ViewFreshness.IsFresh(incident.AtUtc,now)
            &&incident.Code=="service_crash"&&incident.Confidence is >=80 and <=100
            &&incident.State is ("Detected" or "Active" or "Acknowledged")
            &&Guid.TryParseExact(incident.Id,"N",out var id)&&id!=Guid.Empty
            &&incident.AffectedService is {Length:>0 and <=128} service
            &&service.All(c=>char.IsAsciiLetterOrDigit(c)||c is '.' or '-' or '_');

    public static string[] ServiceRecoveryArguments(string incidentId, string serviceName, Guid requestId)
    {
        if (!Guid.TryParseExact(incidentId, "N", out var incident) || incident == Guid.Empty
            || requestId == Guid.Empty || serviceName.Length is < 1 or > 128
            || !serviceName.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            throw new InvalidDataException("desktop_service_recovery_invalid");
        return ["review-service-crash", incidentId, serviceName, requestId.ToString("D")];
    }

    public static Process? ReviewServiceRecovery(DashboardSnapshot snapshot,ViewIncident incident, Guid requestId)
    {
        if(!CanReviewServiceRecovery(snapshot,incident,DateTimeOffset.UtcNow))
            throw new UnauthorizedAccessException("desktop_service_recovery_disabled");
        return LaunchCli(ServiceRecoveryArguments(incident.Id,incident.AffectedService!,requestId));
    }

    public static Process? ConfigureNetworkProbes(bool enabled)=>LaunchCli(["network-probes",enabled?"on":"off"]);
    private static Process? LaunchCli(string[] args)
    {
        var root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"HostAgent");
        InstallationTreeSecurity.Validate(root,["S-1-5-18","S-1-5-32-544","S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"]);
        var path=Path.Combine(root,"Cli","HostAgent.Cli.exe");
        if(!File.Exists(path))throw new InvalidDataException("desktop_installed_cli_required");
        var start=new ProcessStartInfo(path){UseShellExecute=true,Verb="runas",WorkingDirectory=Path.GetDirectoryName(path)!};
        // All values are already restricted to ASCII non-whitespace tokens, no shell is started.
        start.Arguments=string.Join(" ",args);
        return Process.Start(start);
    }
}
