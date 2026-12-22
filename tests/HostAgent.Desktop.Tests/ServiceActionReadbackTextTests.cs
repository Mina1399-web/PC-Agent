using System;
using System.Security.Principal;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Remediation;
using HostAgent.Infrastructure.Dashboard;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class ServiceActionReadbackTextTests
{
    private static readonly DateTimeOffset Completed = DateTimeOffset.Parse("2026-12-19T12:00:00Z");
    private static readonly DateTimeOffset Started = Completed.AddSeconds(-10);
    private static readonly DateTimeOffset Now = Completed.AddSeconds(15);
    private static readonly Guid Request = Guid.Parse("d12f46a7-b934-4aa1-813f-40bbff445a68");
    private static ServiceActionReceipt Receipt(string service = "Fixture.Service", Guid? request = null,
        HelperOperation action = HelperOperation.StartService) =>
        new(ServiceActionReceipt.CurrentSchemaVersion, request ?? Request, action, "fixture-service", service,
            request ?? Request, ServiceActionReceiptOutcome.HelperResult, HelperResult.Succeeded, Now, Completed);

    private static DashboardSnapshot Snapshot(DateTimeOffset sampleAt, string serviceName = "Fixture.Service", string status = "available",
        string serviceState = "Running") =>
        new(Now, "Confirmation", false, false, null, null, null, [], [], [new(serviceName, serviceState)], null, [], [], [], [])
        {
            DataState = new(new("cpu", Now, "available", null), new("memory", Now, "available", null),
                new("uptime", Now, "available", null), new("disk", Now, "available", null),
                new("process", Now, "available", null), new("System.ServiceProcess.ServiceController", sampleAt, status, null),
                new("network", Now, "available", null))
        };

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public void Matching_receipt_and_fresh_post_completion_exact_service_sample_are_reported_separately(string language)
    {
        var localization = TestLocalization.Czech();
        localization.SelectLanguage(language);
        var text = ServiceActionReadbackText.Describe(Receipt(), Snapshot(Completed.AddSeconds(5)), Request,
            HelperOperation.StartService, "fixture-service", Started, Completed, Now, localization);
        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.DoesNotContain("StartService", text, StringComparison.Ordinal);
        if (language != "en") Assert.DoesNotContain("Running", text, StringComparison.Ordinal);
        if (language == "cs-CZ")
        {
            Assert.Contains("požadavek", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Spuštěno", text, StringComparison.Ordinal);
            Assert.Contains("nepotvrzuje", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("unavailable")]
    [InlineData("denied")]
    public void Incomplete_or_unavailable_service_sample_is_unknown(string status)
    {
        Assert.Equal(TestLocalization.Czech().Text("ServiceActionReadbackUnavailable"),
            ServiceActionReadbackText.Describe(Receipt(), Snapshot(Completed.AddSeconds(5), status: status), Request,
                HelperOperation.StartService, "fixture-service", Started, Completed, Now, TestLocalization.Czech()));
    }

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public void Not_performed_and_completed_without_fresh_readback_have_distinct_typed_copy(string language)
    {
        var localization = TestLocalization.Czech();
        localization.SelectLanguage(language);
        var notPerformed = Receipt() with
        {
            Outcome = ServiceActionReceiptOutcome.NotPerformed,
            HelperResult = null,
            RecordedAtUtc = Now,
            CompletedAtUtc = null
        };
        var rejected = Receipt() with { HelperResult = HelperResult.Denied };
        var canceledText = ServiceActionReadbackText.Describe(notPerformed, null, Request,
            HelperOperation.StartService, "fixture-service", Started, Now, Now, localization);
        var rejectedText = ServiceActionReadbackText.Describe(rejected, null, Request,
            HelperOperation.StartService, "fixture-service", Started, Completed, Now, localization);
        var readbackText = ServiceActionReadbackText.Describe(Receipt(), Snapshot(Completed), Request,
            HelperOperation.StartService, "fixture-service", Started, Completed, Now, localization);

        Assert.Equal(localization.Text("ServiceActionNotPerformed"), canceledText);
        Assert.Equal(localization.Text("ServiceActionNotPerformed"), rejectedText);
        Assert.Equal(localization.Text("ServiceActionReadbackUnavailable"), readbackText);
        Assert.NotEqual(canceledText, readbackText);
    }

    [Fact]
    public void Stale_future_pre_completion_wrong_service_and_mismatched_receipt_are_unknown()
    {
        var localization = TestLocalization.Czech();
        var readbackUnavailable = localization.Text("ServiceActionReadbackUnavailable");
        var resultUnverified = localization.Text("ServiceActionResultUnverified");
        Assert.Equal(readbackUnavailable, Describe(Snapshot(Completed)));
        Assert.Equal(readbackUnavailable, Describe(Snapshot(Now.AddSeconds(1))));
        Assert.Equal(readbackUnavailable, Describe(Snapshot(Now - TimeSpan.FromMinutes(4))));
        Assert.Equal(readbackUnavailable, Describe(Snapshot(Completed.AddSeconds(1), "Other.Service")));
        Assert.Equal(resultUnverified, ServiceActionReadbackText.Describe(Receipt(request: Guid.NewGuid()), Snapshot(Now), Request,
            HelperOperation.StartService, "fixture-service", Started, Completed, Now, localization));

        string Describe(DashboardSnapshot snapshot) => ServiceActionReadbackText.Describe(Receipt(), snapshot, Request,
            HelperOperation.StartService, "fixture-service", Started, Completed, Now, localization);
    }

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public void Restart_requires_a_correlated_receipt_and_fresh_running_sample(string language)
    {
        var localization=TestLocalization.Czech();localization.SelectLanguage(language);
        string Describe(ServiceActionReceipt receipt, string state) => ServiceActionReadbackText.Describe(receipt,
            Snapshot(Completed.AddSeconds(5), serviceState:state), Request, HelperOperation.RestartService,
            "fixture-service", Started, Completed, Now, localization);

        var running=Describe(Receipt(action:HelperOperation.RestartService),"Running");
        var stopped=Describe(Receipt(action:HelperOperation.RestartService),"Stopped");
        var mismatchedOperation=Describe(Receipt(action:HelperOperation.StopService),"Running");
        var mismatchedReceipt=Describe(Receipt(action:HelperOperation.RestartService,request:Guid.NewGuid()),"Running");
        var wrongCanonicalService=ServiceActionReadbackText.Describe(Receipt(action:HelperOperation.RestartService),
            Snapshot(Completed.AddSeconds(5),serviceName:"Other.Service"),Request,HelperOperation.RestartService,
            "fixture-service",Started,Completed,Now,localization);

        Assert.Equal(localization.Text("ServiceActionResultObserved",localization.Text("RestartService"),localization.Text("Running")),running);
        Assert.Equal(localization.Text("ServiceActionRestartNotRunning",localization.Text("Stopped")),stopped);
        Assert.Equal(localization.Text("ServiceActionResultUnverified"),mismatchedOperation);
        Assert.Equal(localization.Text("ServiceActionResultUnverified"),mismatchedReceipt);
        Assert.Equal(localization.Text("ServiceActionReadbackUnavailable"),wrongCanonicalService);
    }

    [Fact]
    public void Receipt_parser_rejects_malformed_and_oversized_messages()
    {
        Assert.False(ServiceActionReceipt.TryParse("{"u8, out _));
        Assert.False(ServiceActionReceipt.TryParse(new byte[ServiceActionReceipt.MaximumMessageBytes + 1], out _));
        Assert.False(ServiceActionReceipt.TryParse("{}"u8, out _));
    }

    [Fact]
    public void Pipe_client_identity_requires_live_child_pid_and_matching_user_sid()
    {
        var sid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        Assert.True(ServiceActionReceiptChannel.IsExpectedClient(42, 42, false, sid, sid));
        Assert.False(ServiceActionReceiptChannel.IsExpectedClient(43, 42, false, sid, sid));
        Assert.False(ServiceActionReceiptChannel.IsExpectedClient(42, 42, true, sid, sid));
        Assert.False(ServiceActionReceiptChannel.IsExpectedClient(42, 42, false, null, sid));
        Assert.False(ServiceActionReceiptChannel.IsExpectedClient(42, 42, false,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), sid));
    }

    [Fact]
    public async Task Missing_receipt_times_out_as_unknown_without_cancelling_or_repeating_child()
    {
        using var channel = ServiceActionReceiptChannel.Create(TimeSpan.FromMilliseconds(20));
        using var child = Process.GetCurrentProcess();
        var receipt = await channel.ReceiveAsync(child, Request, HelperOperation.StartService, "fixture-service",
            Started, () => Now, CancellationToken.None);
        Assert.Null(receipt);
        Assert.False(child.HasExited);
    }

    [Fact]
    public async Task Explicit_restricted_access_client_waits_for_receipt_acknowledgement()
    {
        using var channel = ServiceActionReceiptChannel.Create(TimeSpan.FromSeconds(8));
        using var child = Process.GetCurrentProcess();
        var receiptValidated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAcknowledgement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiving = channel.ReceiveAsync(child, Request, HelperOperation.StartService, "fixture-service",
            Started, () =>
            {
                receiptValidated.TrySetResult();
                releaseAcknowledgement.Task.GetAwaiter().GetResult();
                return Now;
            }, CancellationToken.None);
        var receipt = Receipt();
        var send = ServiceActionReceiptClient.SendAsync(channel.PipeName, receipt, CancellationToken.None);
        try
        {
            await receiptValidated.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(send.IsCompleted);
            releaseAcknowledgement.TrySetResult();
            await send;
        }
        catch (Exception exception)
        {
            _ = await receiving;
            throw new InvalidOperationException(channel.LastFailure, exception);
        }
        Assert.Equal(receipt, await receiving);
    }

    [Fact]
    public void Receipt_client_requests_no_pipe_instance_creation_right()
    {
        Assert.Equal(PipeAccessRights.ReadData | PipeAccessRights.WriteData,
            ServiceActionReceiptClient.RequiredAccessRights);
        Assert.Equal((PipeAccessRights)0,
            ServiceActionReceiptClient.RequiredAccessRights & PipeAccessRights.CreateNewInstance);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Wrong_pipe_client_pid_or_sid_receives_no_acknowledgement(bool wrongPid, bool wrongSid)
    {
        using var channel = ServiceActionReceiptChannel.Create(TimeSpan.FromSeconds(5));
        using var child = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        var expectedPid = (uint)child.Id + (wrongPid ? 1u : 0u);
        var expectedSid = wrongSid ? new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) : identity.User!;
        var receiving = channel.ReceiveAsyncForIdentityTest(child, expectedPid, expectedSid, Request,
            HelperOperation.StartService, "fixture-service", Started, () => Now, CancellationToken.None);
        var send = ServiceActionReceiptClient.SendAsync(channel.PipeName, Receipt(), CancellationToken.None).AsTask();

        Assert.Null(await receiving);
        Assert.Equal("client_identity_mismatch", channel.LastFailure);
        await Assert.ThrowsAnyAsync<IOException>(() => send);
    }

    [Fact]
    public async Task Child_exit_before_receipt_returns_unknown_without_acknowledgement()
    {
        using var channel = ServiceActionReceiptChannel.Create(TimeSpan.FromSeconds(5));
        using var child = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        var receiving = channel.ReceiveAsyncForIdentityTest(child, (uint)child.Id, identity.User!, Request,
            HelperOperation.StartService, "fixture-service", Started, () => Now, CancellationToken.None,
            simulatedChildExit: Task.CompletedTask);

        Assert.Null(await receiving);
        Assert.Equal("child_exited_before_receipt", channel.LastFailure);
    }

    [Fact]
    public async Task Remote_named_pipe_client_is_rejected()
    {
        using var channel = ServiceActionReceiptChannel.Create(TimeSpan.FromSeconds(2));
        using var child = Process.GetCurrentProcess();
        var receiving = channel.ReceiveAsync(child, Request, HelperOperation.StartService, "fixture-service",
            Started, () => Now, CancellationToken.None);
        using var remoteClient = new NamedPipeClientStream("localhost", channel.PipeName,
            PipeAccessRights.WriteData, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification,
            HandleInheritability.None);
        var connectFailure = await Record.ExceptionAsync(() => remoteClient.ConnectAsync(1000));
        Assert.True(connectFailure is IOException or UnauthorizedAccessException or TimeoutException,
            connectFailure?.ToString());
        Assert.Null(await receiving);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mismatched_or_late_receipt_is_unknown_and_gets_no_acknowledgement(bool late)
    {
        using var channel = ServiceActionReceiptChannel.Create(TimeSpan.FromSeconds(5));
        using var child = Process.GetCurrentProcess();
        var receipt = late ? Receipt() with { CompletedAtUtc = Now.AddSeconds(1) } : Receipt(request: Guid.NewGuid());
        var receiving = channel.ReceiveAsync(child, Request, HelperOperation.StartService, "fixture-service",
            Started, () => Now, CancellationToken.None);
        var send = ServiceActionReceiptClient.SendAsync(channel.PipeName, receipt, CancellationToken.None).AsTask();

        Assert.Null(await receiving);
        Assert.Equal("receipt_invalid", channel.LastFailure);
        await Assert.ThrowsAnyAsync<IOException>(() => send);
    }

    [Fact]
    public void Single_instance_limit_rejects_a_second_concurrent_server_instance()
    {
        using var channel = ServiceActionReceiptChannel.Create(TimeSpan.FromSeconds(2));
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(identity.User!,
            PipeAccessRights.ReadData | PipeAccessRights.WriteData | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        var secondInstanceError = Record.Exception(() => NamedPipeServerStreamAcl.Create(channel.PipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Message, PipeOptions.Asynchronous, 0, ServiceActionReceipt.MaximumMessageBytes + 1,
            security, HandleInheritability.None, (PipeAccessRights)0));
        Assert.True(secondInstanceError is IOException or UnauthorizedAccessException, secondInstanceError?.ToString());
    }

    [Fact]
    public void Receipt_requires_exact_request_action_and_alias()
    {
        var receipt = Receipt();
        Assert.True(receipt.Matches(Request, HelperOperation.StartService, "fixture-service", Started, Now));
        Assert.False(receipt.Matches(Guid.NewGuid(), HelperOperation.StartService, "fixture-service", Started, Now));
        Assert.False(receipt.Matches(Request, HelperOperation.StopService, "fixture-service", Started, Now));
        Assert.False(receipt.Matches(Request, HelperOperation.StartService, "other-alias", Started, Now));
        Assert.False(receipt.Matches(Request, HelperOperation.StartService, "fixture-service", Completed.AddSeconds(1), Now));
        Assert.False(receipt.Matches(Request, HelperOperation.StartService, "fixture-service", Started, Completed.AddSeconds(-1)));
    }
}
