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
}
