using System.Globalization;
using HostAgent.DeviceControlCenter.Diagnostics;
using HostAgent.DeviceControlCenter.Localization;
using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Providers;
using HostAgent.DeviceControlCenter.Services;
using Xunit;

namespace HostAgent.DeviceControlCenter.Tests;

public sealed class ServiceAndSimulationTests
{
    [Fact]
    public async Task SimulatedService_ProducesFullSnapshot_AndStableSimulatedFlag()
    {
        var clock = new FixedTimeProvider(TestSnapshots.MeasuredAt);
        var service = DeviceCenterService.CreateSimulated(clock);

        var snapshot = await service.GetSnapshotAsync();

        Assert.True(service.IsSimulated);
        Assert.Equal(TestSnapshots.MeasuredAt, snapshot.MeasuredAt);
        Assert.Equal(TestSnapshots.MeasuredAt, snapshot.Overview.MeasuredAt);
        Assert.Equal(5, snapshot.Overview.Sections.Count);
        Assert.NotEmpty(snapshot.Audio.Endpoints);
        Assert.NotEmpty(snapshot.Bluetooth.Devices);
        Assert.NotEmpty(snapshot.Printers.Printers);
        Assert.NotEmpty(snapshot.Monitors.Monitors);
        Assert.NotEmpty(snapshot.Peripherals.Peripherals);
        Assert.All(snapshot.Audio.Endpoints, endpoint => Assert.Equal("simulated", endpoint.Source));
    }

    [Fact]
    public async Task SimulatedRefresh_DoesNotMutateState_AndReturnsSameData()
    {
        var clock = new FixedTimeProvider(TestSnapshots.MeasuredAt);
        var service = DeviceCenterService.CreateSimulated(clock);

        var first = await service.GetSnapshotAsync();
        var second = await service.GetSnapshotAsync();

        Assert.Equal(first.Audio.Endpoints.Count, second.Audio.Endpoints.Count);
        Assert.Equal(first.Bluetooth.Devices.Count, second.Bluetooth.Devices.Count);
        Assert.Equal(first.Printers.Printers.Count, second.Printers.Printers.Count);
        Assert.Equal(first.Monitors.Monitors.Count, second.Monitors.Monitors.Count);
        Assert.Equal(first.Peripherals.Peripherals.Count, second.Peripherals.Peripherals.Count);
        Assert.Equal(
            first.Audio.Endpoints.Select(endpoint => endpoint.Identity.StableId),
            second.Audio.Endpoints.Select(endpoint => endpoint.Identity.StableId));
    }

    [Fact]
    public async Task CancelledRefresh_ThrowsOperationCanceled()
    {
        var service = DeviceCenterService.CreateSimulated(new FixedTimeProvider(TestSnapshots.MeasuredAt));
        using var source = new CancellationTokenSource();
        source.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetSnapshotAsync(source.Token));
    }

    [Fact]
    public async Task AllSimulatedWrites_AreBlocked()
    {
        var service = DeviceCenterService.CreateSimulated(new FixedTimeProvider(TestSnapshots.MeasuredAt));
        var token = CancellationToken.None;
        var results = new List<OperationResult>
        {
            await service.Audio.SetEndpointVolumeAsync("sim-audio:playback:speakers", null, 0.5f, token),
            await service.Audio.SetEndpointMuteAsync("sim-audio:playback:speakers", null, true, token),
            await service.Audio.SetSessionVolumeAsync("sim-audio:playback:speakers", "sim-instance:media-player-1", null, 0.5f, token),
            await service.Audio.SetSessionMuteAsync("sim-audio:playback:speakers", "sim-instance:media-player-1", null, true, token),
            await service.Audio.SetDefaultEndpointAsync("sim-audio:playback:speakers", null, confirmed: true, token),
            await service.Audio.OpenSoundSettingsAsync(token),
            await service.Bluetooth.SetRadioAsync("sim-bt:radio-1", null, false, confirmed: true, token),
            await service.Bluetooth.PairAsync("sim-bt:mouse", null, confirmed: true, token),
            await service.Bluetooth.ConnectAsync("sim-bt:mouse", null, confirmed: true, token),
            await service.Bluetooth.DisconnectAsync("sim-bt:mouse", null, confirmed: true, token),
            await service.Bluetooth.RemoveAsync("sim-bt:mouse", null, confirmed: true, token),
            await service.Bluetooth.OpenSettingsAsync(token),
            await service.Printers.SetDefaultPrinterAsync("Simulated Office Printer", null, confirmed: true, token),
            await service.Printers.PauseJobAsync("Simulated Office Printer", null, 101, confirmed: true, token),
            await service.Printers.ResumeJobAsync("Simulated Office Printer", null, 101, confirmed: true, token),
            await service.Printers.CancelJobAsync("Simulated Office Printer", null, 101, confirmed: true, token),
            await service.Printers.OpenPrinterQueueAsync("Simulated Office Printer", null, token),
            await service.Printers.OpenPrinterSettingsAsync("Simulated Office Printer", token),
            await service.Monitors.OpenDisplaySettingsAsync(token),
            await service.Monitors.OpenDisplaySwitchAsync(token),
            await service.Monitors.OpenProjectionSettingsAsync(token),
            await service.Peripherals.OpenDeviceSettingsAsync("sim-periph:keyboard", token),
        };

        Assert.Equal(22, results.Count);
        Assert.All(results, result =>
        {
            Assert.Equal(OperationOutcome.SimulationBlocked, result.Outcome);
            Assert.Equal("ErrSimulationBlocked", result.MessageCode);
            Assert.False(result.IsSuccess);
        });
    }

    [Fact]
    public async Task ProviderFailure_IsIsolated_AndReportedAsIssue()
    {
        var service = new DeviceCenterService(
            new ThrowingAudioProvider(),
            DeviceCenterService.CreateSimulated().Bluetooth,
            DeviceCenterService.CreateSimulated().Printers,
            DeviceCenterService.CreateSimulated().Monitors,
            DeviceCenterService.CreateSimulated().Peripherals,
            new FixedTimeProvider(TestSnapshots.MeasuredAt));

        var snapshot = await service.GetSnapshotAsync();

        Assert.False(service.IsSimulated);
        Assert.Empty(snapshot.Audio.Endpoints);
        Assert.Contains(snapshot.Audio.Issues, issue => issue.Code == "IssueAccessDenied" && issue.IsBlocking);
        Assert.Equal("access_denied", snapshot.Audio.LimitationCode);
        Assert.NotEmpty(snapshot.Bluetooth.Devices);
        Assert.NotEmpty(snapshot.Printers.Printers);
        Assert.NotEmpty(snapshot.Monitors.Monitors);
        Assert.NotEmpty(snapshot.Peripherals.Peripherals);
        Assert.DoesNotContain(snapshot.Overview.Sections, section =>
            section.SectionCode != SectionCodes.Audio && section.Status == DeviceStatus.Error);
    }

    [Fact]
    public async Task ProviderApiFailure_IsReportedAsProviderFailed()
    {
        var service = new DeviceCenterService(
            new ThrowingAudioProvider(new InvalidOperationException("boom")),
            DeviceCenterService.CreateSimulated().Bluetooth,
            DeviceCenterService.CreateSimulated().Printers,
            DeviceCenterService.CreateSimulated().Monitors,
            DeviceCenterService.CreateSimulated().Peripherals,
            new FixedTimeProvider(TestSnapshots.MeasuredAt));

        var snapshot = await service.GetSnapshotAsync();

        Assert.Contains(snapshot.Audio.Issues, issue => issue.Code == "IssueProviderFailed" && issue.IsBlocking);
        Assert.Equal("provider_failed", snapshot.Audio.LimitationCode);
    }

    private sealed class ThrowingAudioProvider(Exception? exception = null) : IAudioProvider
    {
        private readonly Exception error = exception ?? new UnauthorizedAccessException("denied");

        public bool IsSimulated => false;

        public Task<AudioSnapshot> ReadAsync(CancellationToken cancellationToken) => Task.FromException<AudioSnapshot>(error);

        public Task<OperationResult> SetEndpointVolumeAsync(string endpointId, string? expectedFingerprint, float volume, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<OperationResult> SetEndpointMuteAsync(string endpointId, string? expectedFingerprint, bool muted, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<OperationResult> SetSessionVolumeAsync(string endpointId, string sessionInstanceId, string? expectedFingerprint, float volume, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<OperationResult> SetSessionMuteAsync(string endpointId, string sessionInstanceId, string? expectedFingerprint, bool muted, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<OperationResult> SetDefaultEndpointAsync(string endpointId, string? expectedFingerprint, bool confirmed, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<OperationResult> OpenSoundSettingsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}

public sealed class LocalizationTests
{
    [Theory]
    [InlineData("cs-CZ", "cs-CZ")]
    [InlineData("cs", "cs-CZ")]
    [InlineData("en-US", "en")]
    [InlineData("de-DE", "de")]
    [InlineData("fr-FR", "en")]
    [InlineData(null, "en")]
    public void LanguageSelection_NormalizesAndFallsBackToEnglish(string? input, string expected)
    {
        var localization = new DeviceCenterLocalization(input);

        Assert.Equal(expected, localization.LanguageCode);
    }

    [Fact]
    public void UnsupportedLanguage_Throws()
    {
        var localization = new DeviceCenterLocalization();

        Assert.Throws<ArgumentException>(() => localization.SelectLanguage("fr"));
    }

    [Fact]
    public void SameLanguage_DoesNotRaiseChanged_AndDifferentDoes()
    {
        var localization = new DeviceCenterLocalization("en");
        var changes = 0;
        localization.Changed += (_, _) => changes++;

        Assert.False(localization.SelectLanguage("en-US"));
        Assert.Equal(0, changes);
        Assert.True(localization.SelectLanguage("cs-CZ"));
        Assert.Equal(1, changes);
        Assert.Equal("cs-CZ", localization.LanguageCode);
    }

    [Fact]
    public void KnownKeys_AreLocalizedInAllThreeLanguages()
    {
        var keys = new[]
        {
            "AppTitle",
            "StatusAvailable",
            "StatusPartial",
            "StatusNotSupported",
            "StatusUnavailable",
            "StatusEmpty",
            "StatusStale",
            "StatusError",
            "NoSnapshotYet",
            "SectionItemSummary",
            "EmptySourceResult",
            "RefreshFailedPreviousIsStale",
            "ErrSimulationBlocked",
            "IssueAudioNoDefaultOutput",
            "IssuePrinterOffline",
            "PeripheralsHistorical",
            "MonitorsConnectionMiracast",
        };

        foreach (var key in keys)
        {
            Assert.True(DeviceCenterLocalization.HasKey(key), key);
            var czech = DeviceCenterLocalization.Text(CultureInfo.GetCultureInfo("cs-CZ"), key);
            var english = DeviceCenterLocalization.Text(CultureInfo.GetCultureInfo("en"), key);
            var german = DeviceCenterLocalization.Text(CultureInfo.GetCultureInfo("de"), key);
            Assert.False(string.IsNullOrWhiteSpace(czech));
            Assert.False(string.IsNullOrWhiteSpace(english));
            Assert.False(string.IsNullOrWhiteSpace(german));
        }
    }

    [Fact]
    public void CzechAndGermanDifferFromEnglish_ForCoreLabels()
    {
        var czech = DeviceCenterLocalization.Text(CultureInfo.GetCultureInfo("cs-CZ"), "SectionAudio");
        var english = DeviceCenterLocalization.Text(CultureInfo.GetCultureInfo("en"), "SectionAudio");
        var german = DeviceCenterLocalization.Text(CultureInfo.GetCultureInfo("de"), "SectionAudio");

        Assert.Equal("Zvuk a mikrofony", czech);
        Assert.Equal("Sound & Microphones", english);
        Assert.Equal("Ton & Mikrofone", german);
    }

    [Fact]
    public void UnknownKey_IsHandledWithoutCrashing()
    {
        Assert.Throws<ArgumentException>(() =>
            DeviceCenterLocalization.Text(CultureInfo.GetCultureInfo("cs-CZ"), "DefinitelyMissingKey"));
    }

    [Fact]
    public void CurrentUserLocalization_ResolvesSupportedLanguage()
    {
        var localization = DeviceCenterLocalization.ForCurrentUser();

        Assert.Contains(localization.LanguageCode, new[] { DeviceCenterLocalization.CzechCode, DeviceCenterLocalization.EnglishCode, DeviceCenterLocalization.GermanCode });
        Assert.Equal(3, DeviceCenterLocalization.Languages.Count);
    }
}
