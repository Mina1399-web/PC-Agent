using System.Text.Json;
using HostAgent.Cli;
using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed partial class PolicyGenerationJournalV2Tests
{
    [Fact]
    public void Recorded_epoch_cli_accepts_only_exact_readonly_shape_without_result_pipe()
    {
        string[] args = ["inspect-policy-recorded", TargetIdentity.ProductCode.ToString("D"),
            TargetIdentity.ServiceBinarySha256, TargetIdentity.HelperBinarySha256, "--quiescent"];
        Assert.True(CliApplication.IsRecordedEpochInspectionCommand(args, false));
        Assert.False(CliApplication.IsRecordedEpochInspectionCommand(args, true));
        Assert.False(CliApplication.IsRecordedEpochInspectionCommand(args[..^1], false));
        Assert.False(CliApplication.IsRecordedEpochInspectionCommand([..args, "extra"], false));
        Assert.False(CliApplication.IsRecordedEpochInspectionCommand(["inspect-policy-active", ..args.Skip(1)], false));
        Assert.False(CliApplication.IsRecordedEpochInspectionCommand([args[0], Guid.Empty.ToString("D"), ..args.Skip(2)], false));
        Assert.False(CliApplication.IsRecordedEpochInspectionCommand([args[0], "not-guid", ..args.Skip(2)], false));
        Assert.False(CliApplication.IsRecordedEpochInspectionCommand([args[0], args[1], "short", args[3], args[4]], false));
        Assert.False(CliApplication.IsRecordedEpochInspectionCommand([args[0], args[1], args[2], new string('G',64),args[4]], false));
        Assert.False(CliApplication.IsRecordedEpochInspectionCommand([..args[..^1], "quiescent"], false));
        Assert.Contains("recorded observation only; independent quiescence required; not authority", CliApplication.Usage);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void Recorded_epoch_cli_redacted_json_observation_only(int format)
    {
        var result = new PolicyDiagnosticEpochResult(PolicyDiagnosticEpochStatus.StableRecordedCommitmentOnly,
            Format:format, RecordCount:4, Generation:2);
        Assert.Equal(0,CliApplication.RecordedEpochInspectionExitCode(result));
        using var json=JsonDocument.Parse(JsonSerializer.Serialize(result));
        var root=json.RootElement;
        Assert.Equal(5,root.EnumerateObject().Count());
        Assert.Equal("StableRecordedCommitmentOnly",root.GetProperty("Status").GetString());
        Assert.True(root.GetProperty("RequiresIndependentQuiescenceEvidence").GetBoolean());
        Assert.Equal(format,root.GetProperty("Format").GetInt32());
        Assert.Equal(4,root.GetProperty("RecordCount").GetInt32());
        Assert.Equal(2UL,root.GetProperty("Generation").GetUInt64());
    }

    [Theory]
    [InlineData(PolicyDiagnosticEpochStatus.InvalidRequest)]
    [InlineData(PolicyDiagnosticEpochStatus.IdentityUnverified)]
    [InlineData(PolicyDiagnosticEpochStatus.CaptureUnverified)]
    [InlineData(PolicyDiagnosticEpochStatus.ContentRejected)]
    [InlineData(PolicyDiagnosticEpochStatus.Interrupted)]
    public void Recorded_epoch_cli_unavailable_status_never_returns_success(PolicyDiagnosticEpochStatus status)
    {
        var result=new PolicyDiagnosticEpochResult(status);
        Assert.Equal(1,CliApplication.RecordedEpochInspectionExitCode(result));
        using var json=JsonDocument.Parse(JsonSerializer.Serialize(result));
        Assert.Equal(status.ToString(),json.RootElement.GetProperty("Status").GetString());
        Assert.True(json.RootElement.GetProperty("RequiresIndependentQuiescenceEvidence").GetBoolean());
        Assert.Equal(JsonValueKind.Null,json.RootElement.GetProperty("Generation").ValueKind);
    }

    [Fact]
    public void Recorded_epoch_cli_inconsistent_success_shape_is_not_success()
    {
        foreach(var result in new []
        {
            new PolicyDiagnosticEpochResult(PolicyDiagnosticEpochStatus.StableRecordedCommitmentOnly),
            new PolicyDiagnosticEpochResult(PolicyDiagnosticEpochStatus.StableRecordedCommitmentOnly,1,1,1),
            new PolicyDiagnosticEpochResult(PolicyDiagnosticEpochStatus.StableRecordedCommitmentOnly,2,0,1),
            new PolicyDiagnosticEpochResult(PolicyDiagnosticEpochStatus.StableRecordedCommitmentOnly,3,1,0)
        }) Assert.Equal(1,CliApplication.RecordedEpochInspectionExitCode(result));
        // False declaration exits before OS access; no protected read is attempted by this test.
        Assert.Equal(PolicyDiagnosticEpochStatus.InvalidRequest,PolicyDiagnosticInspection.InspectRecordedEpoch(
            TargetIdentity.ProductCode.ToString("D"),TargetIdentity.ServiceBinarySha256,TargetIdentity.HelperBinarySha256,false).Status);
    }
}
