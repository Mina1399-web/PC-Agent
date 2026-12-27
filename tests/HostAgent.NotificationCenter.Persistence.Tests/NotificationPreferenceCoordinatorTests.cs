using System.Text;
using HostAgent.NotificationCenter.Models;
using HostAgent.NotificationCenter.Persistence;
using Xunit;

namespace HostAgent.NotificationCenter.Persistence.Tests;

public sealed class NotificationPreferenceCoordinatorTests
{
    private static readonly NotificationPreferenceTarget Target = new("exact/opaque/target");

    [Fact]
    public async Task CommitPersistsAcrossNewCoordinatorInstance()
    {
        var store = CreateDefaultOffStore();
        var proposed = NotificationPreferences.DefaultOff
            .WithEnabled(NotificationChannel.LocalInApp, true);
        var result = await CommitAsync(new NotificationPreferenceCoordinator(store), proposed);

        Assert.True(result.Succeeded);
        Assert.Equal(PersistenceCodes.Success, result.Code);
        Assert.Equal(2, store.CurrentRecord?.Revision);

        var secondLoad = await new NotificationPreferenceCoordinator(store)
            .LoadAsync(Target);

        Assert.True(secondLoad.Succeeded);
        Assert.Equal(2, secondLoad.Revision);
        Assert.Equal(proposed, secondLoad.Preferences);
        Assert.Equal(proposed, secondLoad.EffectivePreferences);
    }

    [Fact]
    public async Task CommitRequiresExactFreshConfirmation()
    {
        var store = CreateDefaultOffStore();
        var coordinator = new NotificationPreferenceCoordinator(store);
        var request = CreateRequest();
        var encoded = NotificationPreferencesCodec.Serialize(request.ProposedPreferences);

        var unconfirmed = await coordinator.CommitAsync(
            request,
            new NotificationPreferencesCommitConfirmation(
                Target,
                1,
                encoded.Bytes,
                Confirmed: false));
        AssertFailure(unconfirmed, PersistenceCodes.ConfirmationRequired);

        var wrongTarget = await coordinator.CommitAsync(
            request,
            new NotificationPreferencesCommitConfirmation(
                new NotificationPreferenceTarget("other/exact/target"),
                1,
                encoded.Bytes,
                Confirmed: true));
        AssertFailure(wrongTarget, PersistenceCodes.TargetMismatch);

        var wrongBytes = await coordinator.CommitAsync(
            request,
            new NotificationPreferencesCommitConfirmation(
                Target,
                1,
                Encoding.UTF8.GetBytes("not-the-confirmed-bytes"),
                Confirmed: true));
        AssertFailure(wrongBytes, PersistenceCodes.ProposedBytesMismatch);
        Assert.False(store.CasCalled);
        Assert.Equal(1, store.CurrentRecord?.Revision);
    }

    [Fact]
    public async Task CommitRejectsRevisionConflict()
    {
        var store = CreateDefaultOffStore();
        var request = new NotificationPreferencesCommitRequest(
            Target,
            ExpectedRevision: 2,
            NotificationPreferences.DefaultOff);
        var confirmation = CreateConfirmation(request);

        var result = await new NotificationPreferenceCoordinator(store)
            .CommitAsync(request, confirmation);

        AssertFailure(result, PersistenceCodes.RevisionConflict);
        Assert.False(store.CasCalled);
        Assert.Equal(1, store.CurrentRecord?.Revision);
    }

    [Fact]
    public async Task ConcurrentCommitsAllowExactlyOneWinner()
    {
        var store = CreateDefaultOffStore();
        var request = CreateRequest();
        var confirmation = CreateConfirmation(request);
        var first = new NotificationPreferenceCoordinator(store);
        var second = new NotificationPreferenceCoordinator(store);

        var results = await Task.WhenAll(
            first.CommitAsync(request, confirmation),
            second.CommitAsync(request, confirmation));

        Assert.Equal(1, results.Count(result => result.Succeeded));
        Assert.Equal(1, results.Count(result => !result.Succeeded));
        Assert.Contains(
            PersistenceCodes.RevisionConflict,
            results.Select(result => result.Code));
        Assert.Equal(2, store.CurrentRecord?.Revision);
    }

    [Fact]
    public async Task MissingUnavailableDeniedAndMalformedStatesUseDefaultOff()
    {
        var missing = await LoadWithStatus(NotificationPreferenceStoreReadStatus.Missing);
        AssertFailure(missing, PersistenceCodes.Missing);

        var unavailable = await LoadWithStatus(NotificationPreferenceStoreReadStatus.Unavailable);
        AssertFailure(unavailable, PersistenceCodes.Unavailable);

        var denied = await LoadWithStatus(NotificationPreferenceStoreReadStatus.Denied);
        AssertFailure(denied, PersistenceCodes.Denied);

        var store = new FakeAtomicNotificationPreferenceStore(new NotificationPreferenceRecord(
            Target,
            1,
            Encoding.UTF8.GetBytes("{corrupt")));
        var corrupt = await new NotificationPreferenceCoordinator(store).LoadAsync(Target);
        AssertFailure(corrupt, PersistenceCodes.Corrupt);
        Assert.All(
            new[] { missing, unavailable, denied, corrupt },
            result => Assert.Equal(NotificationPreferences.DefaultOff, result.EffectivePreferences));
    }

    [Fact]
    public async Task MissingStateIsNotInitializedAutomatically()
    {
        var store = new FakeAtomicNotificationPreferenceStore();
        var request = CreateRequest();
        var result = await new NotificationPreferenceCoordinator(store)
            .CommitAsync(request, CreateConfirmation(request));

        AssertFailure(result, PersistenceCodes.Missing);
        Assert.Null(store.CurrentRecord);
        Assert.False(store.CasCalled);
    }

    [Fact]
    public async Task CancellationBeforeCasDoesNotWrite()
    {
        var store = CreateDefaultOffStore();
        var request = CreateRequest();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var result = await new NotificationPreferenceCoordinator(store)
            .CommitAsync(request, CreateConfirmation(request), cancellation.Token);

        AssertFailure(result, PersistenceCodes.Canceled);
        Assert.False(store.CasCalled);
        Assert.Equal(1, store.CurrentRecord?.Revision);
    }

    [Fact]
    public async Task DeniedCommitDoesNotWrite()
    {
        var store = CreateDefaultOffStore();
        store.ReadStatus = NotificationPreferenceStoreReadStatus.Denied;
        var request = CreateRequest();

        var result = await new NotificationPreferenceCoordinator(store)
            .CommitAsync(request, CreateConfirmation(request));

        AssertFailure(result, PersistenceCodes.Denied);
        Assert.False(store.CasCalled);
        Assert.Equal(1, store.CurrentRecord?.Revision);
    }

    [Fact]
    public async Task UncertainPostDispatchStateIsReportedUntilReadback()
    {
        var store = CreateDefaultOffStore();
        store.CasStatus = NotificationPreferenceStoreCasStatus.Uncertain;
        store.PostCommitReadStatus = NotificationPreferenceStoreReadStatus.Unavailable;
        var request = CreateRequest();

        var result = await new NotificationPreferenceCoordinator(store)
            .CommitAsync(request, CreateConfirmation(request));

        AssertFailure(result, PersistenceCodes.PostCommitUncertain);
        Assert.True(store.CasCalled);
        Assert.Equal(1, store.CurrentRecord?.Revision);
        Assert.Equal(NotificationPreferences.DefaultOff, result.EffectivePreferences);
    }

    [Fact]
    public async Task ReadbackMismatchIsReportedAsUncertain()
    {
        var store = CreateDefaultOffStore();
        store.PostCommitReadStatus = NotificationPreferenceStoreReadStatus.Available;
        store.PostCommitReadRecord = new NotificationPreferenceRecord(
                Target,
                2,
                Encoding.UTF8.GetBytes("mismatched-readback"));
        var request = CreateRequest();

        var result = await new NotificationPreferenceCoordinator(store)
            .CommitAsync(request, CreateConfirmation(request));

        AssertFailure(result, PersistenceCodes.PostCommitUncertain);
        Assert.True(store.CasCalled);
        Assert.Equal(2, store.CurrentRecord?.Revision);
    }

    [Fact]
    public async Task HangingPostCommitReadbackReturnsUncertainWithoutAnotherCas()
    {
        var store = CreateDefaultOffStore();
        store.PostCommitReadHangs = true;
        var request = CreateRequest();

        var result = await new NotificationPreferenceCoordinator(store)
            .CommitAsync(request, CreateConfirmation(request));

        AssertFailure(result, PersistenceCodes.PostCommitUncertain);
        Assert.Equal(NotificationPreferences.DefaultOff, result.EffectivePreferences);
        Assert.True(store.CasCalled);
        Assert.Equal(1, store.CasCallCount);
        Assert.Equal(2, store.CurrentRecord?.Revision);
    }

    [Fact]
    public async Task UncertainCasWithMatchingOldReadbackDoesNotClaimNoWrite()
    {
        var store = CreateDefaultOffStore();
        store.CasStatus = NotificationPreferenceStoreCasStatus.Uncertain;
        var request = CreateRequest();
        var result = await new NotificationPreferenceCoordinator(store).CommitAsync(request, CreateConfirmation(request));
        AssertFailure(result, PersistenceCodes.PostCommitUncertain);
        Assert.True(store.CasCalled);
    }

    [Fact]
    public async Task UncertainCasWithMatchingNewReadbackDoesNotClaimOwnership()
    {
        var store = CreateDefaultOffStore();
        var request = CreateRequest();
        store.CasStatus = NotificationPreferenceStoreCasStatus.Uncertain;
        store.PostCommitReadStatus = NotificationPreferenceStoreReadStatus.Available;
        store.PostCommitReadRecord = new NotificationPreferenceRecord(Target, 2,
            NotificationPreferencesCodec.Serialize(request.ProposedPreferences).Bytes);
        var result = await new NotificationPreferenceCoordinator(store).CommitAsync(request, CreateConfirmation(request));
        AssertFailure(result, PersistenceCodes.PostCommitUncertain);
    }

    [Fact]
    public async Task UnknownVersionDoesNotSilentlyEnablePreferences()
    {
        var store = new FakeAtomicNotificationPreferenceStore(new NotificationPreferenceRecord(
            Target, 1, Encoding.UTF8.GetBytes("""{"version":2}""")));
        AssertFailure(await new NotificationPreferenceCoordinator(store).LoadAsync(Target), PersistenceCodes.VersionUnknown);
    }

    [Fact]
    public async Task ConfirmedIdenticalPreferencesAreNoChangeWithoutCas()
    {
        var store = CreateDefaultOffStore();
        var request = new NotificationPreferencesCommitRequest(Target, 1, NotificationPreferences.DefaultOff);
        var result = await new NotificationPreferenceCoordinator(store).CommitAsync(request, CreateConfirmation(request));
        Assert.True(result.Succeeded);
        Assert.Equal(PersistenceCodes.NoChange, result.Code);
        Assert.False(store.CasCalled);
        Assert.Equal(1, store.CurrentRecord?.Revision);
    }

    private sealed class TwoCallerCasBarrier(FakeAtomicNotificationPreferenceStore inner) : INotificationPreferenceStore
    {
        private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        public Task<NotificationPreferenceStoreReadResult> ReadAsync(NotificationPreferenceTarget target,
            CancellationToken cancellationToken = default) => inner.ReadAsync(target, cancellationToken);

        public async Task<NotificationPreferenceStoreCasResult> CompareExchangeAsync(NotificationPreferenceTarget target,
            long expectedRevision, ReadOnlyMemory<byte> proposedBytes, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) == 2) _both.TrySetResult();
            await _both.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            return await inner.CompareExchangeAsync(target, expectedRevision, proposedBytes, cancellationToken);
        }
    }

    private static FakeAtomicNotificationPreferenceStore CreateDefaultOffStore()
    {
        var encoded = NotificationPreferencesCodec.Serialize(NotificationPreferences.DefaultOff);
        return new FakeAtomicNotificationPreferenceStore(new NotificationPreferenceRecord(
            Target,
            1,
            encoded.Bytes));
    }

    private static NotificationPreferencesCommitRequest CreateRequest() =>
        new(
            Target,
            1,
            NotificationPreferences.DefaultOff.WithEnabled(NotificationChannel.LocalInApp, true));

    private static NotificationPreferencesCommitConfirmation CreateConfirmation(
        NotificationPreferencesCommitRequest request)
    {
        var encoded = NotificationPreferencesCodec.Serialize(request.ProposedPreferences);
        return new NotificationPreferencesCommitConfirmation(
            request.Target,
            request.ExpectedRevision,
            encoded.Bytes,
            Confirmed: true);
    }

    private static async Task<NotificationPreferenceLoadResult> LoadWithStatus(
        NotificationPreferenceStoreReadStatus status)
    {
        var store = CreateDefaultOffStore();
        store.ReadStatus = status;
        return await new NotificationPreferenceCoordinator(store).LoadAsync(Target);
    }

    private static async Task<NotificationPreferenceCommitResult> CommitAsync(
        NotificationPreferenceCoordinator coordinator,
        NotificationPreferences proposed)
    {
        var request = new NotificationPreferencesCommitRequest(Target, 1, proposed);
        return await coordinator.CommitAsync(request, CreateConfirmation(request));
    }

    private static void AssertFailure(
        NotificationPreferenceCommitResult result,
        string code)
    {
        Assert.False(result.Succeeded);
        Assert.Equal(code, result.Code);
        Assert.Equal(NotificationPreferences.DefaultOff, result.EffectivePreferences);
    }

    private static void AssertFailure(
        NotificationPreferenceLoadResult result,
        string code)
    {
        Assert.False(result.Succeeded);
        Assert.Equal(code, result.Code);
        Assert.Null(result.Preferences);
        Assert.Equal(NotificationPreferences.DefaultOff, result.EffectivePreferences);
    }
}
