using System.Reflection;
using System.Runtime.InteropServices;

namespace HostAgent.Infrastructure.Collectors;

internal sealed record LocalFirewallProfile(string Profile, bool? LocalEnabled, string State, string? Reason);

internal sealed record LocalFirewallPosture(
    string Source, DateTimeOffset ObservedAtUtc, string Scope, string State, string? Reason,
    int? ActiveProfileMask, IReadOnlyList<LocalFirewallProfile> Profiles);

internal interface ILocalFirewallPolicy : IDisposable
{
    int CurrentProfileTypes { get; }
    bool ReadLocalEnabled(int profile);
}

internal sealed class WindowsFirewallPostureReader
{
    private const string Source = "windows_firewall_inetfwpolicy2";
    private const string Scope = "local_settings";
    private const int KnownProfileMask = 0x7;
    private static readonly (int Flag, string Name)[] KnownProfiles =
        [(0x1, "domain"), (0x2, "private"), (0x4, "public")];

    private readonly Func<ILocalFirewallPolicy> _openPolicy;
    private readonly TimeProvider _clock;

    internal WindowsFirewallPostureReader() : this(() => new ComFirewallPolicy(), TimeProvider.System) { }

    internal WindowsFirewallPostureReader(Func<ILocalFirewallPolicy> openPolicy, TimeProvider clock)
    {
        _openPolicy = openPolicy;
        _clock = clock;
    }

    internal LocalFirewallPosture Read()
    {
        var observedAt = _clock.GetUtcNow();
        try
        {
            using var policy = _openPolicy();
            var mask = policy.CurrentProfileTypes;
            var profiles = KnownProfiles.Where(profile => (mask & profile.Flag) != 0)
                .Select(profile => ReadProfile(policy, profile.Flag, profile.Name)).ToArray();
            var reason = (mask & ~KnownProfileMask) != 0 ? "unknown_profile_bits"
                : profiles.Length == 0 ? "no_active_profiles"
                : profiles.Any(profile => profile.LocalEnabled is null) ? "profile_read_incomplete"
                : null;
            var state = reason is null ? "available"
                : profiles.Any(profile => profile.LocalEnabled is not null) ? "partial"
                : "unknown";
            return new(Source, observedAt, Scope, state, reason, mask, profiles);
        }
        catch (Exception error) when (IsReadFailure(error))
        {
            var (state, reason) = DescribeFailure(error);
            return new(Source, observedAt, Scope, state, reason, null, []);
        }
    }

    private static LocalFirewallProfile ReadProfile(ILocalFirewallPolicy policy, int flag, string name)
    {
        try
        {
            return new(name, policy.ReadLocalEnabled(flag), "available", null);
        }
        catch (Exception error) when (IsReadFailure(error))
        {
            var (state, reason) = DescribeFailure(error);
            return new(name, null, state, reason);
        }
    }

    private static Exception Unwrap(Exception error) =>
        error is TargetInvocationException { InnerException: { } inner } ? inner : error;

    private static bool IsReadFailure(Exception error) =>
        Unwrap(error) is COMException or UnauthorizedAccessException or NotSupportedException
            or InvalidCastException or MissingMemberException;

    private static (string State, string Reason) DescribeFailure(Exception error) => Unwrap(error) switch
    {
        UnauthorizedAccessException or COMException { HResult: unchecked((int)0x80070005) } =>
            ("unavailable", "access_denied"),
        COMException { HResult: unchecked((int)0x80070422) or unchecked((int)0x80070426)
            or unchecked((int)0x800706BA) } => ("unavailable", "service_unavailable"),
        NotSupportedException or COMException { HResult: unchecked((int)0x80040154) } =>
            ("unavailable", "unsupported_source"),
        _ => ("unknown", "policy_read_failed")
    };

    private sealed class ComFirewallPolicy : ILocalFirewallPolicy
    {
        private readonly Type _type;
        private readonly object _policy;

        internal ComFirewallPolicy()
        {
            _type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2") ?? throw new NotSupportedException();
            _policy = Activator.CreateInstance(_type) ?? throw new NotSupportedException();
        }

        public int CurrentProfileTypes => ReadProperty("CurrentProfileTypes") is int mask
            ? mask : throw new InvalidCastException();

        // INetFwPolicy2 exposes a local setting and requires a single profile flag per read.
        public bool ReadLocalEnabled(int profile) => ReadProperty("FirewallEnabled", profile) is bool enabled
            ? enabled : throw new InvalidCastException();

        private object? ReadProperty(string name, params object[] args) =>
            _type.InvokeMember(name, BindingFlags.GetProperty, null, _policy, args);

        public void Dispose() => Marshal.ReleaseComObject(_policy);
    }
}
