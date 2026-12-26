using System.Globalization;
using HostAgent.DeviceControlCenter.Localization;
using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Services;
using Xunit;

namespace HostAgent.DeviceControlCenter.Tests;

public sealed class UiLogicTests
{
    [Theory]
    [InlineData(DeviceStatus.Available, DeviceFilter.All, true)]
    [InlineData(DeviceStatus.Error, DeviceFilter.All, true)]
    [InlineData(DeviceStatus.Error, DeviceFilter.Problems, true)]
    [InlineData(DeviceStatus.Partial, DeviceFilter.Problems, true)]
    [InlineData(DeviceStatus.Unavailable, DeviceFilter.Problems, true)]
    [InlineData(DeviceStatus.Stale, DeviceFilter.Problems, true)]
    [InlineData(DeviceStatus.Available, DeviceFilter.Problems, false)]
    [InlineData(DeviceStatus.Available, DeviceFilter.Available, true)]
    [InlineData(DeviceStatus.Partial, DeviceFilter.Available, false)]
    [InlineData(DeviceStatus.Unavailable, DeviceFilter.Unavailable, true)]
    [InlineData(DeviceStatus.Unavailable, DeviceFilter.Available, false)]
    [InlineData(DeviceStatus.NotSupported, DeviceFilter.NotSupported, true)]
    [InlineData(DeviceStatus.Error, DeviceFilter.NotSupported, false)]
    public void FilterMatching_IsDeterministic(DeviceStatus status, DeviceFilter filter, bool expected)
    {
        Assert.Equal(expected, DeviceCenterViewLogic.MatchesFilter(status, hasProblems: false, filter));
    }

    [Fact]
    public void HasProblems_IncludesWarningIssues_ButNotInfoOnly()
    {
        var info = new DeviceIssue("IssueSourceUnavailable", IssueSeverity.Info);
        var warning = new DeviceIssue("IssueSourceUnavailable", IssueSeverity.Warning);

        Assert.False(DeviceCenterViewLogic.HasProblems(DeviceStatus.Available, [info]));
        Assert.True(DeviceCenterViewLogic.HasProblems(DeviceStatus.Available, [warning]));
        Assert.True(DeviceCenterViewLogic.HasProblems(DeviceStatus.Unavailable, []));
        Assert.False(DeviceCenterViewLogic.HasProblems(DeviceStatus.Available, []));
    }

    [Fact]
    public void Search_IsCaseInsensitive_AndIgnoresEmptyQuery()
    {
        Assert.True(DeviceCenterViewLogic.MatchesSearch(null, "anything"));
        Assert.True(DeviceCenterViewLogic.MatchesSearch("   ", "anything"));
        Assert.True(DeviceCenterViewLogic.MatchesSearch("usb", "USB Keyboard", "HID"));
        Assert.True(DeviceCenterViewLogic.MatchesSearch("KEY", "USB Keyboard", "HID"));
        Assert.False(DeviceCenterViewLogic.MatchesSearch("bluetooth", "USB Keyboard", "HID"));
    }

    [Fact]
    public void StatusAndSeverityKeys_AreLocalized()
    {
        foreach (var status in Enum.GetValues<DeviceStatus>())
        {
            var key = DeviceCenterViewLogic.StatusKey(status);
            Assert.True(DeviceCenterLocalization.HasKey(key), key);
        }

        foreach (var severity in Enum.GetValues<IssueSeverity>())
        {
            var key = DeviceCenterViewLogic.SeverityKey(severity);
            Assert.True(DeviceCenterLocalization.HasKey(key), key);
        }
    }

    [Fact]
    public void LocalizeOrCode_FallsBackToUnknownCode()
    {
        var localization = new DeviceCenterLocalization("en");

        Assert.Equal("Available", DeviceCenterViewLogic.LocalizeOrCode(localization, "StatusAvailable"));
        Assert.Equal("CustomUnknownCode", DeviceCenterViewLogic.LocalizeOrCode(localization, "CustomUnknownCode"));
    }

    [Fact]
    public void LocalizationNotifiesIndexerBindings_WhenLanguageChanges()
    {
        var localization = new DeviceCenterLocalization("en");
        var changed = new List<string?>();
        localization.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        Assert.Equal("Sound & Microphones", localization["SectionAudio"]);
        localization.LanguageCode = "cs-CZ";

        Assert.Equal("Zvuk a mikrofony", localization["SectionAudio"]);
        Assert.Contains(nameof(DeviceCenterLocalization.LanguageCode), changed);
        Assert.Contains("Item[]", changed);
    }

    [Fact]
    public void CancelledOperationAfterWrite_RefreshesAndPreservesUncertainty()
    {
        var localization = new DeviceCenterLocalization("en");
        var result = new OperationResult(
            OperationOutcome.Cancelled,
            "ActionAudioVolumeSet",
            "endpoint-1",
            TestSnapshots.MeasuredAt,
            MessageCode: "OpCancelled",
            Detail: "write_cancelled_uncertain")
        {
            SystemMayHaveChanged = true,
        };

        Assert.True(DeviceCenterViewLogic.RequiresRefreshAfterOperation(result));

        var description = DeviceCenterViewLogic.DescribeOperationResult(localization, result);
        Assert.Contains(localization["OpCancelled"], description);
        Assert.Contains(localization["OpSystemMayHaveChanged"], description);
        Assert.DoesNotContain(localization["OpConfirmed"], description);
        Assert.DoesNotContain(localization["OpAccepted"], description);
    }

    [Fact]
    public void CancelledOperationBeforeWrite_DoesNotRefreshOrClaimSuccess()
    {
        var localization = new DeviceCenterLocalization("en");
        var result = new OperationResult(
            OperationOutcome.Cancelled,
            "ActionAudioVolumeSet",
            "endpoint-1",
            TestSnapshots.MeasuredAt,
            MessageCode: "OpCancelled")
        {
            SystemMayHaveChanged = false,
        };

        Assert.False(DeviceCenterViewLogic.RequiresRefreshAfterOperation(result));

        var description = DeviceCenterViewLogic.DescribeOperationResult(localization, result);
        Assert.Contains(localization["OpCancelled"], description);
        Assert.DoesNotContain(localization["OpSystemMayHaveChanged"], description);
        Assert.DoesNotContain(localization["OpConfirmed"], description);
        Assert.DoesNotContain(localization["OpAccepted"], description);
        Assert.DoesNotContain(localization["OpNoOp"], description);
    }
}
