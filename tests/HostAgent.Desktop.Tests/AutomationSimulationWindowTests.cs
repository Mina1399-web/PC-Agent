using System;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using HostAgent.AutomationCenter;
using HostAgent.Desktop;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class AutomationSimulationWindowTests
{
    [Theory]
    [InlineData("en", "SIMULATION ONLY")]
    [InlineData("cs-CZ", "POUZE SIMULACE")]
    [InlineData("de", "NUR SIMULATION")]
    public void Simulation_surface_is_synthetic_labeled_and_starts_blocked(string language, string simulationLabel)
    {
        RunSta(() =>
        {
            var window = CreateWindow(language);
            try
            {
                window.Show();
                Assert.Contains(simulationLabel, Text(window, "SimulationScopeText"), StringComparison.Ordinal);
                Assert.True(window.KillSwitchActive);
                Assert.False(window.IsCreatePreviewEnabled);
                Assert.False(window.IsConfirmEnabled);
                Assert.False(window.IsChecked);
                Assert.False(window.IsExecuteEnabled);
                Assert.Equal(new AutomationLocalization(CultureInfo.GetCultureInfo(language)).Text(AutomationTextKeys.PreviewEmpty), Text(window, "PreviewStatusText"));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Kill_switch_must_be_deliberately_disabled_before_a_preview_can_be_created()
    {
        RunSta(() =>
        {
            var window = CreateWindow("en");
            try
            {
                window.Show();
                Click(window, "CreatePreviewButton");
                Assert.Equal(0, window.AdapterExecuteCallCount);
                Assert.Contains("No active preview", Text(window, "PreviewStatusText"), StringComparison.Ordinal);
                Assert.False(window.IsConfirmEnabled);

                Click(window, "KillSwitchButton");
                Assert.False(window.KillSwitchActive);
                Click(window, "CreatePreviewButton");
                Assert.True(window.IsConfirmEnabled);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Preview_contains_exact_simulation_details_but_requires_fresh_confirmation()
    {
        RunSta(() =>
        {
            var window = CreateWindow("en");
            try
            {
                window.Show();
                EnableSimulation(window);
                Click(window, "CreatePreviewButton");

                var preview = Text(window, "PreviewStatusText");
                Assert.Matches("Preview ID: [0-9a-f]{32}", preview);
                Assert.Contains("Rule: " + new AutomationLocalization(CultureInfo.GetCultureInfo("en")).Describe(RuleId.LowFreeSpaceMaintenancePreview), preview, StringComparison.Ordinal);
                Assert.Contains("Action: Preview quarantine of current-user temporary files (simulation)", preview, StringComparison.Ordinal);
                Assert.Contains("Target: synthetic://workstation-demo (synthetic://workstation-demo)", preview, StringComparison.Ordinal);
                Assert.Contains("Expires: ", preview, StringComparison.Ordinal);
                Assert.Contains("SIMULATION", preview, StringComparison.Ordinal);
                Assert.True(window.IsConfirmEnabled);
                Assert.False(window.IsChecked);
                Assert.False(window.IsExecuteEnabled);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Scenario_and_switch_changes_invalidate_preview_and_confirmation()
    {
        RunSta(() =>
        {
            var window = CreateWindow("en");
            try
            {
                window.Show();
                EnableSimulation(window);
                Click(window, "CreatePreviewButton");
                window.SetConfirmedForTest(true);
                var choice = Assert.IsType<ComboBox>(window.FindName("ScenarioChoice"));
                choice.SelectedIndex = 1;
                Assert.False(window.IsConfirmEnabled);
                Assert.False(window.IsChecked);
                Assert.False(window.IsExecuteEnabled);
                Assert.Contains("No active preview", Text(window, "PreviewStatusText"), StringComparison.Ordinal);

                Click(window, "CreatePreviewButton");
                window.SetConfirmedForTest(true);
                Click(window, "KillSwitchButton");
                Assert.True(window.KillSwitchActive);
                Assert.False(window.IsConfirmEnabled);
                Assert.False(window.IsChecked);
                Assert.False(window.IsExecuteEnabled);
                Assert.Contains("No active preview", Text(window, "PreviewStatusText"), StringComparison.Ordinal);

                EnableSimulation(window);
                Assert.False(window.KillSwitchActive);
                Click(window, "CreatePreviewButton");
                Assert.True(window.IsConfirmEnabled);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Confirmed_simulation_waits_for_real_async_completion_and_resets_consent()
    {
        RunSta(() =>
        {
            var window = CreateWindow("en");
            try
            {
                window.Show();
                EnableSimulation(window);
                Click(window, "CreatePreviewButton");
                window.SetConfirmedForTest(true);
                Click(window, "ExecuteButton");

                Assert.False(window.IsScenarioEnabled);
                Assert.False(window.IsCreatePreviewEnabled);
                Assert.True(window.IsCancelEnabled);
                Assert.Contains("SIMULATION ONLY", Text(window, "ResultText"), StringComparison.Ordinal);
                Assert.Contains("Simulation running\u2026", Text(window, "ResultText"), StringComparison.Ordinal);

                PumpUntil(() => window.AdapterExecuteCallCount == 1);
                PumpUntil(() => window.IsCreatePreviewEnabled);
                var result = Text(window, "ResultText");
                Assert.Contains("SIMULATION ONLY", result, StringComparison.Ordinal);
                Assert.Contains("Simulation outcome: Simulation completed successfully", result, StringComparison.Ordinal);
                Assert.Contains("Possible cause: temporary files may contribute to low free space", result, StringComparison.Ordinal);
                Assert.Contains("Action: Preview quarantine of current-user temporary files (simulation)", result, StringComparison.Ordinal);
                Assert.Contains("Expected outcome: The user sees a simulated quarantine preview; real disk space freeing is not claimed.", result, StringComparison.Ordinal);
                Assert.False(window.IsChecked);
                Assert.False(window.IsConfirmEnabled);
                Assert.False(window.IsExecuteEnabled);
                Assert.True(window.IsScenarioEnabled);
                Assert.True(window.IsCreatePreviewEnabled);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData("en", "Simulation outcome: Simulation completed successfully", "Synthetic result check: Synthetic result matched the expectation.", "No real system change was performed or verified.")]
    [InlineData("cs-CZ", "Výsledek simulace: Simulace úspěšně dokončena", "Kontrola syntetického výsledku: Syntetický výsledek odpovídá očekávání.", "Nebyla provedena ani ověřena žádná skutečná změna systému.")]
    [InlineData("de", "Simulationsergebnis: Simulation erfolgreich abgeschlossen", "Prüfung des synthetischen Ergebnisses: Das synthetische Ergebnis entsprach der Erwartung.", "Es wurde keine echte Systemänderung durchgeführt oder verifiziert.")]
    public void Completed_receipt_explicitly_distinguishes_synthetic_match_from_live_verification(
        string language, string outcome, string syntheticCheck, string noRealChange)
    {
        RunSta(() =>
        {
            var window = CreateWindow(language);
            try
            {
                window.Show();
                EnableSimulation(window);
                Click(window, "CreatePreviewButton");
                window.SetConfirmedForTest(true);
                Click(window, "ExecuteButton");
                PumpUntil(() => window.IsCreatePreviewEnabled);

                var receipt = Text(window, "ResultText");
                Assert.Contains(outcome, receipt, StringComparison.Ordinal);
                Assert.Contains(syntheticCheck, receipt, StringComparison.Ordinal);
                Assert.Contains(noRealChange, receipt, StringComparison.Ordinal);
                Assert.DoesNotContain("Readback: ", receipt, StringComparison.Ordinal);
                Assert.DoesNotContain("Readback: Verified", receipt, StringComparison.Ordinal);
                Assert.Equal(1, window.AdapterExecuteCallCount);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Switching_on_cancels_in_flight_safe_simulation_and_reenables_controls()
    {
        RunSta(() =>
        {
            var window = CreateWindow("en");
            try
            {
                window.Show();
                EnableSimulation(window);
                Click(window, "CreatePreviewButton");
                window.SetConfirmedForTest(true);
                Click(window, "ExecuteButton");
                Click(window, "KillSwitchButton");

                Assert.True(window.KillSwitchActive);
                Assert.False(window.IsChecked);
                Assert.False(window.IsConfirmEnabled);
                Assert.False(window.IsExecuteEnabled);
                Assert.False(window.IsCancelEnabled);
                Assert.Contains("No active preview", Text(window, "PreviewStatusText"), StringComparison.Ordinal);

                PumpUntil(() => window.IsScenarioEnabled);
                Assert.False(window.IsCreatePreviewEnabled);
                EnableSimulation(window);
                var scenario = Assert.IsType<ComboBox>(window.FindName("ScenarioChoice"));
                scenario.SelectedIndex = 1;
                Click(window, "CreatePreviewButton");
                Assert.True(window.IsConfirmEnabled);
                Assert.Equal(1, window.AdapterExecuteCallCount);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Switch_on_after_completion_invalidates_stale_preview_and_blocks_execution()
    {
        RunSta(() =>
        {
            var window = CreateWindow("en");
            try
            {
                window.Show();
                EnableSimulation(window);
                Click(window, "CreatePreviewButton");
                window.SetConfirmedForTest(true);
                Click(window, "ExecuteButton");
                PumpUntil(() => window.AdapterExecuteCallCount == 1);
                PumpUntil(() => window.IsCreatePreviewEnabled);
                Click(window, "KillSwitchButton");
                window.SetConfirmedForTest(true);
                Click(window, "ExecuteButton");
                Assert.Equal(1, window.AdapterExecuteCallCount);
                Assert.False(window.IsConfirmEnabled);
                Assert.False(window.IsChecked);
                Assert.False(window.IsExecuteEnabled);
                Assert.Contains("No active preview", Text(window, "PreviewStatusText"), StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Cache_scenario_runs_only_its_own_synthetic_target_after_new_confirmation()
    {
        RunSta(() =>
        {
            var window = CreateWindow("en");
            try
            {
                window.Show();
                EnableSimulation(window);
                var choice = Assert.IsType<ComboBox>(window.FindName("ScenarioChoice"));
                choice.SelectedIndex = 1;
                Click(window, "CreatePreviewButton");
                Assert.Contains("synthetic://mock-cache-demo", Text(window, "PreviewStatusText"), StringComparison.Ordinal);
                Assert.False(window.IsExecuteEnabled);
                window.SetConfirmedForTest(true);
                Click(window, "ExecuteButton");
                PumpUntil(() => window.IsScenarioEnabled);
                Assert.Equal(1, window.AdapterExecuteCallCount);
                var result = Text(window, "ResultText");
                Assert.Contains("Simulation outcome: Simulation completed successfully", result, StringComparison.Ordinal);
                Assert.Contains("Simulate reversible synthetic cache reset", result, StringComparison.Ordinal);
                Assert.False(window.IsChecked);
                Assert.False(window.IsExecuteEnabled);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Cancel_does_not_release_controls_until_execution_has_settled()
    {
        RunSta(() =>
        {
            var window = CreateWindow("en");
            try
            {
                window.Show();
                EnableSimulation(window);
                Click(window, "CreatePreviewButton");
                window.SetConfirmedForTest(true);
                Click(window, "ExecuteButton");
                Click(window, "CancelButton");
                Assert.False(window.IsCancelEnabled);
                Assert.False(window.IsExecuteEnabled);
                Assert.False(window.IsChecked);
                PumpUntil(() => window.IsScenarioEnabled);
                Assert.True(window.IsCreatePreviewEnabled);
                Assert.False(window.IsConfirmEnabled);
                Assert.Equal(1, window.AdapterExecuteCallCount);
                Assert.Contains("SIMULATION ONLY", Text(window, "ResultText"), StringComparison.Ordinal);
                Assert.Contains("Simulation outcome: Uncertain", Text(window, "ResultText"), StringComparison.Ordinal); // Cancellation after dispatch is deliberately uncertain, not success.
            }
            finally
            {
                window.Close();
            }
        });
    }
    [Fact]
    public void Orbit_route_exposes_simulation_without_replacing_device_center()
    {
        RunSta(() =>
        {
            var view = new SituationSubsystemView();
            var requested = new System.Collections.Generic.List<string>();
            view.AutomationSimulationRequested += () => requested.Add("automation");
            view.DeviceCenterRequested += () => requested.Add("device-center");
            var automation = Assert.IsType<Button>(view.FindName("OrbitAutomationSimulationButton"));
            var deviceCenter = Assert.IsType<Button>(view.FindName("OrbitDeviceCenterButton"));
            automation.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            deviceCenter.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(["automation", "device-center"], requested);
        });
    }

    private static void RunSta(Action action) => StaTest.RunAsync(action, TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();

    private static AutomationSimulationWindow CreateWindow(string language) =>
        new(new AutomationLocalization(CultureInfo.GetCultureInfo(language)));

    private static void EnableSimulation(AutomationSimulationWindow window) => Click(window, "KillSwitchButton");

    private static string Text(Window window, string name) =>
        Assert.IsType<System.Windows.Controls.TextBlock>(window.FindName(name)).Text;

    private static void Click(Window window, string name) =>
        Assert.IsType<Button>(window.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void PumpUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            DrainDispatcher();
            Thread.Sleep(10);
        }

        Assert.True(condition());
    }

    private static void DrainDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }
}