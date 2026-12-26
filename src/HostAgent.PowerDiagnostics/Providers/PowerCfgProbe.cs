using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using HostAgent.PowerDiagnostics.Models;

namespace HostAgent.PowerDiagnostics.Providers;

internal sealed record PowerCfgTimeouts(
    uint? AcSleepSeconds,
    uint? DcSleepSeconds,
    uint? AcDisplaySeconds,
    uint? DcDisplaySeconds);

internal sealed record PowerCfgSleepStates(
    IReadOnlyList<string> Available,
    IReadOnlyList<string> Unavailable,
    bool Parsed);

internal static partial class PowerCfgProbe
{
    private const string SleepIdleTimeoutGuid = "29f6c1db-86da-48c5-9fdb-f2b67b1f44da";
    private const string DisplayIdleTimeoutGuid = "3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e";

    internal static async Task<PowerCfgRaw> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var failures = new List<string>();

        var activeResult = await RunAsync("/getactivescheme", cancellationToken).ConfigureAwait(false);
        var activeGuid = activeResult.Succeeded ? ParseActiveSchemeGuid(activeResult.Output) : null;
        if (!activeResult.Succeeded)
            failures.Add(activeResult.FailureCode!);
        else if (activeGuid is null)
            failures.Add("PowerCfg_getactivescheme_unparsed");

        var queryResult = await RunAsync("/query SCHEME_CURRENT", cancellationToken).ConfigureAwait(false);
        var timeouts = queryResult.Succeeded ? ParseQueryTimeouts(queryResult.Output) : new PowerCfgTimeouts(null, null, null, null);
        var queryParsed = timeouts.AcSleepSeconds is not null
            && timeouts.DcSleepSeconds is not null
            && timeouts.AcDisplaySeconds is not null
            && timeouts.DcDisplaySeconds is not null;
        if (!queryResult.Succeeded)
            failures.Add(queryResult.FailureCode!);
        else if (!queryParsed)
            failures.Add("PowerCfg_query_unparsed");
        else if (activeResult.Succeeded && activeGuid is not null)
        {
            var currentResult = await RunAsync("/query SCHEME_CURRENT", cancellationToken).ConfigureAwait(false);
            if (currentResult.Succeeded)
            {
                var currentGuid = ParseActiveSchemeGuid(currentResult.Output);
                if (currentGuid is not null && currentGuid != activeGuid)
                    failures.Add("PowerCfg_active_scheme_changed");
            }
        }

        var availabilityResult = await RunAsync("/a", cancellationToken).ConfigureAwait(false);
        var sleepStates = availabilityResult.Succeeded
            ? ParseSleepStates(availabilityResult.Output)
            : new PowerCfgSleepStates([], [], false);
        if (!availabilityResult.Succeeded)
            failures.Add(availabilityResult.FailureCode!);
        else if (!sleepStates.Parsed)
            failures.Add("PowerCfg_a_unparsed");

        var getActiveSucceeded = activeResult.Succeeded && activeGuid is not null;
        var querySucceeded = queryResult.Succeeded && queryParsed;
        var availabilitySucceeded = availabilityResult.Succeeded && sleepStates.Parsed;
        return new PowerCfgRaw(
            getActiveSucceeded,
            querySucceeded,
            availabilitySucceeded,
            activeGuid,
            null,
            timeouts.AcSleepSeconds,
            timeouts.DcSleepSeconds,
            timeouts.AcDisplaySeconds,
            timeouts.DcDisplaySeconds,
            sleepStates.Available,
            sleepStates.Unavailable,
            failures);
    }

    internal static Guid? ParseActiveSchemeGuid(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return null;
        var match = GuidRegex().Match(output);
        return match.Success && Guid.TryParse(match.Value, out var guid) ? guid : null;
    }

    internal static PowerCfgTimeouts ParseQueryTimeouts(string output)
    {
        uint? acSleep = null;
        uint? dcSleep = null;
        uint? acDisplay = null;
        uint? dcDisplay = null;
        var current = QuerySetting.None;

        foreach (var rawLine in SplitLines(output))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("Power Setting GUID:", StringComparison.OrdinalIgnoreCase))
            {
                current = line.Contains(SleepIdleTimeoutGuid, StringComparison.OrdinalIgnoreCase) ? QuerySetting.Sleep
                    : line.Contains(DisplayIdleTimeoutGuid, StringComparison.OrdinalIgnoreCase) ? QuerySetting.Display
                    : QuerySetting.None;
                continue;
            }

            if (line.StartsWith("GUID Alias:", StringComparison.OrdinalIgnoreCase))
            {
                var alias = line["GUID Alias:".Length..].Trim();
                if (alias.Equals("STANDBYIDLE", StringComparison.OrdinalIgnoreCase))
                    current = QuerySetting.Sleep;
                else if (alias.Equals("VIDEOIDLE", StringComparison.OrdinalIgnoreCase))
                    current = QuerySetting.Display;
                else if (current is QuerySetting.Sleep or QuerySetting.Display && !alias.Equals("STANDBYIDLE", StringComparison.OrdinalIgnoreCase) && !alias.Equals("VIDEOIDLE", StringComparison.OrdinalIgnoreCase))
                    current = QuerySetting.None;
                continue;
            }

            if (current == QuerySetting.None)
                continue;

            if (line.Contains("AC", StringComparison.OrdinalIgnoreCase) && TryParseHexIndex(line, out var acValue))
            {
                if (current == QuerySetting.Sleep)
                    acSleep = acValue;
                else
                    acDisplay = acValue;
            }
            else if (line.Contains("DC", StringComparison.OrdinalIgnoreCase) && TryParseHexIndex(line, out var dcValue))
            {
                if (current == QuerySetting.Sleep)
                    dcSleep = dcValue;
                else
                    dcDisplay = dcValue;
            }
        }

        return new PowerCfgTimeouts(acSleep, dcSleep, acDisplay, dcDisplay);
    }

    internal static PowerCfgSleepStates ParseSleepStates(string output)
    {
        var available = new List<string>();
        var unavailable = new List<string>();
        var section = AvailabilitySection.None;

        foreach (var rawLine in SplitLines(output))
        {
            if (rawLine.Length == 0 || rawLine[0] == '\t')
                continue;

            var line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            if (line.Contains("not available", StringComparison.OrdinalIgnoreCase))
            {
                section = AvailabilitySection.Unavailable;
                continue;
            }

            if (line.Contains("available on this system", StringComparison.OrdinalIgnoreCase)
                || line.Contains("are available", StringComparison.OrdinalIgnoreCase))
            {
                section = AvailabilitySection.Available;
                continue;
            }

            if (section == AvailabilitySection.None)
                continue;

            var state = MatchState(line);
            if (state is null)
                continue;
            if (section == AvailabilitySection.Available)
                available.Add(state);
            else
                unavailable.Add(state);
        }

        return new PowerCfgSleepStates(available, unavailable, section != AvailabilitySection.None);
    }

    private static string? MatchState(string line)
    {
        if (line.StartsWith("Standby (S1)", StringComparison.OrdinalIgnoreCase))
            return "S1";
        if (line.StartsWith("Standby (S2)", StringComparison.OrdinalIgnoreCase))
            return "S2";
        if (line.StartsWith("Standby (S3)", StringComparison.OrdinalIgnoreCase))
            return "S3";
        if (line.StartsWith("Standby (S0 Low Power Idle)", StringComparison.OrdinalIgnoreCase))
            return "S0";
        if (line.Equals("Hibernate", StringComparison.OrdinalIgnoreCase))
            return "Hibernate";
        if (line.Equals("Fast Startup", StringComparison.OrdinalIgnoreCase))
            return "FastStartup";
        if (line.Equals("Hybrid Sleep", StringComparison.OrdinalIgnoreCase))
            return "HybridSleep";
        return null;
    }

    private static bool TryParseHexIndex(string line, out uint value)
    {
        value = 0;
        var match = HexIndexRegex().Match(line);
        return match.Success
            && uint.TryParse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    private static IEnumerable<string> SplitLines(string output) =>
        output.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

    private static async Task<CommandResult> RunAsync(string arguments, CancellationToken cancellationToken)
    {
        var path = Path.Combine(Environment.SystemDirectory, "powercfg.exe");
        if (!File.Exists(path))
            return CommandResult.Failed("PowerCfg_not_found");

        var startInfo = new ProcessStartInfo
        {
            FileName = path,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                return CommandResult.Failed("PowerCfg_start_failed");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return CommandResult.Failed("PowerCfg_start_failed");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var outputTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errorTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var output = await outputTask.ConfigureAwait(false);
            var error = await errorTask.ConfigureAwait(false);
            if (process.ExitCode != 0)
                return CommandResult.Failed("PowerCfg_exit_" + process.ExitCode.ToString(CultureInfo.InvariantCulture), output, error);
            return new CommandResult(true, output, null, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryKill(process);
            throw;
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            return CommandResult.Failed("PowerCfg_timeout");
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
        }
    }

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidRegex();

    [GeneratedRegex("0x([0-9a-fA-F]{1,8})")]
    private static partial Regex HexIndexRegex();

    private enum QuerySetting
    {
        None,
        Sleep,
        Display
    }

    private enum AvailabilitySection
    {
        None,
        Available,
        Unavailable
    }

    private sealed record CommandResult(bool Succeeded, string Output, string? FailureCode, string? Error)
    {
        public static CommandResult Failed(string failureCode, string output = "", string? error = null) =>
            new(false, output, failureCode, error);
    }
}
