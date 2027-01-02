using System.Text.Json;
using HostAgent.Core.Contracts;
using HostAgent.Core.Models.Diagnosis;
using HostAgent.Infrastructure.Storage;
using Xunit;

namespace HostAgent.Infrastructure.Tests;

public sealed class NotificationDeliveryHistoryTests
{
    [Fact]
    public async Task Recent_history_is_bounded_redacted_and_newest_first()
    {
        var directory = Directory.CreateTempSubdirectory("hostagent-notification-history-");
        try
        {
            var path = Path.Combine(directory.FullName, "notifications.db");
            var store = new SqliteNotificationStore(path);
            var now = DateTimeOffset.Parse("2026-12-21T12:00:00Z");
            await store.EnqueueAsync(new("secret-id", "secret-incident", DiagnosisSeverity.High,
                "private notification body"), now, default);
            Assert.True(await store.ClaimAsync("secret-id", default));
            await store.CompleteAsync("secret-id",
                new(DeliveryState.Acknowledged, "provider_code", "private-receipt"), now.AddSeconds(3), default);

            var history = await store.ReadRecentAsync(2, now.AddSeconds(4), default);

            Assert.Equal("available", history.Status);
            Assert.Equal(2, history.Entries.Count);
            Assert.Equal(DeliveryState.Acknowledged, history.Entries[0].State);
            Assert.Equal(DeliveryState.Uncertain, history.Entries[1].State);
            Assert.Equal(DeliveryState.Acknowledged, history.Entries[0].CurrentRecordedState);
            Assert.Equal(DeliveryState.Acknowledged, history.Entries[1].CurrentRecordedState);
            var json = JsonSerializer.Serialize(history);
            Assert.DoesNotContain("secret-id", json, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-incident", json, StringComparison.Ordinal);
            Assert.DoesNotContain("private notification body", json, StringComparison.Ordinal);
            Assert.DoesNotContain("private-receipt", json, StringComparison.Ordinal);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task History_keeps_old_and_new_queue_events_and_reports_the_stored_result_without_mutation()
    {
        var directory = Directory.CreateTempSubdirectory("hostagent-notification-history-");
        try
        {
            var store = new SqliteNotificationStore(Path.Combine(directory.FullName, "notifications.db"));
            var now = DateTimeOffset.UtcNow;
            await store.EnqueueAsync(new("old", "incident", DiagnosisSeverity.High, "synthetic"), now.AddHours(-3), default);
            await store.EnqueueAsync(new("failed", "incident", DiagnosisSeverity.High, "synthetic"), now.AddHours(-2), default);
            await store.CompleteAsync("failed", new(DeliveryState.Failed, "synthetic_failure"), now.AddHours(-1), default);
            await store.EnqueueAsync(new("new", "incident", DiagnosisSeverity.High, "synthetic"), now.AddMinutes(-1), default);

            var history = await store.ReadRecentAsync(8, now, default);
            Assert.Equal(4, history.Entries.Count);
            Assert.Equal(new[] { DeliveryState.Queued, DeliveryState.Failed, DeliveryState.Queued, DeliveryState.Queued },
                history.Entries.Select(e => e.State!.Value));
            Assert.Equal(new[] { DeliveryState.Queued, DeliveryState.Failed, DeliveryState.Failed, DeliveryState.Queued },
                history.Entries.Select(e => e.CurrentRecordedState!.Value));
            Assert.Equal(now.AddHours(-3), history.Entries[^1].AtUtc);
            Assert.Equal(DeliveryState.Queued, (await store.ReadAsync("old", default))!.Result.State);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Missing_store_is_reported_without_creating_a_database()
    {
        var directory = Directory.CreateTempSubdirectory("hostagent-notification-history-");
        try
        {
            var path = Path.Combine(directory.FullName, "notifications.db");
            var history = await new SqliteNotificationStore(path).ReadRecentAsync(8,
                DateTimeOffset.Parse("2026-12-21T12:00:00Z"), default);

            Assert.Equal("unavailable", history.Status);
            Assert.Equal("store_missing", history.Reason);
            Assert.Empty(history.Entries);
            Assert.False(File.Exists(path));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Existing_store_without_events_is_explicitly_empty_and_limit_is_bounded()
    {
        var directory = Directory.CreateTempSubdirectory("hostagent-notification-history-");
        try
        {
            var store = new SqliteNotificationStore(Path.Combine(directory.FullName, "notifications.db"));
            _ = await store.HasFailuresAsync(default);
            var history = await store.ReadRecentAsync(8, DateTimeOffset.UtcNow, default);
            Assert.Equal("empty", history.Status);
            Assert.Empty(history.Entries);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
                await store.ReadRecentAsync(17, DateTimeOffset.UtcNow, default));
        }
        finally { directory.Delete(recursive: true); }
    }
}
