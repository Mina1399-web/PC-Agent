using System.Text.Json;
using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Incidents;
using HostAgent.Core.Models.Remediation;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Dashboard;
using HostAgent.Infrastructure.Pipes;
using Xunit;
namespace HostAgent.Infrastructure.Tests;

public sealed class DashboardDesktopTests
{
    [Fact]
    public void Typed_operator_arguments_bind_exact_incident_alias_pid_and_start_time_without_shell_text()
    {
        var id=Guid.NewGuid().ToString("N");var view=Sample with{Mode="Confirmation",ReadOnly=false};
        var requestId=Guid.Parse("d12f46a7-b934-4aa1-813f-40bbff445a68");
        Assert.Equal(new[]{"propose-and-review",id,"RestartService","registered",requestId.ToString("D")},DashboardCommands.ProposalArguments(view,id,HostAgent.Core.Models.Remediation.HelperOperation.RestartService,"registered",requestId:requestId));
        Assert.Equal(new[]{"propose-and-review",id,"TerminateProcess","registered","42","100"},DashboardCommands.ProposalArguments(view,id,HostAgent.Core.Models.Remediation.HelperOperation.TerminateProcess,"registered",42,100));
        Assert.Equal(new[]{"propose-and-review",id,"TerminateProcess","registered","42","100",requestId.ToString("D")},DashboardCommands.ProposalArguments(view,id,HostAgent.Core.Models.Remediation.HelperOperation.TerminateProcess,"registered",42,100,requestId));
        Assert.Equal(new[]{"review-service-crash",id,"HostAgent",requestId.ToString("D")},DashboardCommands.ServiceRecoveryArguments(id,"HostAgent",requestId));
        Assert.ThrowsAny<Exception>(()=>DashboardCommands.ServiceRecoveryArguments(id,"HostAgent",Guid.Empty));
        Assert.ThrowsAny<Exception>(()=>DashboardCommands.ProposalArguments(Sample,id,HostAgent.Core.Models.Remediation.HelperOperation.RestartService,"registered"));
        foreach(var alias in new[]{"bad alias","x;calc","..\\other",""})Assert.ThrowsAny<Exception>(()=>DashboardCommands.ProposalArguments(view,id,HostAgent.Core.Models.Remediation.HelperOperation.RestartService,alias));
        Assert.ThrowsAny<Exception>(()=>DashboardCommands.ProposalArguments(view,"invalid",HostAgent.Core.Models.Remediation.HelperOperation.RestartService,"registered"));
        Assert.ThrowsAny<Exception>(()=>DashboardCommands.ProposalArguments(view,id,HostAgent.Core.Models.Remediation.HelperOperation.TerminateProcess,"registered",42,null));
        Assert.ThrowsAny<Exception>(()=>DashboardCommands.ProposalArguments(view,id,HostAgent.Core.Models.Remediation.HelperOperation.TerminateProcess,"registered",42,100,Guid.Empty));
        Assert.Equal(new[]{"propose-and-review",id,"RestartService","registered",requestId.ToString("D")},
            DashboardCommands.ProposalArguments(view,id,HostAgent.Core.Models.Remediation.HelperOperation.RestartService,"registered",requestId:requestId));
        Assert.Equal(new[]{"propose-and-review",id,"StartService","registered",requestId.ToString("D"),"--result-pipe","HostAgent.Result.fixture"},
            DashboardCommands.ProposeWithServiceReceiptArguments(view,id,HelperOperation.StartService,"registered",requestId,"HostAgent.Result.fixture"));
        Assert.ThrowsAny<Exception>(()=>DashboardCommands.ProposalArguments(view,id,HelperOperation.StopService,"registered",requestId:Guid.Empty));
        Assert.ThrowsAny<Exception>(()=>DashboardCommands.ProposalArguments(view,id,HelperOperation.StopService,"registered"));
    }

    [Theory]
    [InlineData(HelperOperation.StartService)]
    [InlineData(HelperOperation.StopService)]
    [InlineData(HelperOperation.RestartService)]
    public void Service_receipt_arguments_preserve_and_require_the_exact_request_id(HelperOperation operation)
    {
        var id=Guid.NewGuid().ToString("N");var requestId=Guid.NewGuid();var view=Sample with{Mode="Confirmation",ReadOnly=false};
        Assert.Equal(new[]{"propose-and-review",id,operation.ToString(),"registered",requestId.ToString("D"),
                "--result-pipe","HostAgent.Result.fixture"},
            DashboardCommands.ProposeWithServiceReceiptArguments(view,id,operation,"registered",requestId,"HostAgent.Result.fixture"));
        Assert.ThrowsAny<Exception>(()=>DashboardCommands.ProposeWithServiceReceiptArguments(view,id,operation,"registered",Guid.Empty,"HostAgent.Result.fixture"));
        Assert.ThrowsAny<Exception>(()=>DashboardCommands.ProposalArguments(view,id,operation,"registered"));
    }

    [Fact]
    public void Incident_readback_protocol_requires_a_correlated_start_service_action()
    {
        var id = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        ServiceRecoveryReadback Readback(Guid requestId, HelperOperation operation) => new(
            requestId, operation, id, "HostAgent", now.AddSeconds(-2), now.AddSeconds(-1), true, true,
            ServiceRecoveryReadback.ServiceControllerSource);

        var valid = ViewProtocol.Request("incident", new { incidentId = id,
            serviceRecoveryReadback = Readback(Guid.NewGuid(), HelperOperation.StartService) });
        Assert.Equal("incident", ViewProtocol.Parse(valid).Command);
        Assert.Throws<InvalidDataException>(() => ViewProtocol.Request("incident", new { incidentId = id,
            serviceRecoveryReadback = Readback(Guid.Empty, HelperOperation.StartService) }));
        Assert.Throws<InvalidDataException>(() => ViewProtocol.Request("incident", new { incidentId = id,
            serviceRecoveryReadback = Readback(Guid.NewGuid(), HelperOperation.RestartService) }));
    }
    private static DashboardSnapshot Sample=>new(DateTimeOffset.UtcNow,"Shadow",true,false,null,null,null,[],[],[],null,[],[],[],[]);
    [Fact]
    public async Task Refresh_uses_only_read_pipe_and_clears_old_view_when_service_disappears()
    {
        var available=true;var calls=0;
        var controller=new DashboardController((bytes,_)=>
        {calls++;Assert.Equal("overview",ViewProtocol.Parse(bytes).Command);return ValueTask.FromResult(available?AdminProtocol.Reply(true,"overview",Sample):AdminProtocol.Reply(false,"view_unavailable"));});
        await controller.RefreshAsync(default);Assert.NotNull(controller.Snapshot);Assert.Equal("connected",controller.State);
        available=false;await controller.RefreshAsync(default);Assert.Null(controller.Snapshot);Assert.Equal("disconnected",controller.State);Assert.Equal(2,calls);
    }
    [Fact]
    public void Process_proposal_preserves_the_desktop_request_id_through_admin_protocol()
    {
        var incidentId=Guid.NewGuid().ToString("N");var requestId=Guid.NewGuid();
        var bytes=AdminProtocol.Request("propose",new{requestId,incidentId,operation="TerminateProcess",
            parameters=new{processId="registered",pid=42,startTimeUtcTicks=100L}});
        var message=AdminProtocol.Parse(bytes);
        var request=AdminProtocol.Proposal(message.Body,"diagnosis",90,["evidence"]);
        Assert.Equal(requestId,request.RequestId);
        Assert.Equal(HostAgent.Core.Models.Remediation.HelperOperation.TerminateProcess,request.Operation);
        Assert.ThrowsAny<Exception>(()=>AdminProtocol.Request("propose",new{requestId=Guid.Empty,incidentId,operation="TerminateProcess",
            parameters=new{processId="registered",pid=42,startTimeUtcTicks=100L}}));
    }

    [Theory]
    [InlineData(HelperOperation.StartService)]
    [InlineData(HelperOperation.StopService)]
    [InlineData(HelperOperation.RestartService)]
    public void Typed_service_proposal_preserves_nonempty_desktop_request_id(HelperOperation operation)
    {
        var incidentId=Guid.NewGuid().ToString("N");var requestId=Guid.NewGuid();
        var bytes=AdminProtocol.Request("propose",new{requestId,incidentId,operation=operation.ToString(),
            parameters=new{serviceId="registered"}});
        var message=AdminProtocol.Parse(bytes);
        var request=AdminProtocol.Proposal(message.Body,"diagnosis",90,["evidence"]);
        Assert.Equal(requestId,request.RequestId);
        Assert.Equal(operation,request.Operation);
        Assert.Equal("registered",Assert.IsType<HostAgent.Core.Models.Remediation.ServiceParameters>(request.Parameters).ServiceId);

        Assert.ThrowsAny<Exception>(()=>AdminProtocol.Request("propose",new{requestId=Guid.Empty,incidentId,
            operation=operation.ToString(),parameters=new{serviceId="registered"}}));
    }
    [Fact]
    public async Task Stale_view_is_visibly_marked_and_bad_envelope_is_not_accepted()
    {
        var controller=new DashboardController((_,_)=>ValueTask.FromResult(AdminProtocol.Reply(true,"overview",Sample with{GeneratedAtUtc=DateTimeOffset.UtcNow.AddHours(-1)})));
        await controller.RefreshAsync(default);Assert.Equal("stale",controller.State);Assert.Null(controller.Snapshot);
        controller=new((_,_)=>ValueTask.FromResult("{\"ok\":true,\"data\":{}}"u8.ToArray()));
        await controller.RefreshAsync(default);Assert.Equal("disconnected",controller.State);Assert.Null(controller.Snapshot);
    }
    [Fact]
    public void Redacted_export_contains_only_versioned_numeric_evidence_and_no_environment_details()
    {
        var detail=new ViewIncidentDetail(new(Guid.NewGuid().ToString("N"),"Active","windows_bugcheck",88,"High",DateTimeOffset.UtcNow,2),
            "stop_code_classification_only",[new("eventlog",10,DateTimeOffset.UtcNow)],false);
        using var doc=JsonDocument.Parse(DashboardController.Export(detail));
        Assert.Equal(1,doc.RootElement.GetProperty("format").GetInt32());
        Assert.Equal(88,doc.RootElement.GetProperty("incident").GetProperty("Confidence").GetInt32());
        Assert.Contains("stop_code_classification_only",doc.RootElement.GetRawText());
        Assert.DoesNotContain("MachineName",doc.RootElement.GetRawText());Assert.DoesNotContain("ExecutablePath",doc.RootElement.GetRawText());
    }
}
