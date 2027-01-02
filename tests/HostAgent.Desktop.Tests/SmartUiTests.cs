using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using HostAgent.Core.Models.Telemetry;
using HostAgent.Desktop;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Collectors;
using HostAgent.Infrastructure.Dashboard;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class SmartUiTests
{
    [Theory]
    [InlineData("unavailable", "SmartPredictionUnavailable")]
    [InlineData("FailurePredicted", "SmartFailurePredicted")]
    [InlineData("NoFailurePredicted", "SmartNoFailurePredicted")]
    public Task Smart_result_is_visible_and_translates_without_repeating_the_probe(string state, string key) => StaTest.RunAsync(() =>
    {
        var now = DateTimeOffset.UtcNow;
        DiskHealthTelemetry[] values = state == "unavailable" ? [] :
            [new DiskHealthTelemetry("PhysicalDrive0", state, null) { ObservedAtUtc = now }];
        var coverage = new DiskHealthCoverage(DiskHealthCoverage.StoragePredictFailureSource,
            now.AddSeconds(-1), state == "unavailable" ? null : now,
            state == "unavailable" ? DiskHealthCoverage.Unavailable : DiskHealthCoverage.DeviceScoped,
            state == "unavailable" ? DiskHealthCoverage.NoSupportedResponses : DiskHealthCoverage.BoundedIndexScan,
            state == "unavailable" ? null : DiskHealthCoverage.CandidateIndexLimit,
            state == "unavailable" ? null : values.Length);
        var reader = new Reader(new DiskHealthReadResult(coverage, values));
        var language = TestLocalization.Czech();
        var controller = new DashboardController((_, _) => ValueTask.FromResult(AdminProtocol.Reply(false, "view_unavailable")));
        var window = new MainWindow(controller, language, reader);
        try
        {
            window.Show();
            ((Button)window.FindName("SmartReadButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var text = (TextBlock)window.FindName("SmartResultText");
            Assert.Equal(language.Text(key, "PhysicalDrive0"), text.Text);
            language.SelectLanguage("de");
            Assert.Equal(language.Text(key, "PhysicalDrive0"), text.Text);
            Assert.Equal(1, reader.Calls);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Local_windows_nvme_status_is_separate_click_only_localized_and_expires() => StaTest.RunAsync(() =>
    {
        var clock = DateTimeOffset.UtcNow;
        var smart = new Reader(new(new(DiskHealthCoverage.StoragePredictFailureSource, clock, null,
            DiskHealthCoverage.Unavailable, DiskHealthCoverage.NoSupportedResponses, null, null), []));
        var nvme = new NvmeReader(new(NvmeOsStatus.Available, clock, [new(0, NvmeOsHealth.Healthy, new ushort[] { 53264 })]));
        var language = TestLocalization.Czech();
        var controller = new DashboardController((_, _) => ValueTask.FromResult(AdminProtocol.Reply(false, "view_unavailable")));
        var window = new MainWindow(controller, language, smart, WindowsAdministration.Read, utcNow: () => clock, nvmeOsStatusReader: nvme);
        try
        {
            window.Show();
            var smartText = (TextBlock)window.FindName("SmartResultText");
            var nvmeText = (TextBlock)window.FindName("NvmeOsStatusResultText");
            Assert.Equal(0, smart.Calls);
            Assert.Equal(language.Text("SmartNotRead"), smartText.Text);
            Assert.Equal(language.Text("NvmeOsStatusNotRead"), nvmeText.Text);
            Assert.Equal(0, nvme.Calls);
            ((Button)window.FindName("SmartReadButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(language.Text("SmartPredictionUnavailable"), smartText.Text);
            Assert.Equal(0, nvme.Calls);
            ((Button)window.FindName("NvmeOsStatusReadButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Contains(language.Text("NvmeOsStatusSource"), nvmeText.Text);
            Assert.Contains(language.Text("NvmeOsStatusDisk", 0, language.Text("NvmeOsHealthHealthy"), "53264"), nvmeText.Text);
            Assert.Equal(language.Text("SmartPredictionUnavailable"), smartText.Text);
            foreach(var code in new[] {"en", "de", "cs-CZ"})
            {
                language.SelectLanguage(code);
                Assert.Contains(language.Text("NvmeOsStatusSource"), nvmeText.Text);
                Assert.Contains(language.Text("NvmeOsHealthHealthy"), nvmeText.Text);
                Assert.Equal(language.Text("SmartPredictionUnavailable"), smartText.Text);
            }
            clock = clock.AddMinutes(4);
            language.SelectLanguage("en");
            Assert.Contains(language.Text("NvmeOsStatusUnknown"), nvmeText.Text);
            Assert.DoesNotContain(language.Text("NvmeOsHealthHealthy"), nvmeText.Text);
            Assert.Equal(1, nvme.Calls);
            Assert.Equal(1, smart.Calls);
        }
        finally { window.Close(); }
    });

    private sealed class NvmeReader(NvmeOsStatusReport result) : INvmeOsStatusReader
    {
        public int Calls { get; private set; }
        public ValueTask<NvmeOsStatusReport> ReadAsync(CancellationToken cancellationToken)
        { Calls++; return ValueTask.FromResult(result); }
    }

    private sealed class Reader(DiskHealthReadResult result) : IDiskHealthReader
    {
        public int Calls { get; private set; }
        public ValueTask<DiskHealthReadResult> ReadAsync(CancellationToken cancellationToken)
        { Calls++; return ValueTask.FromResult(result); }
    }
}
