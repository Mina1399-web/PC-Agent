using System.Diagnostics;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class OfflineUnsignedBetaWixVersionTests
{
    [Theory]
    [InlineData("5.0.2+aa65968c", 0)]
    [InlineData("5.0.3+aa65968c", 1)]
    [InlineData("5.0.2+aa65968d", 1)]
    public async Task Offline_wix_cli_version_must_match_pinned_version_and_source_build(string cliOutput, int expectedExitCode)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        var module = Path.Combine(root, "tools", "signing", "OfflineUnsignedBeta.psm1");
        var pins = Path.Combine(root, "tools", "signing", "SubmissionInputs.psd1");
        var command = "$ErrorActionPreference='Stop'; " +
            $"Import-Module -Name {Quote(module)} -Force; " +
            $"$pins = Import-PowerShellDataFile -LiteralPath {Quote(pins)}; " +
            "try { " +
            $"Assert-OfflineWixVersion -Output @({Quote(cliOutput)}) -ExitCode 0 -Pins $pins; " +
            "exit 0 } catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }";
        var info = new ProcessStartInfo("pwsh.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", command })
            info.ArgumentList.Add(argument);

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        _ = await output;

        Assert.Equal(expectedExitCode, process.ExitCode);
        if (expectedExitCode != 0)
            Assert.Contains("beta_offline_wix_version_mismatch", await error);
    }

    private static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
}
