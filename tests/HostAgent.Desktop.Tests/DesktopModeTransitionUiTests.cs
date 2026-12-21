using System.Windows.Controls;
using HostAgent.Core.Dashboard;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Dashboard;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class DesktopModeTransitionUiTests
{
    [Fact]
    public Task Developer_consent_cancel_and_confirmation_leave_one_consistent_mode() => StaTest.RunAsync(() =>
    {
        var localization = TestLocalization.CzechStandard();
        var consentCalls = 0;
        var acceptConsent = false;
        var window = new MainWindow(
            new DashboardController((_, _) => ValueTask.FromResult(AdminProtocol.Reply(false, "unavailable"))),
            localization,
            null,
            _ => new WindowsInventory([]),
            () =>
            {
                consentCalls++;
                return acceptConsent;
            });
        try
        {
            window.Show();
            var modeButton = Assert.IsType<Button>(window.FindName("DesktopModeButton"));

            Assert.False(window.RequestDesktopMode(DesktopMode.Developer));
            Assert.Equal(DesktopMode.Standard, window.CurrentDesktopMode);
            Assert.Equal(DesktopMode.Standard, localization.ReadDesktopMode());
            Assert.Equal(1, consentCalls);

            acceptConsent = true;
            Assert.True(window.RequestDesktopMode(DesktopMode.Developer));
            Assert.Equal(DesktopMode.Developer, window.CurrentDesktopMode);
            Assert.Equal(DesktopMode.Developer, localization.ReadDesktopMode());
            Assert.Equal(localization.Text("DesignModeDeveloperActive"), modeButton.Content);
            Assert.True(window.IsEnabled);
            Assert.Equal(2, consentCalls);

            Assert.True(window.RequestDesktopMode(DesktopMode.Developer));
            Assert.Equal(2, consentCalls);
            Assert.Equal(DesktopMode.Developer, window.CurrentDesktopMode);
        }
        finally
        {
            window.Close();
        }
    });
}
