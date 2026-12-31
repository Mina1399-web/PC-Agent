using System.Text.Json;
using System.Security.Principal;
using HostAgent.Core.Models.Remediation;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Pipes;
using HostAgent.Infrastructure.Security;
using HostAgent.Infrastructure.Storage;
using HostAgent.Infrastructure.Dashboard;
using HostAgent.Cli;
using HostAgent.Service;
using Xunit;
namespace HostAgent.Infrastructure.Tests;
public sealed class CliTests
{
    [Theory]
    [InlineData("Confirmation")]
    [InlineData("Shadow")]
    public void Configure_help_examples_use_accepted_literal_flags_and_exact_confirmation(string mode)
    {
        var example = $"configure {mode} off off";
        var lines = CliApplication.Usage.Split('\n').Select(line => line.Trim()).ToArray();
        Assert.Contains("configure <Shadow|Confirmation> <on|off> <on|off>  (Pushover, then heartbeat)", lines);
        Assert.Contains($"Example: {example}", lines);
        Assert.Contains($"Type exactly: APPLY {mode} off off", lines);
        Assert.True(OperatorConfiguration.IsValidConfigurationCommand(example.Split(' ')));
        Assert.False(OperatorConfiguration.IsValidConfigurationCommand(["configure", mode, "pushover:off", "heartbeat:off"]));
        Assert.False(OperatorConfiguration.IsValidConfigurationCommand(["configure", mode, "off", "heartbeat:off"]));
    }

    [Fact]
    public async Task Service_proposal_preserves_the_desktop_request_correlation_id()
    {
        await using var fixture = new OperatorFixture();
        var generatedId = Guid.Parse("d12f46a7-b934-4aa1-813f-40bbff445a68");
        var request = Task3Fixture.Request() with
        {
            RequestId = generatedId,
            Operation = HelperOperation.StartService,
            Parameters = new ServiceParameters("test-service")
        };
        string? command = null;
        Guid? receivedId = null;
        var app = new CliApplication((bytes, _) =>
        {
            var message = AdminProtocol.Parse(bytes);
            command = message.Command;
            receivedId = message.Body.GetProperty("requestId").GetGuid();
            return ValueTask.FromResult(AdminProtocol.Reply(true, "confirmation_required",
                JsonSerializer.Deserialize<JsonElement>(HelperProtocol.SerializeRequest(request))));
        }, _ => ValueTask.FromResult<string?>(null), (_, _) => ValueTask.FromResult<string?>(null),
            (_, _) => throw new InvalidOperationException(), fixture.Output, fixture.Directory,
            WindowsIdentity.GetCurrent().User!);

        var exitCode = await app.RunAsync(["propose", request.IncidentId, "StartService", "test-service", generatedId.ToString("D")], default);
        Assert.True(exitCode == 0, fixture.Output.ToString());
        Assert.Equal("propose", command);
        Assert.Equal(generatedId, receivedId);
        Assert.Contains(generatedId.ToString("D"), fixture.Output.ToString());
    }

    [Theory]
    [InlineData(HelperOperation.StartService)]
    [InlineData(HelperOperation.StopService)]
    [InlineData(HelperOperation.RestartService)]
    public async Task Service_request_id_flows_from_proposal_through_helper_result_into_typed_receipt(HelperOperation operation)
    {
        await using var fixture = new OperatorFixture();
        var requestId = Guid.Parse("d12f46a7-b934-4aa1-813f-40bbff445a68");
        var template = Task3Fixture.Request() with
        {
            RequestId = requestId,
            Operation = operation,
            Parameters = new ServiceParameters("test-service")
        };
        var sid = WindowsIdentity.GetCurrent().User!;
        ServiceActionReceipt? receipt = null;
        var app = new CliApplication((bytes, _) =>
        {
            var message = AdminProtocol.Parse(bytes);
            if (message.Command == "propose")
            {
                Assert.Equal(requestId, message.Body.GetProperty("requestId").GetGuid());
                return ValueTask.FromResult(AdminProtocol.Reply(true, "confirmation_required",
                    JsonSerializer.Deserialize<JsonElement>(HelperProtocol.SerializeRequest(template))));
            }
            var execution = AdminProtocol.Execution(message.Body);
            Assert.Equal(requestId, execution.Request.RequestId);
            Assert.Equal(operation, execution.Request.Operation);
            Assert.Equal(requestId, execution.Approval.RequestId);
            Assert.Equal(operation, execution.Approval.Operation);
            Assert.Equal("Fixture.Service", execution.Approval.Target?.ServiceName);
            return ValueTask.FromResult(AdminProtocol.Reply(true, "succeeded",
                new { result = HelperResult.Succeeded.ToString(), requestId }));
        }, _ => ValueTask.FromResult<string?>(null), (id, _) => ValueTask.FromResult<string?>(id),
            (request, _) => ValueTask.FromResult(new OperationApproval(Guid.NewGuid(), request.RequestId,
                request.IncidentId, request.DiagnosisId, request.Operation, HelperProtocol.Digest(request), sid.Value,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(1))
                { Target = new ApprovedTarget("Fixture.Service", null, null) }), fixture.Output, fixture.Directory, sid,
            serviceReceipt: (request, outcome, result, recordedAt, _) =>
            {
                Assert.Equal(requestId, request.RequestId);
                Assert.Equal(ServiceActionReceiptOutcome.HelperResult, outcome);
                Assert.Equal(HelperResult.Succeeded, result);
                receipt = new(ServiceActionReceipt.CurrentSchemaVersion, request.RequestId, request.Operation,
                    "test-service", "Fixture.Service", request.RequestId, outcome, result, recordedAt, recordedAt);
                return ValueTask.CompletedTask;
            });

        Assert.True(await app.RunAsync(["propose-and-review", template.IncidentId, operation.ToString(), "test-service", requestId.ToString("D")], default) == 0,
            fixture.Output.ToString());
        Assert.NotNull(receipt);
        Assert.Equal(requestId, receipt!.RequestId);
        Assert.Equal(requestId, receipt.HelperRequestId);
        Assert.Equal(operation, receipt.Action);
        Assert.Equal("Fixture.Service", receipt.ServiceName);
    }

    [Theory]
    [InlineData(HelperOperation.StopService, true)]
    [InlineData(HelperOperation.StopService, false)]
    [InlineData(HelperOperation.RestartService, true)]
    [InlineData(HelperOperation.RestartService, false)]
    public async Task Correlated_service_proposal_rejects_changed_operation_or_target_before_approval(
        HelperOperation requestedOperation, bool changeOperation)
    {
        await using var fixture = new OperatorFixture();
        var requestId = Guid.Parse("d12f46a7-b934-4aa1-813f-40bbff445a68");
        var template = Task3Fixture.Request() with
        {
            RequestId = requestId,
            Operation = requestedOperation,
            Parameters = new ServiceParameters("test-service")
        };
        var commands = new List<string>();
        var app = new CliApplication((bytes, _) =>
        {
            var message = AdminProtocol.Parse(bytes);
            commands.Add(message.Command);
            var proposed = AdminProtocol.Proposal(message.Body, "diagnosis", 90, ["evidence"]);
            var mismatch = changeOperation
                ? proposed with { Operation = requestedOperation == HelperOperation.StopService ? HelperOperation.RestartService : HelperOperation.StopService }
                : proposed with { Parameters = new ServiceParameters("different-service") };
            return ValueTask.FromResult(AdminProtocol.Reply(true, "confirmation_required",
                JsonSerializer.Deserialize<JsonElement>(HelperProtocol.SerializeRequest(mismatch))));
        }, _ => ValueTask.FromResult<string?>(null), (_, _) => ValueTask.FromResult<string?>("approved"),
            (_, _) => throw new InvalidOperationException("changed_proposal_must_not_be_approved"), fixture.Output, fixture.Directory,
            WindowsIdentity.GetCurrent().User!);

        var exitCode = await app.RunAsync(["propose-and-review", template.IncidentId, requestedOperation.ToString(),
            "test-service", requestId.ToString("D")], default);

        Assert.Equal(1, exitCode);
        Assert.Equal(["propose"], commands);
        Assert.Contains("proposal_result_unverified", fixture.Output.ToString());
    }

    [Fact]
    public async Task Service_confirmation_refusal_reports_not_performed_without_executing_helper()
    {
        await using var fixture = new OperatorFixture();
        var requestId = Guid.Parse("d12f46a7-b934-4aa1-813f-40bbff445a68");
        var template = Task3Fixture.Request() with
        {
            RequestId = requestId,
            Operation = HelperOperation.StartService,
            Parameters = new ServiceParameters("test-service")
        };
        var sid = WindowsIdentity.GetCurrent().User!;
        var commands = new List<string>();
        ServiceActionReceipt? receipt = null;
        var app = new CliApplication((bytes, _) =>
        {
            var message = AdminProtocol.Parse(bytes);
            commands.Add(message.Command);
            return ValueTask.FromResult(AdminProtocol.Reply(true, "confirmation_required",
                JsonSerializer.Deserialize<JsonElement>(HelperProtocol.SerializeRequest(template))));
        }, _ => ValueTask.FromResult<string?>(null), (_, _) => ValueTask.FromResult<string?>("declined"),
            (_, _) => throw new InvalidOperationException("approval_must_not_run"), fixture.Output, fixture.Directory,
            sid, (_, _) => ValueTask.FromResult("Resolved service: Fixture.Service"),
            (request, outcome, result, recordedAt, _) =>
            {
                receipt = new(ServiceActionReceipt.CurrentSchemaVersion, request.RequestId, request.Operation,
                    "test-service", "Fixture.Service", request.RequestId, outcome, result, recordedAt, null);
                return ValueTask.CompletedTask;
            });

        var exitCode = await app.RunAsync(["propose-and-review", template.IncidentId, "StartService", "test-service",
            requestId.ToString("D")], default);

        Assert.Equal(1, exitCode);
        Assert.Equal(new[] { "propose" }, commands);
        Assert.NotNull(receipt);
        Assert.Equal(ServiceActionReceiptOutcome.NotPerformed, receipt!.Outcome);
        Assert.Null(receipt.HelperResult);
        Assert.Null(receipt.CompletedAtUtc);
    }

    [Fact]
    public void Service_alias_remap_between_display_and_approval_is_rejected()
    {
        var request = Task3Fixture.Request() with
        {
            RequestId = Guid.NewGuid(),
            Operation = HelperOperation.StartService,
            Parameters = new ServiceParameters("test-service")
        };
        var displayed = new ApprovedTarget("Fixture.Service", null, null);
        var current = new OperationBinding(HelperProtocol.TargetKey(request), "Replacement.Service", null, null);

        Assert.Throws<UnauthorizedAccessException>(() =>
            HelperAllowlist.RequireDisplayedServiceTargetMatch(request, current, displayed));
        Assert.Equal(displayed, HelperAllowlist.RequireDisplayedServiceTargetMatch(request,
            current with { ServiceName = displayed.ServiceName }, displayed));
    }

    [Fact]
    public async Task Desktop_session_shows_exact_target_and_requires_guid_without_auto_approval()
    {
        await using var fixture=new OperatorFixture();var request=Task3Fixture.Request();var calls=0;var approvals=0;
        var app=new CliApplication((_,_)=>{calls++;return ValueTask.FromResult(AdminProtocol.Reply(true,"confirmation_required",JsonSerializer.Deserialize<JsonElement>(HelperProtocol.SerializeRequest(request))));},
            _=>ValueTask.FromResult<string?>(null),
            (id,_)=>{Assert.Equal(request.RequestId.ToString("D"),id);Assert.Contains("Resolved service: FixtureService",fixture.Output.ToString());return ValueTask.FromResult<string?>("refused");},
            (_,_)=>{approvals++;throw new InvalidOperationException();},fixture.Output,fixture.Directory,WindowsIdentity.GetCurrent().User!,
            (_,_)=>ValueTask.FromResult("Resolved service: FixtureService"));
        Assert.Equal(1,await app.RunAsync(["propose-and-review",request.IncidentId,"RestartService","test-service"],default));
        Assert.Equal(1,calls);Assert.Equal(0,approvals);Assert.Contains("approval_cancelled",fixture.Output.ToString());
    }
    [Fact]
    public async Task Incident_command_requests_one_detail_record_and_prints_explanation_and_safe_recommendation()
    {
        const string incidentId = "b8720be8f5b741939291e97ad4198143";
        var output = new StringWriter();
        var calls = 0;
        var app = new CliApplication((bytes, _) =>
        {
            calls++;
            var request = AdminProtocol.Parse(bytes);
            Assert.Equal("incident", request.Command);
            Assert.Equal(incidentId, request.Body.GetProperty("incidentId").GetString());
            return ValueTask.FromResult(AdminProtocol.Reply(true, "incident", new
            {
                rootCause = new { code = "windows_bugcheck", summary = "Windows recorded a kernel bugcheck; the responsible driver is not identified." },
                confidence = 78,
                evidence = new[] { new { source = "eventlog.bugcheck", observation = "Bug check 0xA (IRQL_NOT_LESS_OR_EQUAL)." } },
                recommendation = new { code = "analyze_crash_dump", summary = "Analyze the crash dump before changing drivers." },
                automaticRepair = new { available = false, reason = "The faulty driver has not been identified." }
            }));
        }, _ => ValueTask.FromResult<string?>(null), (_, _) => ValueTask.FromResult<string?>(null),
            (_, _) => throw new InvalidOperationException(), output, Path.GetTempPath());

        Assert.Equal(0, await app.RunAsync(["incident", incidentId.ToUpperInvariant()], default));
        Assert.Equal(1, calls);
        Assert.Contains("responsible driver is not identified", output.ToString());
        Assert.Contains("Analyze the crash dump before changing drivers", output.ToString());
        Assert.Contains("\"available\":false", output.ToString());
    }

    [Fact]
    public async Task Resolved_local_target_is_displayed_before_confirmation_and_never_executes_after_refusal()
    {
        await using var fixture=new OperatorFixture();var request=Task3Fixture.Request();var calls=0;
        await File.WriteAllBytesAsync(Path.Combine(fixture.Directory,request.RequestId.ToString("D")+".json"),HelperProtocol.SerializeRequest(request));
        var app=new CliApplication((_,_)=>{calls++;throw new InvalidOperationException();},_=>ValueTask.FromResult<string?>(null),
            (_,_)=>{Assert.Contains("Resolved service: SyntheticService",fixture.Output.ToString());return ValueTask.FromResult<string?>(null);},
            (_,_)=>throw new InvalidOperationException(),fixture.Output,fixture.Directory,WindowsIdentity.GetCurrent().User!,
            (value,_)=>{Assert.Equal(request.RequestId,value.RequestId);return ValueTask.FromResult("Resolved service: SyntheticService");});
        Assert.Equal(1,await app.RunAsync(["approve-execute",request.RequestId.ToString("D")],default));
        Assert.Contains("approval_cancelled",fixture.Output.ToString());Assert.Equal(0,calls);
    }
    // Defect: operator cannot discover commands, invalid commands reach IPC, or secrets are accepted as arguments.
    [Fact]
    public async Task Help_and_invalid_usage_never_contact_service_or_read_secret()
    {
        var calls=0;var secrets=0;var output=new StringWriter();
        var app=new CliApplication((_,_)=>{calls++;return ValueTask.FromResult(AdminProtocol.Reply(true,"ready"));},
            _=>{secrets++;return ValueTask.FromResult<string?>("synthetic");},(_,_)=>ValueTask.FromResult<string?>(null),
            (_,_)=>throw new InvalidOperationException(),output,Path.GetTempPath());
        Assert.Equal(0,await app.RunAsync(["--help"],default));Assert.Contains("approve-execute",output.ToString());
        Assert.Equal(2,await app.RunAsync(["shell"],default));
        Assert.Equal(2,await app.RunAsync(["incident","not-an-incident-id"],default));
        Assert.Equal(2,await app.RunAsync(["secret-set","PushoverToken","do-not-accept-secret-argument"],default));
        Assert.Equal(0,calls);Assert.Equal(0,secrets);Assert.DoesNotContain("do-not-accept-secret-argument",output.ToString());
    }
    [Fact]
    public void Administrator_required_message_points_to_the_safe_dashboard_and_elevated_cli()
    {
        Assert.StartsWith("administrator_required:", CliAccessMessages.AdministratorRequired, StringComparison.Ordinal);
        Assert.Contains("open Host Agent from Start", CliAccessMessages.AdministratorRequired, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Run as administrator", CliAccessMessages.AdministratorRequired, StringComparison.OrdinalIgnoreCase);
    }
    [UnelevatedWindowsFact]
    public async Task Non_admin_status_explains_the_safe_dashboard_and_elevated_cli_paths()
    {
        var assembly=typeof(CliApplication).Assembly.Location;
        var dotnet=Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(),"..","..","..","dotnet.exe"));
        var start=new System.Diagnostics.ProcessStartInfo(File.Exists(dotnet)?dotnet:"dotnet")
        {
            UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true
        };
        start.ArgumentList.Add(assembly);start.ArgumentList.Add("status");
        using var process=System.Diagnostics.Process.Start(start)??throw new InvalidOperationException("cli_process_start_failed");
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var error=await process.StandardError.ReadToEndAsync();
        var output=await process.StandardOutput.ReadToEndAsync();
        Assert.Equal(1,process.ExitCode);
        Assert.True(error.StartsWith("administrator_required:",StringComparison.Ordinal),error);
        Assert.Contains("open Host Agent from Start",error,StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Run as administrator",error,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("status",output,StringComparison.OrdinalIgnoreCase);
    }
    private static byte[] SecretChallengeReply(Guid id,string phrase="SET PushoverUser")=>
        AdminProtocol.Reply(true,"secret_confirmation_required",new{challengeId=id.ToString("D"),typedConfirmation=phrase});

    [Fact]
    public async Task Masked_secret_input_is_sent_once_and_never_echoed()
    {
        var calls=0;var output=new StringWriter();var id=Guid.NewGuid();var correlation=Guid.NewGuid();
        var app=new CliApplication((bytes,_)=>{
            calls++;var request=AdminProtocol.Parse(bytes);
            if(calls==1)
            {
                Assert.Equal("secret-command-challenge",request.Command);
                Assert.False(request.Body.TryGetProperty("value",out var ignored));
                return ValueTask.FromResult(SecretChallengeReply(id));
            }
            Assert.Equal("secret-command-execute",request.Command);
            Assert.Equal(id,request.Body.GetProperty("challengeId").GetGuid());
            Assert.Equal("SET PushoverUser",request.Body.GetProperty("typedConfirmation").GetString());
            Assert.Equal("synthetic-input-only",request.Body.GetProperty("value").GetString());
            return ValueTask.FromResult(AdminProtocol.Reply(true,"secret_verified",new{correlationId=correlation.ToString("D")}));
        },_=>ValueTask.FromResult<string?>("synthetic-input-only"),(exact,_)=>ValueTask.FromResult<string?>(exact),
            (_,_)=>throw new InvalidOperationException(),output,Path.GetTempPath());
        Assert.Equal(0,await app.RunAsync(["secret-set","PushoverUser"],default));
        Assert.Equal(2,calls);Assert.DoesNotContain("synthetic-input-only",output.ToString());
        Assert.Contains("secret_saved_verified",output.ToString());
    }
    [Theory]
    [InlineData(null)]
    [InlineData("SET HeartbeatUrl")]
    [InlineData("set PushoverUser")]
    public async Task Secret_confirmation_is_exact_and_precedes_masked_input(string? answer)
    {
        var reads=0;var sends=0;var output=new StringWriter();
        var app=new CliApplication((bytes,_)=>{sends++;Assert.Equal("secret-command-challenge",AdminProtocol.Parse(bytes).Command);
            return ValueTask.FromResult(SecretChallengeReply(Guid.NewGuid()));},
            _=>{reads++;throw new InvalidOperationException();},(exact,_)=>
            {Assert.Equal("SET PushoverUser",exact);return ValueTask.FromResult(answer);},
            (_,_)=>throw new InvalidOperationException(),output,Path.GetTempPath());
        Assert.Equal(1,await app.RunAsync(["secret-set","PushoverUser"],default));
        Assert.Equal(0,reads); Assert.Equal(1,sends);
        Assert.Contains("secret_confirmation_cancelled",output.ToString());
    }

    [Theory]
    [InlineData(true,"secret_saved")]
    [InlineData(false,"secret_write_indeterminate")]
    [InlineData(false,"control_outcome_uncertain")]
    [InlineData(true,"unexpected")]
    public async Task Secret_unverified_or_uncertain_response_is_not_success(bool ok,string code)
    {
        var sends=0;var reads=0;var output=new StringWriter();
        var app=new CliApplication((_,_)=>{sends++;return ValueTask.FromResult(sends==1?
            SecretChallengeReply(Guid.NewGuid()):AdminProtocol.Reply(ok,code,new{value="synthetic-not-echoed"}));},
            _=>{reads++;return ValueTask.FromResult<string?>("synthetic-input-only");},(exact,_)=>ValueTask.FromResult<string?>(exact),
            (_,_)=>throw new InvalidOperationException(),output,Path.GetTempPath());
        Assert.Equal(1,await app.RunAsync(["secret-set","PushoverUser"],default));
        Assert.Equal(1,reads);Assert.Equal(2,sends);
        Assert.Contains("secret_write_indeterminate",output.ToString());
        Assert.DoesNotContain("synthetic-not-echoed",output.ToString());
        Assert.DoesNotContain("synthetic-input-only",output.ToString());
    }

    [Theory]
    [InlineData("activation")]
    [InlineData("wrong-phrase")]
    [InlineData("legacy")]
    public async Task Secret_challenge_refusal_never_reads_or_sends_value(string scenario)
    {
        var sends=0;var reads=0;var prompts=0;var output=new StringWriter();
        var app=new CliApplication((bytes,_)=>{sends++;Assert.Equal("secret-command-challenge",AdminProtocol.Parse(bytes).Command);
            return ValueTask.FromResult(scenario switch
            {
                "activation"=>AdminProtocol.Reply(false,"secret_activation_required"),
                "wrong-phrase"=>SecretChallengeReply(Guid.NewGuid(),"SET HeartbeatUrl"),
                _=>AdminProtocol.Reply(true,"secret_saved_verified")
            });},
            _=>{reads++;throw new InvalidOperationException();},(_,_)=>{prompts++;throw new InvalidOperationException();},
            (_,_)=>throw new InvalidOperationException(),output,Path.GetTempPath());
        Assert.Equal(1,await app.RunAsync(["secret-set","PushoverUser"],default));
        Assert.Equal(1,sends);Assert.Equal(0,reads);Assert.Equal(0,prompts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Secret_recovery_uses_exact_original_correlation_and_never_legacy_set(bool matching)
    {
        var original=Guid.NewGuid();var id=Guid.NewGuid();var phrase=$"RECOVER PushoverUser {original:D}";
        var sends=0;var output=new StringWriter();var app=new CliApplication((bytes,_)=>{
            var request=AdminProtocol.Parse(bytes);sends++;
            Assert.Equal("recover",request.Body.GetProperty("operation").GetString());
            Assert.Equal(original,request.Body.GetProperty("originalCorrelationId").GetGuid());
            if(sends==1){Assert.Equal("secret-command-challenge",request.Command);return ValueTask.FromResult(SecretChallengeReply(id,phrase));}
            Assert.Equal("secret-command-execute",request.Command);
            Assert.Equal(id,request.Body.GetProperty("challengeId").GetGuid());
            Assert.Equal(phrase,request.Body.GetProperty("typedConfirmation").GetString());
            return ValueTask.FromResult(AdminProtocol.Reply(true,"secret_recovery_verified",new{correlationId=(matching?original:Guid.NewGuid()).ToString("D")}));
        },_=>ValueTask.FromResult<string?>("synthetic-input-only"),(exact,_)=>ValueTask.FromResult<string?>(exact),
            (_,_)=>throw new InvalidOperationException(),output,Path.GetTempPath());
        Assert.Equal(matching?0:1,await app.RunAsync(["secret-recover","PushoverUser",original.ToString("D")],default));
        Assert.Equal(2,sends);Assert.Contains(matching?"secret_recovery_verified":"secret_recovery_indeterminate",output.ToString());
        Assert.DoesNotContain("synthetic-input-only",output.ToString());
    }

    // Defect: proposal is not persisted or approval happens before explicit exact-request confirmation.
    [Fact]
    public async Task Proposal_persists_exact_request_and_refused_confirmation_never_approves()
    {
        await using var fixture=new OperatorFixture();var request=Task3Fixture.Request();var approvals=0;var calls=0;
        var app=fixture.App((bytes,_)=>{calls++;return ValueTask.FromResult(AdminProtocol.Reply(true,"shadow_proposal",JsonSerializer.Deserialize<JsonElement>(HelperProtocol.SerializeRequest(request))));},
            (_,_)=>ValueTask.FromResult<string?>("wrong"),(_,_)=>{approvals++;throw new InvalidOperationException();});
        Assert.Equal(0,await app.RunAsync(["propose",request.IncidentId,"RestartService","test-service"],default));
        var path=Path.Combine(fixture.Directory,request.RequestId.ToString("D")+".json");
        Assert.Equal(HelperProtocol.Digest(request),HelperProtocol.Digest(HelperProtocol.ParseRequest(await File.ReadAllBytesAsync(path))));
        Assert.Equal(1,await app.RunAsync(["approve-execute",request.RequestId.ToString("D")],default));
        Assert.Equal(0,approvals);Assert.Equal(1,calls);Assert.Contains("approval_cancelled",fixture.Output.ToString());
    }
    [Fact]
    public async Task Process_proposal_keeps_desktop_request_id_in_the_saved_helper_request()
    {
        await using var fixture=new OperatorFixture();
        var requestId=Guid.Parse("d12f46a7-b934-4aa1-813f-40bbff445a68");
        var incidentId=Guid.NewGuid().ToString("N");var calls=0;
        var app=fixture.App((bytes,_)=>
        {
            calls++;
            var message=AdminProtocol.Parse(bytes);
            var request=AdminProtocol.Proposal(message.Body,"diagnosis",90,["evidence"]);
            Assert.Equal(requestId,request.RequestId);
            return ValueTask.FromResult(AdminProtocol.Reply(true,"confirmation_required",
                JsonSerializer.Deserialize<JsonElement>(HelperProtocol.SerializeRequest(request))));
        },(_,_)=>ValueTask.FromResult<string?>(null),(_,_)=>throw new InvalidOperationException());

        Assert.Equal(0,await app.RunAsync(["propose",incidentId,"TerminateProcess","worker","42","100",requestId.ToString("D")],default));
        var saved=HelperProtocol.ParseRequest(await File.ReadAllBytesAsync(Path.Combine(fixture.Directory,requestId.ToString("D")+".json")));
        Assert.Equal(requestId,saved.RequestId);
        Assert.Equal(1,calls);
    }
    [Fact]
    public async Task Process_proposal_with_a_different_returned_id_is_rejected_before_save_or_approval()
    {
        await using var fixture=new OperatorFixture();
        var requestId=Guid.Parse("d12f46a7-b934-4aa1-813f-40bbff445a68");
        var incidentId=Guid.NewGuid().ToString("N");var calls=0;
        var app=fixture.App((bytes,_)=>
        {
            calls++;
            var message=AdminProtocol.Parse(bytes);
            var request=AdminProtocol.Proposal(message.Body,"diagnosis",90,["evidence"]) with {RequestId=Guid.NewGuid()};
            return ValueTask.FromResult(AdminProtocol.Reply(true,"confirmation_required",
                JsonSerializer.Deserialize<JsonElement>(HelperProtocol.SerializeRequest(request))));
        },(_,_)=>ValueTask.FromResult<string?>(null),(_,_)=>throw new InvalidOperationException());

        Assert.Equal(1,await app.RunAsync(["propose",incidentId,"TerminateProcess","worker","42","100",requestId.ToString("D")],default));
        Assert.False(File.Exists(Path.Combine(fixture.Directory,requestId.ToString("D")+".json")));
        Assert.Contains("proposal_result_unverified",fixture.Output.ToString());
        Assert.Equal(1,calls);
    }
    [Fact]
    public async Task Process_proposal_with_the_same_id_but_a_different_target_is_rejected()
    {
        await using var fixture=new OperatorFixture();
        var requestId=Guid.Parse("d12f46a7-b934-4aa1-813f-40bbff445a68");
        var incidentId=Guid.NewGuid().ToString("N");
        var app=fixture.App((bytes,_)=>
        {
            var message=AdminProtocol.Parse(bytes);
            var request=AdminProtocol.Proposal(message.Body,"diagnosis",90,["evidence"]) with
            {Parameters=new ProcessParameters("other",43,101)};
            return ValueTask.FromResult(AdminProtocol.Reply(true,"confirmation_required",
                JsonSerializer.Deserialize<JsonElement>(HelperProtocol.SerializeRequest(request))));
        },(_,_)=>ValueTask.FromResult<string?>(null),(_,_)=>throw new InvalidOperationException());

        Assert.Equal(1,await app.RunAsync(["propose",incidentId,"TerminateProcess","worker","42","100",requestId.ToString("D")],default));
        Assert.False(File.Exists(Path.Combine(fixture.Directory,requestId.ToString("D")+".json")));
        Assert.Contains("proposal_result_unverified",fixture.Output.ToString());
    }
    [Fact]
    public async Task Exact_confirmation_persists_approval_before_single_bound_execute()
    {
        await using var fixture=new OperatorFixture();var request=Task3Fixture.Request();
        await File.WriteAllBytesAsync(Path.Combine(fixture.Directory,request.RequestId.ToString("D")+".json"),HelperProtocol.SerializeRequest(request));
        var sid=WindowsIdentity.GetCurrent().User!.Value;
        await using var journal=new SqliteHelperJournal(Path.Combine(fixture.Directory,"journal.db"),[sid]);
        var issuer=new ApprovalIssuer(journal,sid,TimeProvider.System);var calls=0;
        var app=fixture.App(async(bytes,token)=>{
            calls++;var message=AdminProtocol.Parse(bytes);Assert.Equal("execute",message.Command);
            var execution=AdminProtocol.Execution(message.Body);
            Assert.Equal(HelperProtocol.Digest(request),execution.Approval.RequestDigest);
            Assert.Equal(execution.Approval,await journal.ReadApprovalAsync(execution.Approval.ApprovalId,token));
            Assert.Equal(execution.Approval.ApprovalId,execution.Request.ApprovalId);
            return AdminProtocol.Reply(true,"succeeded",new{result=HelperResult.Succeeded.ToString(),requestId=request.RequestId});
        },(id,_)=>ValueTask.FromResult<string?>(id),(value,token)=>issuer.CreateAsync(value,new("FixtureService",null,null),new("FixtureService",null,null),token));
        Assert.Equal(0,await app.RunAsync(["approve-execute",request.RequestId.ToString("D")],default));Assert.Equal(1,calls);
        Assert.Contains(HelperProtocol.Digest(request),fixture.Output.ToString());
    }
    [Fact]
    public async Task Successful_execute_response_with_a_different_request_id_is_not_confirmed()
    {
        await using var fixture=new OperatorFixture();var request=Task3Fixture.Request();
        await File.WriteAllBytesAsync(Path.Combine(fixture.Directory,request.RequestId.ToString("D")+".json"),HelperProtocol.SerializeRequest(request));
        var sid=WindowsIdentity.GetCurrent().User!.Value;
        await using var journal=new SqliteHelperJournal(Path.Combine(fixture.Directory,"journal.db"),[sid]);
        var issuer=new ApprovalIssuer(journal,sid,TimeProvider.System);var calls=0;
        var app=fixture.App((bytes,_)=>
        {
            calls++;
            return ValueTask.FromResult(AdminProtocol.Reply(true,"succeeded",new
            {result=HelperResult.Succeeded.ToString(),requestId=Guid.NewGuid()}));
        },(id,_)=>ValueTask.FromResult<string?>(id),
            (value,token)=>issuer.CreateAsync(value,new("FixtureService",null,null),new("FixtureService",null,null),token));

        Assert.Equal(1,await app.RunAsync(["approve-execute",request.RequestId.ToString("D")],default));
        Assert.Equal(1,calls);
        Assert.Contains("operation_result_unverified",fixture.Output.ToString());
    }
    [Fact]
    public async Task Service_execute_response_with_a_matching_id_but_non_success_result_is_not_confirmed()
    {
        await using var fixture=new OperatorFixture();var request=Task3Fixture.Request();
        await File.WriteAllBytesAsync(Path.Combine(fixture.Directory,request.RequestId.ToString("D")+".json"),HelperProtocol.SerializeRequest(request));
        var sid=WindowsIdentity.GetCurrent().User!.Value;
        await using var journal=new SqliteHelperJournal(Path.Combine(fixture.Directory,"journal.db"),[sid]);
        var issuer=new ApprovalIssuer(journal,sid,TimeProvider.System);var calls=0;
        var app=fixture.App((bytes,_)=>
        {
            calls++;
            return ValueTask.FromResult(AdminProtocol.Reply(true,"succeeded",new
            {result=HelperResult.Denied.ToString(),requestId=request.RequestId}));
        },(id,_)=>ValueTask.FromResult<string?>(id),
            (value,token)=>issuer.CreateAsync(value,new("FixtureService",null,null),new("FixtureService",null,null),token));

        Assert.Equal(1,await app.RunAsync(["approve-execute",request.RequestId.ToString("D")],default));
        Assert.Equal(1,calls);
        Assert.Contains("operation_result_unverified",fixture.Output.ToString());
    }
    [Fact]
    public async Task Admin_worker_cancels_pending_request_and_backs_off_after_failure()
    {
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var calls=0;var health=new AgentRuntimeHealth();
        using var worker=new AdminWorker(async token=>{
            if(Interlocked.Increment(ref calls)==1)throw new IOException("synthetic-sensitive");
            entered.TrySetResult();await Task.Delay(Timeout.Infinite,token);
        },health);
        await worker.StartAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(2,calls);Assert.False(health.Degraded);
    }
    private sealed class OperatorFixture:IAsyncDisposable
    {
        public string Directory{get;}=Path.Combine(Path.GetTempPath(),"operator-"+Guid.NewGuid().ToString("N"));
        public StringWriter Output{get;}=new();
        public OperatorFixture()=>HostAgentDataDirectory.EnsureSecure(Directory,WindowsIdentity.GetCurrent().User!);
        public CliApplication App(Func<byte[],CancellationToken,ValueTask<byte[]>> send,Func<string,CancellationToken,ValueTask<string?>> confirm,
            Func<HelperOperationRequest,CancellationToken,ValueTask<OperationApproval>> approve)=>new(send,_=>ValueTask.FromResult<string?>(null),confirm,approve,Output,Directory,WindowsIdentity.GetCurrent().User!);
        public ValueTask DisposeAsync(){System.IO.Directory.Delete(Directory,true);return ValueTask.CompletedTask;}
    }
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class UnelevatedWindowsFactAttribute : FactAttribute
{
    public UnelevatedWindowsFactAttribute()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            Skip = "The CLI privilege UX integration check requires an unelevated account (covered in the approved DEV VM).";
    }
}
