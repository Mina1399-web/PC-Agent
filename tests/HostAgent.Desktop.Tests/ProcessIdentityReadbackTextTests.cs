using System;
using Xunit;
using HostAgent.Core.Models.Incidents;
using HostAgent.Core.Models.Remediation;
using HostAgent.Infrastructure.Collectors;

namespace HostAgent.Desktop.Tests;

public sealed class ProcessIdentityReadbackTextTests
{
    private static readonly DateTimeOffset Completed = DateTimeOffset.Parse("2026-12-11T12:00:00Z");
    private static readonly DateTimeOffset Now = Completed.AddSeconds(10);
    private const string IncidentId = "0123456789abcdef0123456789abcdef";
    private const int ProcessId = 1234;
    private const long StartTicks = 639010368000000000;

    [Theory]
    [InlineData("cs-CZ")]
    [InlineData("en")]
    [InlineData("de")]
    public void Readback_summary_is_localized_and_does_not_expose_technical_reason(string language)
    {
        var localization = TestLocalization.Czech();
        localization.SelectLanguage(language);
        var text = ProcessIdentityReadbackText.Describe(Create(ProcessIdentityReadbackState.Present),
            IncidentId, ProcessId, StartTicks, Now, localization);

        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.DoesNotContain("same_identity_running", text, StringComparison.Ordinal);
        Assert.DoesNotContain(IncidentId, text, StringComparison.Ordinal);
        Assert.DoesNotContain(ProcessId.ToString(), text, StringComparison.Ordinal);
        if (language == "cs-CZ")
        {
            Assert.Contains("stále spuštěný", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("nepotvrzuje", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Denied_and_unavailable_readbacks_are_never_described_as_success()
    {
        var localization = TestLocalization.Czech();
        var denied = ProcessIdentityReadbackText.Describe(
            Create(ProcessIdentityReadbackState.Unknown, "access_denied"),
            IncidentId, ProcessId, StartTicks, Now, localization);
        var unavailable = ProcessIdentityReadbackText.Describe(null,
            IncidentId, ProcessId, StartTicks, Now, localization);

        Assert.Contains("nedovolil ověřit", denied, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("nepotvrzený", denied, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("nepodařilo se ověřit", unavailable, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("nepotvrzený", unavailable, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Stale_or_wrong_target_readback_falls_back_to_unverified_copy()
    {
        var localization = TestLocalization.Czech();
        var stale = Create(ProcessIdentityReadbackState.OriginalIdentityNotObserved,
            "same_identity_exited", sampledAt: Now - ProcessIdentityReadback.MaximumAge - TimeSpan.FromSeconds(1));
        var wrongTarget = Create(ProcessIdentityReadbackState.OriginalIdentityNotObserved,
            "same_identity_exited", processId: ProcessId + 1);

        var staleText = ProcessIdentityReadbackText.Describe(stale, IncidentId, ProcessId, StartTicks, Now, localization);
        var wrongTargetText = ProcessIdentityReadbackText.Describe(wrongTarget, IncidentId, ProcessId, StartTicks, Now, localization);

        Assert.Equal(localization.Text("ProcessIdentityReadbackUnavailable"), staleText);
        Assert.Equal(localization.Text("ProcessIdentityReadbackUnavailable"), wrongTargetText);
    }

    [Fact]
    public void Confirmed_process_termination_reads_back_only_the_pinned_identity_after_completion()
    {
        var reader = new FakeReader(Create(ProcessIdentityReadbackState.OriginalIdentityNotObserved, "same_identity_exited"));

        var result = ProcessIdentityReadbackText.ObserveAfterConfirmedTermination(true, HelperOperation.TerminateProcess,
            IncidentId, ProcessId, StartTicks, Completed, reader);

        Assert.NotNull(result);
        Assert.Equal(1, reader.ReadCount);
        Assert.Equal(IncidentId, reader.IncidentId);
        Assert.Equal(ProcessId, reader.ProcessId);
        Assert.Equal(StartTicks, reader.StartTimeUtcTicks);
        Assert.Equal(Completed, reader.ActionCompletedAtUtc);
    }

    [Theory]
    [InlineData(false, HelperOperation.TerminateProcess, ProcessId, StartTicks)]
    [InlineData(true, HelperOperation.StartService, ProcessId, StartTicks)]
    [InlineData(true, HelperOperation.TerminateProcess, null, StartTicks)]
    [InlineData(true, HelperOperation.TerminateProcess, ProcessId, null)]
    public void Unconfirmed_other_or_incomplete_action_never_starts_a_readback(
        bool actionConfirmed, HelperOperation operation, int? processId, long? startTimeUtcTicks)
    {
        var reader = new FakeReader(Create(ProcessIdentityReadbackState.Present, "same_identity_running"));

        var result = ProcessIdentityReadbackText.ObserveAfterConfirmedTermination(actionConfirmed, operation,
            IncidentId, processId, startTimeUtcTicks, Completed, reader);

        Assert.Null(result);
        Assert.Equal(0, reader.ReadCount);
    }

    private sealed class FakeReader(ProcessIdentityReadback result) : IProcessIdentityReadbackReader
    {
        public int ReadCount { get; private set; }
        public string? IncidentId { get; private set; }
        public int ProcessId { get; private set; }
        public long StartTimeUtcTicks { get; private set; }
        public DateTimeOffset ActionCompletedAtUtc { get; private set; }

        public ProcessIdentityReadback Observe(string incidentId, int processId, long startTimeUtcTicks,
            DateTimeOffset actionCompletedAtUtc)
        {
            ReadCount++;
            IncidentId = incidentId;
            ProcessId = processId;
            StartTimeUtcTicks = startTimeUtcTicks;
            ActionCompletedAtUtc = actionCompletedAtUtc;
            return result;
        }
    }

    private static ProcessIdentityReadback Create(
        ProcessIdentityReadbackState state,
        string? reason = null,
        int processId = ProcessId,
        DateTimeOffset? sampledAt = null) => new(
            IncidentId, processId, StartTicks, Completed, sampledAt ?? Completed.AddSeconds(1), state,
            reason ?? (state switch
            {
                ProcessIdentityReadbackState.Present => "same_identity_running",
                ProcessIdentityReadbackState.OriginalIdentityNotObserved => "same_identity_exited",
                _ => "readback_unavailable"
            }),
            ProcessIdentityReadback.WindowsProcessHandleSource);
}
