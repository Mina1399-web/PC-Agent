namespace HostAgent.NotificationCenter.Models;

public sealed record NotificationFilter(
    NotificationCategoryFilter Categories,
    NotificationSeverityFilter Severities)
{
    public static NotificationFilter LocalDefault { get; } = new(
        NotificationCategoryFilter.All,
        NotificationSeverityFilter.All);

    public static NotificationFilter PushoverDefault { get; } = new(
        NotificationCategoryFilter.All,
        NotificationSeverityFilter.PushoverSupported);

    public bool Matches(NotificationCategory category, NotificationSeverity severity)
    {
        if (!Enum.IsDefined(category) || !Enum.IsDefined(severity))
        {
            return false;
        }

        return NotificationMaskCatalog.Contains(Categories, category) &&
            NotificationMaskCatalog.Contains(Severities, severity);
    }
}

public sealed record ChannelPreference(bool Enabled, NotificationFilter Filter);

public sealed record HeartbeatPreference(bool Enabled);

public sealed record NotificationPreferences(
    ChannelPreference LocalInApp,
    ChannelPreference PushoverPush,
    HeartbeatPreference Heartbeat)
{
    public static NotificationPreferences DefaultOff { get; } = new(
        new ChannelPreference(false, NotificationFilter.LocalDefault),
        new ChannelPreference(false, NotificationFilter.PushoverDefault),
        new HeartbeatPreference(false));

    public bool IsEnabled(NotificationChannel channel) => channel switch
    {
        NotificationChannel.LocalInApp => LocalInApp.Enabled,
        NotificationChannel.PushoverPush => PushoverPush.Enabled,
        NotificationChannel.Heartbeat => Heartbeat.Enabled,
        _ => false
    };

    public NotificationPreferences WithLocalFilter(NotificationCategoryFilter categories, NotificationSeverityFilter severities) =>
        this with { LocalInApp = LocalInApp with { Filter = new NotificationFilter(categories, severities) } };

    public NotificationPreferences WithPushoverFilter(NotificationCategoryFilter categories, NotificationSeverityFilter severities) =>
        this with { PushoverPush = PushoverPush with { Filter = new NotificationFilter(categories, severities) } };

    public NotificationPreferences WithEnabled(NotificationChannel channel, bool enabled) => channel switch
    {
        NotificationChannel.LocalInApp => this with { LocalInApp = LocalInApp with { Enabled = enabled } },
        NotificationChannel.PushoverPush => this with { PushoverPush = PushoverPush with { Enabled = enabled } },
        NotificationChannel.Heartbeat => this with { Heartbeat = Heartbeat with { Enabled = enabled } },
        _ => this
    };
}
