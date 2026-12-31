using HostAgent.Infrastructure.Administration;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class SecretFreshInstallPreflightTests
{
    [Fact]
    public void Fresh_requires_two_independently_absent_captures()
    {
        var calls=0;
        bool Absent(){calls++;return true;}
        Assert.True(SecretFreshInstallPreflight.ProvesAbsence(Absent,Absent,Absent,Absent,Absent));
        Assert.Equal(10,calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Fresh_refuses_each_individual_prior_or_unknown_boundary(int index)
    {
        Func<bool>[] evidence=[()=>true,()=>true,()=>true,()=>true,()=>true];
        evidence[index]=()=>false;
        Assert.False(SecretFreshInstallPreflight.ProvesAbsence(evidence[0],evidence[1],evidence[2],evidence[3],evidence[4]));
        evidence[index]=()=>throw new UnauthorizedAccessException();
        Assert.False(SecretFreshInstallPreflight.ProvesAbsence(evidence[0],evidence[1],evidence[2],evidence[3],evidence[4]));
    }

    [Fact]
    public void Fresh_refuses_changed_second_observation()
    {
        var calls=0;
        Assert.False(SecretFreshInstallPreflight.ProvesAbsence(()=>++calls==1,()=>true,()=>true,()=>true,()=>true));
    }
}
