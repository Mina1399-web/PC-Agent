namespace HostAgent.NotificationCenter.Persistence.Tests;

public sealed class FakeAtomicNotificationPreferenceStore : INotificationPreferenceStore
{
    private readonly object _gate = new();
    private NotificationPreferenceRecord? _record;
    private bool _readAfterCas;

    public FakeAtomicNotificationPreferenceStore(NotificationPreferenceRecord? initialRecord = null)
    {
        _record = initialRecord;
    }

    public NotificationPreferenceStoreReadStatus ReadStatus { get; set; } =
        NotificationPreferenceStoreReadStatus.Available;

    public NotificationPreferenceStoreCasStatus CasStatus { get; set; } =
        NotificationPreferenceStoreCasStatus.Committed;

    public NotificationPreferenceStoreReadStatus? PostCommitReadStatus { get; set; }

    public NotificationPreferenceRecord? PostCommitReadRecord { get; set; }

    public bool CasCalled { get; private set; }

    public NotificationPreferenceRecord? CurrentRecord
    {
        get
        {
            lock (_gate)
            {
                return _record;
            }
        }
    }

    public Task<NotificationPreferenceStoreReadResult> ReadAsync(
        NotificationPreferenceTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_readAfterCas && PostCommitReadStatus is not null)
            {
                return Task.FromResult(new NotificationPreferenceStoreReadResult(
                    PostCommitReadStatus.Value,
                    PostCommitReadRecord,
                    CodeForReadStatus(PostCommitReadStatus.Value)));
            }

            if (ReadStatus != NotificationPreferenceStoreReadStatus.Available)
            {
                return Task.FromResult(new NotificationPreferenceStoreReadResult(
                    ReadStatus,
                    null,
                    CodeForReadStatus(ReadStatus)));
            }

            return Task.FromResult(_record is null
                ? new NotificationPreferenceStoreReadResult(
                    NotificationPreferenceStoreReadStatus.Missing,
                    null,
                    PersistenceCodes.Missing)
                : new NotificationPreferenceStoreReadResult(
                    NotificationPreferenceStoreReadStatus.Available,
                    _record,
                    PersistenceCodes.Success));
        }
    }

    public Task<NotificationPreferenceStoreCasResult> CompareExchangeAsync(
        NotificationPreferenceTarget target,
        long expectedRevision,
        ReadOnlyMemory<byte> proposedBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            CasCalled = true;
            if (CasStatus != NotificationPreferenceStoreCasStatus.Committed)
            {
                _readAfterCas = CasStatus == NotificationPreferenceStoreCasStatus.Uncertain;
                return Task.FromResult(new NotificationPreferenceStoreCasResult(
                    CasStatus,
                    _record,
                    CodeForCasStatus(CasStatus)));
            }

            if (_record is null || !Equals(_record.Target, target))
            {
                return Task.FromResult(new NotificationPreferenceStoreCasResult(
                    NotificationPreferenceStoreCasStatus.Missing,
                    _record,
                    PersistenceCodes.Missing));
            }

            if (_record.Revision != expectedRevision || expectedRevision == long.MaxValue)
            {
                return Task.FromResult(new NotificationPreferenceStoreCasResult(
                    NotificationPreferenceStoreCasStatus.Conflict,
                    _record,
                    PersistenceCodes.RevisionConflict));
            }

            var nextRecord = new NotificationPreferenceRecord(
                target,
                expectedRevision + 1,
                proposedBytes.ToArray());
            _record = nextRecord;
            _readAfterCas = true;
            return Task.FromResult(new NotificationPreferenceStoreCasResult(
                NotificationPreferenceStoreCasStatus.Committed,
                nextRecord,
                PersistenceCodes.Success));
        }
    }

    private static string CodeForReadStatus(NotificationPreferenceStoreReadStatus status) =>
        status switch
        {
            NotificationPreferenceStoreReadStatus.Missing => PersistenceCodes.Missing,
            NotificationPreferenceStoreReadStatus.Corrupt => PersistenceCodes.Corrupt,
            NotificationPreferenceStoreReadStatus.Denied => PersistenceCodes.Denied,
            NotificationPreferenceStoreReadStatus.Uncertain => PersistenceCodes.Uncertain,
            NotificationPreferenceStoreReadStatus.Unavailable => PersistenceCodes.Unavailable,
            _ => PersistenceCodes.Success
        };

    private static string CodeForCasStatus(NotificationPreferenceStoreCasStatus status) =>
        status switch
        {
            NotificationPreferenceStoreCasStatus.Conflict => PersistenceCodes.RevisionConflict,
            NotificationPreferenceStoreCasStatus.Missing => PersistenceCodes.Missing,
            NotificationPreferenceStoreCasStatus.Denied => PersistenceCodes.Denied,
            NotificationPreferenceStoreCasStatus.Unavailable => PersistenceCodes.Unavailable,
            NotificationPreferenceStoreCasStatus.Uncertain => PersistenceCodes.Uncertain,
            _ => PersistenceCodes.Success
        };
}
