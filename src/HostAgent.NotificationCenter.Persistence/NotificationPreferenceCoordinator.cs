using HostAgent.NotificationCenter.Models;

namespace HostAgent.NotificationCenter.Persistence;

public sealed class NotificationPreferenceCoordinator
{
    private static readonly TimeSpan PostCommitReadbackTimeout = TimeSpan.FromSeconds(2);
    private readonly INotificationPreferenceStore _store;

    public NotificationPreferenceCoordinator(INotificationPreferenceStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public async Task<NotificationPreferenceLoadResult> LoadAsync(
        NotificationPreferenceTarget? target,
        CancellationToken cancellationToken = default)
    {
        if (target is null || !NotificationPreferenceTarget.IsValid(target.TargetId))
        {
            return LoadFailure(PersistenceCodes.TargetInvalid);
        }

        if (cancellationToken.IsCancellationRequested) return LoadFailure(PersistenceCodes.Canceled);
        NotificationPreferenceStoreReadResult read;
        try
        {
            read = await _store.ReadAsync(target, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return LoadFailure(PersistenceCodes.Canceled);
        }
        catch
        {
            return LoadFailure(PersistenceCodes.Unavailable);
        }

        if (read.Status != NotificationPreferenceStoreReadStatus.Available)
        {
            return LoadFailure(CodeForReadStatus(read.Status));
        }

        var record = read.Record;
        if (record is null ||
            !Equals(record.Target, target) ||
            record.Revision <= 0)
        {
            return LoadFailure(PersistenceCodes.Corrupt);
        }

        var decode = NotificationPreferencesCodec.Decode(record.Bytes);
        return decode.Succeeded
            ? new NotificationPreferenceLoadResult(
                true,
                PersistenceCodes.Success,
                target,
                record.Revision,
                decode.Preferences!,
                decode.Preferences!)
            : LoadFailure(decode.Code == PersistenceCodes.VersionUnknown ? PersistenceCodes.VersionUnknown : PersistenceCodes.Corrupt);
    }

    public async Task<NotificationPreferenceCommitResult> CommitAsync(
        NotificationPreferencesCommitRequest? request,
        NotificationPreferencesCommitConfirmation? confirmation,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return CommitFailure(PersistenceCodes.RequestMissing);
        }

        if (request.Target is null ||
            request.ProposedPreferences is null ||
            !NotificationPreferenceTarget.IsValid(request.Target.TargetId))
        {
            return CommitFailure(PersistenceCodes.TargetInvalid);
        }

        if (request.ExpectedRevision <= 0 || request.ExpectedRevision == long.MaxValue)
        {
            return CommitFailure(PersistenceCodes.RevisionInvalid);
        }

        var encoded = NotificationPreferencesCodec.Serialize(request.ProposedPreferences);
        if (!encoded.Succeeded)
        {
            return CommitFailure(PersistenceCodes.PreferencesInvalid);
        }

        if (confirmation is null)
        {
            return CommitFailure(PersistenceCodes.ConfirmationMissing);
        }

        if (!confirmation.Confirmed)
        {
            return CommitFailure(PersistenceCodes.ConfirmationRequired);
        }

        if (!Equals(confirmation.Target, request.Target))
        {
            return CommitFailure(PersistenceCodes.TargetMismatch);
        }

        if (confirmation.ExpectedRevision != request.ExpectedRevision)
        {
            return CommitFailure(PersistenceCodes.RevisionConflict);
        }

        if (!confirmation.ProposedBytes.Span.SequenceEqual(encoded.Bytes.Span))
        {
            return CommitFailure(PersistenceCodes.ProposedBytesMismatch);
        }

        if (cancellationToken.IsCancellationRequested) return CommitFailure(PersistenceCodes.Canceled);
        NotificationPreferenceStoreReadResult currentRead;
        try
        {
            currentRead = await _store.ReadAsync(request.Target, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return CommitFailure(PersistenceCodes.Canceled);
        }
        catch
        {
            return CommitFailure(PersistenceCodes.Unavailable);
        }

        if (currentRead.Status != NotificationPreferenceStoreReadStatus.Available)
        {
            return CommitFailure(CodeForReadStatus(currentRead.Status));
        }

        var currentRecord = currentRead.Record;
        if (currentRecord is null || !Equals(currentRecord.Target, request.Target))
        {
            return CommitFailure(
                currentRecord is null
                    ? PersistenceCodes.Corrupt
                    : PersistenceCodes.TargetMismatch);
        }

        if (currentRecord.Revision <= 0 || currentRecord.Revision != request.ExpectedRevision)
        {
            return CommitFailure(PersistenceCodes.RevisionConflict);
        }

        var currentDecoded = NotificationPreferencesCodec.Decode(currentRecord.Bytes);
        if (!currentDecoded.Succeeded)
        {
            return CommitFailure(currentDecoded.Code == PersistenceCodes.VersionUnknown
                ? PersistenceCodes.VersionUnknown : PersistenceCodes.Corrupt);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return CommitFailure(PersistenceCodes.Canceled);
        }
        if (currentDecoded.Preferences == request.ProposedPreferences)
        {
            return new NotificationPreferenceCommitResult(true, PersistenceCodes.NoChange, currentDecoded.Preferences!);
        }

        NotificationPreferenceStoreCasResult casResult;
        var potentialCommit = false;
        try
        {
            casResult = await _store.CompareExchangeAsync(
                request.Target,
                request.ExpectedRevision,
                encoded.Bytes,
                cancellationToken);
            potentialCommit = casResult.Status is
                NotificationPreferenceStoreCasStatus.Committed or
                NotificationPreferenceStoreCasStatus.Uncertain;
        }
        catch (OperationCanceledException)
        {
            casResult = new NotificationPreferenceStoreCasResult(
                NotificationPreferenceStoreCasStatus.Uncertain,
                null, PersistenceCodes.Uncertain);
            potentialCommit = true;
        }
        catch
        {
            casResult = new NotificationPreferenceStoreCasResult(
                NotificationPreferenceStoreCasStatus.Uncertain,
                null, PersistenceCodes.Uncertain);
            potentialCommit = true;
        }

        if (potentialCommit)
        {
            return await VerifyPostCommitStateAsync(
                request,
                encoded.Bytes,
                casResult.Status == NotificationPreferenceStoreCasStatus.Uncertain);
        }

        return CommitFailure(CodeForCasStatus(casResult.Status));
    }

    private async Task<NotificationPreferenceCommitResult> VerifyPostCommitStateAsync(
        NotificationPreferencesCommitRequest request,
        ReadOnlyMemory<byte> proposedBytes,
        bool commitWasUncertain)
    {
        NotificationPreferenceStoreReadResult readback;
        try
        {
            using var timeout = new CancellationTokenSource(PostCommitReadbackTimeout);
            readback = await _store.ReadAsync(request.Target, timeout.Token)
                .WaitAsync(PostCommitReadbackTimeout);
        }
        catch
        {
            return CommitFailure(PersistenceCodes.PostCommitUncertain);
        }

        var record = readback.Record;
        if (readback.Status == NotificationPreferenceStoreReadStatus.Available &&
            record is not null &&
            Equals(record.Target, request.Target) &&
            record.Revision == request.ExpectedRevision + 1 &&
            record.Bytes.Span.SequenceEqual(proposedBytes.Span))
        {
            var decode = NotificationPreferencesCodec.Decode(record.Bytes);
            if (!commitWasUncertain && decode.Succeeded && decode.Preferences == request.ProposedPreferences)
            {
                return new NotificationPreferenceCommitResult(
                    true,
                    PersistenceCodes.Success,
                    decode.Preferences!);
            }
        }

        return CommitFailure(PersistenceCodes.PostCommitUncertain);
    }

    private static NotificationPreferenceLoadResult LoadFailure(string code) =>
        new(
            false,
            code,
            null,
            null,
            null,
            NotificationPreferences.DefaultOff);

    private static NotificationPreferenceCommitResult CommitFailure(string code) =>
        new(false, code, NotificationPreferences.DefaultOff);

    private static string CodeForReadStatus(NotificationPreferenceStoreReadStatus status) =>
        status switch
        {
            NotificationPreferenceStoreReadStatus.Missing => PersistenceCodes.Missing,
            NotificationPreferenceStoreReadStatus.Corrupt => PersistenceCodes.Corrupt,
            NotificationPreferenceStoreReadStatus.Denied => PersistenceCodes.Denied,
            NotificationPreferenceStoreReadStatus.Uncertain => PersistenceCodes.Uncertain,
            NotificationPreferenceStoreReadStatus.Unavailable => PersistenceCodes.Unavailable,
            _ => PersistenceCodes.Unavailable
        };

    private static string CodeForCasStatus(NotificationPreferenceStoreCasStatus status) =>
        status switch
        {
            NotificationPreferenceStoreCasStatus.Conflict => PersistenceCodes.RevisionConflict,
            NotificationPreferenceStoreCasStatus.Missing => PersistenceCodes.Missing,
            NotificationPreferenceStoreCasStatus.Denied => PersistenceCodes.Denied,
            NotificationPreferenceStoreCasStatus.Unavailable => PersistenceCodes.Unavailable,
            _ => PersistenceCodes.Uncertain
        };
}
