using System.Security.Principal;
using HostAgent.Core.Policy;
using HostAgent.Core.Models.Remediation;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Security;

internal static class PolicyTransactionMutexProbe
{
    internal static int Run(string[] args)
    {
        if (args.Length is not (5 or 6) || !int.TryParse(args[3], out var timeoutMs) || timeoutMs is < 1 or > 30_000 ||
            !int.TryParse(args[4], out var holdMs) || holdMs is < 0 or > 5_000)
            return 2;
        string? releasePath = null;
        if (args.Length == 6)
        {
            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[1]));
            releasePath = Path.GetFullPath(args[5]);
            if (!string.Equals(Path.GetDirectoryName(releasePath), directory, StringComparison.OrdinalIgnoreCase)) return 2;
        }

        SecurityIdentifier serviceSid;
        try { serviceSid = new SecurityIdentifier(args[2]); }
        catch (ArgumentException) { return 2; }

        var result = PolicyGenerationTransactionMutex.TryAcquire(args[1], serviceSid,
            TimeSpan.FromMilliseconds(timeoutMs));
        Console.WriteLine(result.Status);
        if (result.Status != PolicyGenerationTransactionLockStatus.Acquired || result.Lease is null)
            return result.Status == PolicyGenerationTransactionLockStatus.Busy ? 10 : 11;

        using (result.Lease)
        {
            if (releasePath is null)
                Thread.Sleep(holdMs);
            else
            {
                var started = System.Diagnostics.Stopwatch.StartNew();
                while (!File.Exists(releasePath) && started.Elapsed < TimeSpan.FromSeconds(15))
                    Thread.Sleep(10);
                if (!File.Exists(releasePath)) return 12;
            }
        }
        return 0;
    }

    internal static int RunApply(string[] args)
    {
        if (args.Length != 4 || !int.TryParse(args[3], out var timeoutMs) || timeoutMs is < 1 or > 30_000)
            return 2;
        SecurityIdentifier serviceSid;
        try { serviceSid = new SecurityIdentifier(args[2]); }
        catch (ArgumentException) { return 2; }
        var journal = new PolicyGenerationJournalV2FileStore(Path.Combine(args[1], "policy-generation.journal"));
        var coordinator = new PolicyGenerationApplyCoordinator(journal,
            _ => throw new InvalidOperationException("projection_read_must_not_be_reached"),
            (_, _) => throw new InvalidOperationException("projection_write_must_not_be_reached"),
            () => PolicyGenerationTransactionMutex.TryAcquire(args[1], serviceSid, TimeSpan.FromMilliseconds(timeoutMs)));
        var result = coordinator.Apply(OperatingMode.Confirmation, false, false, serviceSid.Value);
        Console.WriteLine(result.Status);
        return result.Status == PolicyGenerationApplyStatus.Busy ? 10 : 12;
    }
}
