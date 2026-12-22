using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Security;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class PolicyGenerationTransactionMutexTests
{
    [Fact]
    public void Uses_the_complete_validated_install_directory_writer_set_and_global_path_identity()
    {
        var (directory, serviceSid) = CreateProtectedDirectory();
        try
        {
            var writers = HostAgentDataDirectory.GetValidatedWriterPrincipals(directory, serviceSid)
                .Select(sid => sid.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var expected = new[]
            {
                serviceSid,
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
            }.Select(sid => sid.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);

            Assert.True(expected.SetEquals(writers));
            Assert.StartsWith(@"Global\HostAgent.PolicyTransaction.", PolicyGenerationTransactionMutex.GetName(directory));
            Assert.Equal(PolicyGenerationTransactionMutex.GetName(directory),
                PolicyGenerationTransactionMutex.GetName(directory.ToUpperInvariant()));

            var result = PolicyGenerationTransactionMutex.TryAcquire(directory, serviceSid, TimeSpan.FromSeconds(1));
            Assert.Equal(PolicyGenerationTransactionLockStatus.Acquired, result.Status);
            Assert.False(Assert.IsType<PolicyGenerationTransactionMutexLease>(result.Lease).WasAbandoned);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Second_thread_gets_bounded_busy_result_while_install_mutex_is_owned()
    {
        var (directory, serviceSid) = CreateProtectedDirectory();
        try
        {
            var first = PolicyGenerationTransactionMutex.TryAcquire(directory, serviceSid, TimeSpan.FromSeconds(1));
            Assert.Equal(PolicyGenerationTransactionLockStatus.Acquired, first.Status);
            using (Assert.IsType<PolicyGenerationTransactionMutexLease>(first.Lease))
            {
                PolicyGenerationTransactionLockResult? second = null;
                var contender = new Thread(() =>
                    second = PolicyGenerationTransactionMutex.TryAcquire(directory, serviceSid, TimeSpan.FromMilliseconds(50)));
                contender.Start();
                Assert.True(contender.Join(TimeSpan.FromSeconds(2)));
                Assert.NotNull(second);
                Assert.Equal(PolicyGenerationTransactionLockStatus.Busy, second!.Status);
                Assert.Null(second.Lease);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Separate_process_cannot_enter_while_another_process_holds_install_mutex()
    {
        var (directory, serviceSid) = CreateProtectedDirectory();
        Process? owner = null;
        Process? contender = null;
        var releasePath = Path.Combine(directory, "release-owner");
        try
        {
            owner = StartMutexProbe(directory, serviceSid, timeoutMs: 2500, holdMs: 0, releasePath: releasePath);
            Assert.Equal("Acquired", await owner.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));

            File.WriteAllBytes(Path.Combine(directory, "policy-generation.journal"), []);
            contender = StartMutexProbe(directory, serviceSid, timeoutMs: 150, holdMs: 0, apply: true);
            Assert.Equal("Busy", await contender.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
            await contender.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(10, contender.ExitCode);

            File.WriteAllText(releasePath, "release");
            await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, owner.ExitCode);
        }
        finally
        {
            if (owner is { HasExited: false }) File.WriteAllText(releasePath, "release");
            foreach (var process in new[] { contender, owner })
            {
                if (process is null) continue;
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
                process.Dispose();
            }
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Reports_abandoned_mutex_as_owned_so_the_caller_can_validate_recovery_state()
    {
        var (directory, serviceSid) = CreateProtectedDirectory();
        try
        {
            var writers = HostAgentDataDirectory.GetValidatedWriterPrincipals(directory, serviceSid);
            using var mutex = MutexAcl.Create(false, PolicyGenerationTransactionMutex.GetName(directory), out _,
                PolicyGenerationTransactionMutex.CreateSecurity(writers));
            using var acquired = new ManualResetEventSlim();
            var owner = new Thread(() =>
            {
                _ = mutex.WaitOne();
                acquired.Set();
                // Thread exit deliberately abandons only the isolated test mutex.
            });
            owner.Start();
            Assert.True(acquired.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(owner.Join(TimeSpan.FromSeconds(2)));

            var result = PolicyGenerationTransactionMutex.TryAcquire(directory, serviceSid, TimeSpan.FromSeconds(1));
            Assert.True(result.Status == PolicyGenerationTransactionLockStatus.Acquired, result.Reason);
            Assert.True(Assert.IsType<PolicyGenerationTransactionMutexLease>(result.Lease).WasAbandoned);
            Assert.IsType<PolicyGenerationTransactionMutexLease>(result.Lease).Dispose();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Refuses_unprotected_directory_without_creating_a_mutex()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"host-agent-mutex-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var serviceSid = Assert.IsType<SecurityIdentifier>(identity.User);
            var result = PolicyGenerationTransactionMutex.TryAcquire(directory, serviceSid, TimeSpan.FromSeconds(1));
            Assert.Equal(PolicyGenerationTransactionLockStatus.Unavailable, result.Status);
            Assert.Null(result.Lease);
            Assert.Throws<WaitHandleCannotBeOpenedException>(() => Mutex.OpenExisting(
                PolicyGenerationTransactionMutex.GetName(directory)));
        }
        finally
        {
            Directory.Delete(directory);
        }
    }

    private static (string Directory, SecurityIdentifier ServiceSid) CreateProtectedDirectory()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = Assert.IsType<SecurityIdentifier>(identity.User);
        var directory = Path.Combine(Path.GetTempPath(), $"host-agent-mutex-{Guid.NewGuid():N}");
        HostAgentDataDirectory.EnsureSecure(directory, sid);
        return (directory, sid);
    }

    private static Process StartMutexProbe(string directory, SecurityIdentifier serviceSid, int timeoutMs, int holdMs,
        bool apply = false, string? releasePath = null)
    {
        var probe = Path.Combine(AppContext.BaseDirectory, "HostAgent.PipeProbe.dll");
        Assert.True(File.Exists(probe), $"Expected test probe at {probe}");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(probe);
        start.ArgumentList.Add(apply ? "isolated-policy-apply" : "isolated-policy-mutex");
        start.ArgumentList.Add(directory);
        start.ArgumentList.Add(serviceSid.Value);
        start.ArgumentList.Add(timeoutMs.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (!apply)
        {
            start.ArgumentList.Add(holdMs.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (releasePath is not null) start.ArgumentList.Add(releasePath);
        }
        return Process.Start(start) ?? throw new InvalidOperationException("policy_mutex_probe_start_failed");
    }
}
