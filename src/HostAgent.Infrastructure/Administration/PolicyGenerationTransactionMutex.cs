using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using HostAgent.Infrastructure.Security;

namespace HostAgent.Infrastructure.Administration;

internal enum PolicyGenerationTransactionLockStatus
{
    Acquired,
    Busy,
    Unavailable
}

internal sealed record PolicyGenerationTransactionLockResult(
    PolicyGenerationTransactionLockStatus Status,
    string Reason,
    IPolicyGenerationTransactionLease? Lease = null);

internal interface IPolicyGenerationTransactionLease : IDisposable
{
    bool WasAbandoned { get; }
}

/// <summary>
/// A cross-session transaction mutex for an installation. Its DACL is derived only after the
/// protected policy directory has passed HostAgentDataDirectory's exact ACL validation. The
/// mutex serializes callers; protected policy-file ACLs remain the authorization boundary.
/// </summary>
internal static class PolicyGenerationTransactionMutex
{
    private static readonly TimeSpan MaximumWait = TimeSpan.FromSeconds(30);
    // MutexAcl.Create opens an existing named mutex with full access. The same three
    // principals already have FullControl on the protected policy directory; no principal
    // is added here, and file ACLs remain the policy-write authorization boundary.
    private const MutexRights RequiredRights = MutexRights.FullControl;

    internal static PolicyGenerationTransactionLockResult TryAcquire(
        string policyDirectory,
        SecurityIdentifier serviceSid,
        TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero || timeout > MaximumWait)
            return new(PolicyGenerationTransactionLockStatus.Unavailable, "policy_transaction_lock_timeout_invalid");

        Mutex? mutex = null;
        try
        {
            var writers = HostAgentDataDirectory.GetValidatedWriterPrincipals(policyDirectory, serviceSid);
            var name = GetName(policyDirectory);
            mutex = MutexAcl.Create(false, name, out _, CreateSecurity(writers));
            ValidateSecurity(name, writers);

            try
            {
                if (!mutex.WaitOne(timeout))
                {
                    mutex.Dispose();
                    return new(PolicyGenerationTransactionLockStatus.Busy, "policy_transaction_lock_busy");
                }

                return new(PolicyGenerationTransactionLockStatus.Acquired, "policy_transaction_lock_acquired",
                    new PolicyGenerationTransactionMutexLease(mutex, wasAbandoned: false));
            }
            catch (AbandonedMutexException)
            {
                // WaitOne grants ownership before reporting abandonment. The transaction caller
                // must inspect journal and both projections while this lease is held.
                return new(PolicyGenerationTransactionLockStatus.Acquired, "policy_transaction_lock_abandoned",
                    new PolicyGenerationTransactionMutexLease(mutex, wasAbandoned: true));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            System.Security.SecurityException or ArgumentException or InvalidOperationException or
            System.ComponentModel.Win32Exception)
        {
            mutex?.Dispose();
            return new(PolicyGenerationTransactionLockStatus.Unavailable,
                $"policy_transaction_lock_unavailable:{error.GetType().Name}");
        }
    }

    internal static string GetName(string policyDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(policyDirectory);
        var canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(policyDirectory)).ToUpperInvariant();
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        return $@"Global\HostAgent.PolicyTransaction.{digest}";
    }

    internal static MutexSecurity CreateSecurity(IReadOnlyCollection<SecurityIdentifier> writers)
    {
        if (writers.Count == 0)
            throw new UnauthorizedAccessException("policy_transaction_writer_acl_empty");

        var security = new MutexSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in writers)
            security.AddAccessRule(new MutexAccessRule(sid, RequiredRights, AccessControlType.Allow));
        return security;
    }

    private static void ValidateSecurity(string name, IReadOnlyCollection<SecurityIdentifier> writers)
    {
        var security = new MutexSecurity(name, AccessControlSections.Access);
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<MutexAccessRule>()
            .ToArray();
        var expected = writers.Select(sid => sid.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var actual = rules.Select(rule => ((SecurityIdentifier)rule.IdentityReference).Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!security.AreAccessRulesProtected || !expected.SetEquals(actual) || rules.Length != expected.Count ||
            rules.Any(rule => rule.AccessControlType != AccessControlType.Allow || rule.MutexRights != RequiredRights))
            throw new UnauthorizedAccessException("policy_transaction_mutex_acl_mismatch");
    }
}

internal sealed class PolicyGenerationTransactionMutexLease(Mutex mutex, bool wasAbandoned) : IPolicyGenerationTransactionLease
{
    private Mutex? ownedMutex = mutex;

    public bool WasAbandoned { get; } = wasAbandoned;

    public void Dispose()
    {
        var current = Interlocked.Exchange(ref ownedMutex, null);
        if (current is null)
            return;

        try
        {
            current.ReleaseMutex();
        }
        finally
        {
            current.Dispose();
        }
    }
}
