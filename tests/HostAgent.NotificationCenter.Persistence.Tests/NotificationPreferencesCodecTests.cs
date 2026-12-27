using System.Text;
using HostAgent.NotificationCenter.Models;
using HostAgent.NotificationCenter.Persistence;
using Xunit;

namespace HostAgent.NotificationCenter.Persistence.Tests;

public sealed class NotificationPreferencesCodecTests
{
    [Fact]
    public void RoundTripIsDeterministic()
    {
        var first = NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff);
        var second = NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff);

        Assert.True(first.Succeeded);
        Assert.Equal(PersistenceCodes.Success, first.Code);
        Assert.True(first.Bytes.Span.SequenceEqual(second.Bytes.Span));

        var decoded = NotificationPreferencesCodec.Decode(first.Bytes);
        Assert.True(decoded.Succeeded);
        Assert.Equal(NotificationPreferences.DefaultOff, decoded.Preferences);
    }

    [Fact]
    public void DecodeRejectsMalformedUnknownDuplicateAndOverlengthInput()
    {
        AssertCode(PersistenceCodes.InputEmpty, string.Empty);
        AssertCode(PersistenceCodes.Malformed, "{");
        AssertCode(
            PersistenceCodes.UnknownProperty,
            """{"version":1,"credentials":{}}""");
        AssertCode(
            PersistenceCodes.DuplicateProperty,
            """{"version":1,"version":1}""");

        var overlength = new byte[NotificationPreferencesCodec.MaxEncodedBytes + 1];
        var result = NotificationPreferencesCodec.Decode(overlength.AsSpan());
        Assert.False(result.Succeeded);
        Assert.Equal(PersistenceCodes.InputTooLarge, result.Code);
    }

    [Fact]
    public void DecodeRejectsUnknownVersion()
    {
        var result = NotificationPreferencesCodec.Decode(
            Encoding.UTF8.GetBytes("""{"version":2}""").AsSpan());

        Assert.False(result.Succeeded);
        Assert.Equal(PersistenceCodes.VersionUnknown, result.Code);
    }

    [Fact]
    public void DecodeRejectsNullInvalidEnumAndInvalidPreferences()
    {
        AssertCode(
            PersistenceCodes.PropertyNull,
            """{"version":1,"heartbeat":{"enabled":null}}""");
        AssertCode(
            PersistenceCodes.PropertyInvalid,
            """{"version":1,"heartbeat":{"enabled":true},"localInApp":{"enabled":false,"categories":999,"severities":"All"}}""");
        AssertCode(
            PersistenceCodes.PreferencesInvalid,
            """{"version":1,"heartbeat":{"enabled":false},"localInApp":{"enabled":true,"categories":"None","severities":"All"},"pushoverPush":{"enabled":false,"categories":"All","severities":"PushoverSupported"}}""");
    }

    [Fact]
    public void TargetIdIsBoundedAndOpaque()
    {
        Assert.True(NotificationPreferenceTarget.IsValid("exact/opaque/target"));
        Assert.False(NotificationPreferenceTarget.IsValid(string.Empty));
        Assert.False(NotificationPreferenceTarget.IsValid(new string('x', 257)));
    }

    [Fact]
    public void CombinedMasksRoundTripAndNestedDuplicatesAreRejected()
    {
        var preferences = NotificationPreferences.DefaultOff.WithLocalFilter(
            NotificationCategoryFilter.Storage | NotificationCategoryFilter.Network,
            NotificationSeverityFilter.Warning | NotificationSeverityFilter.Critical)
            .WithEnabled(NotificationChannel.LocalInApp, true);
        var encoded = NotificationPreferencesCodec.Serialize(preferences);
        Assert.True(encoded.Succeeded);
        Assert.Equal(preferences, NotificationPreferencesCodec.Decode(encoded.Bytes).Preferences);
        AssertCode(PersistenceCodes.DuplicateProperty, """{"version":1,"heartbeat":{"enabled":false,"enabled":true}}""");
        AssertCode(PersistenceCodes.Malformed, """{"version":1,"heartbeat":{""");
        Assert.False(NotificationPreferenceTarget.IsValid("bad\nidentity"));
        Assert.False(NotificationPreferenceTarget.IsValid("\uD800"));
    }

    [Fact]
    public void InvalidUtf8CannotEscapeAsExceptionOrEnablePreferences()
    {
        byte[] bytes = [0x7b, 0x22, 0xff, 0x22, 0x3a, 0x31, 0x7d];
        var result = NotificationPreferencesCodec.Decode(bytes.AsSpan());
        Assert.False(result.Succeeded);
        Assert.Null(result.Preferences);
        Assert.Equal(PersistenceCodes.Malformed, result.Code);
    }

    private static void AssertCode(string expectedCode, string json)
    {
        var result = NotificationPreferencesCodec.Decode(Encoding.UTF8.GetBytes(json).AsSpan());
        Assert.False(result.Succeeded);
        Assert.Equal(expectedCode, result.Code);
    }
}
