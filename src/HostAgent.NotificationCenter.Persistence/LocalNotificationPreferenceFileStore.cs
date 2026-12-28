using System.Buffers.Binary;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;

namespace HostAgent.NotificationCenter.Persistence;

public sealed class LocalNotificationPreferenceFileStore : INotificationPreferenceStore
{
    private const int MagicSize = 4;
    private const int VersionSize = 1;
    private static readonly byte[] MagicBytes = "HANP"u8.ToArray();
    private const int TargetLengthSize = 4;
    private const int RevisionSize = 8;
    private const int EncodedLengthSize = 4;
    private const int FixedHeaderSize = MagicSize + VersionSize + TargetLengthSize + RevisionSize + EncodedLengthSize;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public const int EnvelopeVersion = 1;
    public const int MaxEnvelopeBytes =
        FixedHeaderSize +
        NotificationPreferenceTarget.MaxTargetIdUtf8Bytes +
        NotificationPreferencesCodec.MaxEncodedBytes;

    private readonly NotificationPreferenceTarget _target;
    private readonly string _filePath;
    private readonly string _directoryPath;
    private readonly string _mutexName;
    private readonly TimeSpan _lockTimeout;
    private readonly Func<bool>? _trustCheck;
    private readonly Func<string, FileSecurity, FileStream>? _createReplacementFile;

    public LocalNotificationPreferenceFileStore(
        NotificationPreferenceTarget? target,
        string filePath,
        TimeSpan lockTimeout) : this(target, filePath, lockTimeout, null) { }

    internal LocalNotificationPreferenceFileStore(
        NotificationPreferenceTarget? target,
        string filePath,
        TimeSpan lockTimeout,
        Func<bool>? trustCheck,
        Func<string, FileSecurity, FileStream>? createReplacementFile = null)
    {
        if (target is null || !NotificationPreferenceTarget.IsValid(target.TargetId))
        {
            throw new ArgumentException("A valid notification preference target is required.", nameof(target));
        }

        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("A local file path is required.", nameof(filePath));
        }

        if (lockTimeout <= TimeSpan.Zero || lockTimeout > TimeSpan.FromSeconds(30))
        {
            throw new ArgumentOutOfRangeException(nameof(lockTimeout), "The lock timeout must be positive and finite.");
        }

        _target = target;
        _filePath = ValidateFilePath(filePath);
        _directoryPath = Path.GetDirectoryName(_filePath) ?? throw new ArgumentException("A file path with a directory is required.", nameof(filePath));
        _mutexName = CreateMutexName(_filePath);
        _lockTimeout = lockTimeout;
        _trustCheck = trustCheck;
        _createReplacementFile = createReplacementFile;
    }

    public Task<NotificationPreferenceStoreReadResult> ReadAsync(
        NotificationPreferenceTarget? target,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => ReadCore(target, cancellationToken));

    // Mutex ownership is thread-affine: acquire, perform bounded-size synchronous
    // file I/O and release on a single worker thread, never across an await.
    private NotificationPreferenceStoreReadResult ReadCore(
        NotificationPreferenceTarget? target,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return UnavailableRead(PersistenceCodes.Canceled);
        }

        if (target is null || !target.Equals(_target))
        {
            return UnavailableRead(PersistenceCodes.TargetMismatch);
        }

        Mutex? mutex = null;
        var lockOwned = false;
        try
        {
            mutex = new Mutex(initiallyOwned: false, name: _mutexName);
            try
            {
                lockOwned = WaitHandle.WaitAny([mutex, cancellationToken.WaitHandle], _lockTimeout) == 0;
            }
            catch (AbandonedMutexException)
            {
                lockOwned = true;
            }

            if (!lockOwned)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return UnavailableRead(PersistenceCodes.Unavailable);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return UnavailableRead(PersistenceCodes.Canceled);
            }

            if (!IsLocalRegularNonReparseFile())
            {
                return DeniedRead();
            }

            return ReadFileUnderLock(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return UnavailableRead(PersistenceCodes.Canceled);
        }
        catch (FileNotFoundException)
        {
            return new(NotificationPreferenceStoreReadStatus.Missing, null, PersistenceCodes.Missing);
        }
        catch (UnauthorizedAccessException)
        {
            return DeniedRead();
        }
        catch (IOException)
        {
            return UnavailableRead(PersistenceCodes.Unavailable);
        }
        catch (NotSupportedException)
        {
            return DeniedRead();
        }
        finally
        {
            if (lockOwned)
            {
                mutex!.ReleaseMutex();
            }
            mutex?.Dispose();
        }
    }

    public Task<NotificationPreferenceStoreCasResult> CompareExchangeAsync(
        NotificationPreferenceTarget? target,
        long expectedRevision,
        ReadOnlyMemory<byte> proposedBytes,
        CancellationToken cancellationToken = default)
    {
        if (proposedBytes.Length > NotificationPreferencesCodec.MaxEncodedBytes)
            return Task.FromResult(UnavailableCas(PersistenceCodes.InputTooLarge));
        var ownedBytes = proposedBytes.ToArray();
        return Task.Run(() => CompareExchangeCore(target, expectedRevision, ownedBytes, cancellationToken));
    }

    private NotificationPreferenceStoreCasResult CompareExchangeCore(
        NotificationPreferenceTarget? target,
        long expectedRevision,
        ReadOnlyMemory<byte> proposedBytes,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return UnavailableCas(PersistenceCodes.Canceled);
        }

        if (target is null || !target.Equals(_target))
        {
            return UnavailableCas(PersistenceCodes.TargetMismatch);
        }

        if (expectedRevision <= 0 || expectedRevision == long.MaxValue)
        {
            return UnavailableCas(PersistenceCodes.RevisionInvalid);
        }

        var proposedCodecResult = NotificationPreferencesCodec.Decode(proposedBytes.Span);
        if (!proposedCodecResult.Succeeded)
        {
            return UnavailableCas(proposedCodecResult.Code);
        }

        Mutex? mutex = null;
        var lockOwned = false;
        try
        {
            mutex = new Mutex(initiallyOwned: false, name: _mutexName);
            try
            {
                lockOwned = WaitHandle.WaitAny([mutex, cancellationToken.WaitHandle], _lockTimeout) == 0;
            }
            catch (AbandonedMutexException)
            {
                lockOwned = true;
            }

            if (!lockOwned)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return UnavailableCas(PersistenceCodes.Unavailable);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return UnavailableCas(PersistenceCodes.Canceled);
            }

            if (!IsLocalRegularNonReparseFile())
            {
                return DeniedCas();
            }

            var currentRead = ReadFileUnderLock(cancellationToken);
            if (currentRead.Status != NotificationPreferenceStoreReadStatus.Available)
            {
                return MapReadStatusToCas(currentRead);
            }

            var currentRecord = currentRead.Record!;
            if (!currentRecord.Target.Equals(_target))
            {
                return new NotificationPreferenceStoreCasResult(
                    NotificationPreferenceStoreCasStatus.Conflict,
                    currentRecord,
                    PersistenceCodes.TargetMismatch);
            }

            if (currentRead.Record!.Revision != expectedRevision)
            {
                return new NotificationPreferenceStoreCasResult(
                    NotificationPreferenceStoreCasStatus.Conflict,
                    currentRecord,
                    PersistenceCodes.RevisionConflict);
            }

            // File.Replace publishes the replacement file object. Preserve the
            // current file's owner and ACL on the temporary object so the
            // post-replace trust check sees the same security boundary. The
            // trusted initializer factory supplies this descriptor to CREATE_NEW
            // so no preference bytes are written with inherited permissions.
            if (_createReplacementFile is not null && !OperatingSystem.IsWindows())
                return DeniedCas();
            var replacementSecurity = _createReplacementFile is null
                ? null
                : CreateReplacementSecurity(_filePath);

            if (cancellationToken.IsCancellationRequested)
            {
                return UnavailableCas(PersistenceCodes.Canceled);
            }

            var envelope = EncodeEnvelope(_target, checked(expectedRevision + 1), proposedBytes);
            var temporaryPath = CreateTemporaryPath();
            var ownsTemporary = false;
            var replacementStarted = false;
            try
            {
                using (var stream = _createReplacementFile is null
                    ? new FileStream(temporaryPath, FileMode.CreateNew,
                        FileAccess.Write, FileShare.None)
                    : _createReplacementFile(temporaryPath, replacementSecurity!))
                {
                    ownsTemporary = true;
                    cancellationToken.ThrowIfCancellationRequested();
                    stream.Write(envelope);
                    stream.Flush(flushToDisk: true);
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsLocalRegularNonReparseFile()) return DeniedCas();
                replacementStarted = true;
                File.Replace(temporaryPath, _filePath, destinationBackupFileName: null);
                ownsTemporary = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                NotSupportedException or OperationCanceledException)
            {
                if (replacementStarted) return UncertainCas();
                if (ex is OperationCanceledException) return UnavailableCas(PersistenceCodes.Canceled);
                if (ex is UnauthorizedAccessException or NotSupportedException) return DeniedCas();
                return UnavailableCas(PersistenceCodes.Unavailable);
            }
            finally
            {
                if (ownsTemporary) TryDeleteFile(temporaryPath);
            }

            return new NotificationPreferenceStoreCasResult(
                NotificationPreferenceStoreCasStatus.Committed,
                new NotificationPreferenceRecord(_target, checked(expectedRevision + 1), proposedBytes),
                PersistenceCodes.Success);
        }
        catch (OperationCanceledException)
        {
            return UnavailableCas(PersistenceCodes.Canceled);
        }
        catch (FileNotFoundException)
        {
            return MissingCas();
        }
        catch (UnauthorizedAccessException)
        {
            return DeniedCas();
        }
        catch (IOException)
        {
            return UnavailableCas(PersistenceCodes.Unavailable);
        }
        catch (NotSupportedException)
        {
            return DeniedCas();
        }
        finally
        {
            if (lockOwned)
            {
                mutex!.ReleaseMutex();
            }
            mutex?.Dispose();
        }
    }

    private NotificationPreferenceStoreReadResult ReadFileUnderLock(
        CancellationToken cancellationToken)
    {
        using var stream = new FileStream(
            _filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 1,
            useAsync: false);

        if (stream.Length > MaxEnvelopeBytes)
        {
            return CorruptRead(PersistenceCodes.InputTooLarge);
        }

        var bytes = new byte[(int)stream.Length];
        cancellationToken.ThrowIfCancellationRequested();
        stream.ReadExactly(bytes);
        cancellationToken.ThrowIfCancellationRequested();
        if (stream.ReadByte() != -1) return CorruptRead(PersistenceCodes.Malformed);
        return ParseEnvelope(bytes);
    }

    private NotificationPreferenceStoreReadResult ParseEnvelope(byte[] bytes)
    {
        if (bytes.Length is 0 or > MaxEnvelopeBytes)
        {
            return CorruptRead(bytes.Length == 0 ? PersistenceCodes.InputEmpty : PersistenceCodes.InputTooLarge);
        }

        if (bytes.Length < FixedHeaderSize)
        {
            return CorruptRead(PersistenceCodes.Malformed);
        }

        if (!bytes.AsSpan(0, MagicSize).SequenceEqual(MagicBytes))
        {
            return CorruptRead(PersistenceCodes.Malformed);
        }

        if (bytes[MagicSize] != EnvelopeVersion)
        {
            return CorruptRead(PersistenceCodes.VersionUnknown);
        }

        var targetLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(MagicSize + VersionSize));
        if (targetLength is 0 or > (uint)NotificationPreferenceTarget.MaxTargetIdUtf8Bytes)
        {

            return CorruptRead(PersistenceCodes.TargetInvalid);
        }

        var targetOffset = FixedHeaderSize - RevisionSize - EncodedLengthSize;
        if (bytes.Length < FixedHeaderSize + (int)targetLength)
        {
            return CorruptRead(PersistenceCodes.Malformed);
        }

        string targetId;
        try
        {
            targetId = StrictUtf8.GetString(bytes.AsSpan(targetOffset, (int)targetLength));
        }
        catch (DecoderFallbackException)
        {
            return CorruptRead(PersistenceCodes.TargetInvalid);
        }

        if (!NotificationPreferenceTarget.IsValid(targetId) ||
            !string.Equals(targetId, _target.TargetId, StringComparison.Ordinal))
        {
            return CorruptRead(PersistenceCodes.TargetMismatch);
        }

        var revisionOffset = targetOffset + (int)targetLength;
        var revision = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(revisionOffset, RevisionSize));
        if (revision <= 0)
        {
            return CorruptRead(PersistenceCodes.RevisionInvalid);
        }

        var encodedLengthOffset = revisionOffset + RevisionSize;
        var encodedLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(encodedLengthOffset, EncodedLengthSize));
        if (encodedLength is 0 or > (uint)NotificationPreferencesCodec.MaxEncodedBytes)
        {
            return CorruptRead(PersistenceCodes.InputTooLarge);
        }

        var encodedOffset = encodedLengthOffset + EncodedLengthSize;
        if (bytes.Length != encodedOffset + (int)encodedLength)
        {
            return CorruptRead(PersistenceCodes.Malformed);
        }

        var encoded = new ReadOnlyMemory<byte>(bytes, encodedOffset, (int)encodedLength);
        var codecResult = NotificationPreferencesCodec.Decode(encoded.Span);
        if (!codecResult.Succeeded)
        {
            return CorruptRead(codecResult.Code);
        }

        return new NotificationPreferenceStoreReadResult(
            NotificationPreferenceStoreReadStatus.Available,
            new NotificationPreferenceRecord(_target, revision, encoded),
            PersistenceCodes.Success);
    }

    private static byte[] EncodeEnvelope(
        NotificationPreferenceTarget target,
        long revision,
        ReadOnlyMemory<byte> proposedBytes)
    {
        var targetBytes = Encoding.UTF8.GetBytes(target.TargetId);
        var envelope = new byte[FixedHeaderSize + targetBytes.Length + proposedBytes.Length];
        MagicBytes.CopyTo(envelope, 0);
        envelope[MagicSize] = EnvelopeVersion;
        BinaryPrimitives.WriteUInt32LittleEndian(envelope.AsSpan(MagicSize + VersionSize), (uint)targetBytes.Length);
        Buffer.BlockCopy(targetBytes, 0, envelope, FixedHeaderSize - RevisionSize - EncodedLengthSize, targetBytes.Length);
        BinaryPrimitives.WriteInt64LittleEndian(
            envelope.AsSpan(FixedHeaderSize - RevisionSize - EncodedLengthSize + targetBytes.Length),
            revision);
        BinaryPrimitives.WriteUInt32LittleEndian(
            envelope.AsSpan(FixedHeaderSize - EncodedLengthSize + targetBytes.Length),
            (uint)proposedBytes.Length);
        proposedBytes.CopyTo(envelope.AsMemory(FixedHeaderSize + targetBytes.Length));
        return envelope;
    }

    internal static byte[] EncodeEnvelopeForInitialization(
        NotificationPreferenceTarget target,
        long revision,
        ReadOnlyMemory<byte> proposedBytes) => EncodeEnvelope(target, revision, proposedBytes);

    private string CreateTemporaryPath() =>
        Path.Combine(
            _directoryPath,
            $".{Path.GetFileName(_filePath)}.{Guid.NewGuid():N}.tmp");

    private static FileSecurity CreateReplacementSecurity(string sourcePath)
    {
        if (!OperatingSystem.IsWindows()) throw new NotSupportedException();
        const AccessControlSections sections = AccessControlSections.Owner |
            AccessControlSections.Group | AccessControlSections.Access;
        var source = new FileInfo(sourcePath).GetAccessControl(sections);
        var replacement = new FileSecurity();
        replacement.SetSecurityDescriptorBinaryForm(
            source.GetSecurityDescriptorBinaryForm(), sections);
        return replacement;
    }

    private bool IsLocalRegularNonReparseFile()
    {
        // Check every directory component before touching the target path. A
        // missing file behind a directory junction must be denied, not reported
        // as a normal missing-state result.
        if (!HasNoReparsePointParent(_filePath)) return false;

        var fileInfo = new FileInfo(_filePath);
        var attributes = File.GetAttributes(_filePath);
        if ((attributes & FileAttributes.Directory) != 0 ||
            (attributes & FileAttributes.ReparsePoint) != 0 ||
            fileInfo.LinkTarget is not null)
        {
            return false;
        }

        return _trustCheck?.Invoke() ?? true;
    }

    private static bool HasNoReparsePointParent(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath) ?? fullPath;
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return false;
        var current = root;
        var remaining = (Path.GetDirectoryName(fullPath) ?? root).Substring(root.Length);
        foreach (var segment in remaining.Split(
                     new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            var attributes = File.GetAttributes(current);
            if ((attributes & FileAttributes.Directory) == 0 ||
                (attributes & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static void ValidateLocalFixedPath(string fullPath)
    {
        if (!OperatingSystem.IsWindows())
            throw new NotSupportedException("The store supports Windows fixed drives only.");

        var root = Path.GetPathRoot(fullPath)!;
        if (root.Length != 3 || root[1] != ':' ||
            new DriveInfo(root).DriveType != DriveType.Fixed ||
            fullPath[root.Length..].Contains(':') ||
            fullPath[root.Length..].Split(Path.DirectorySeparatorChar)
                .Any(part => part.EndsWith('.') || part.EndsWith(' ')))
            throw new NotSupportedException("Only regular fixed-drive paths are supported.");
    }

    internal static string ValidateDirectoryPath(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Path.IsPathFullyQualified(directoryPath))
            throw new ArgumentException("An absolute local directory path is required.", nameof(directoryPath));

        var fullPath = Path.GetFullPath(directoryPath);
        ValidateLocalFixedPath(fullPath);
        var parent = Path.GetDirectoryName(fullPath);
        if (parent is null || !HasNoReparsePointParent(parent))
            throw new NotSupportedException("The path must not traverse a reparse-point parent.");
        if (Directory.Exists(fullPath))
        {
            var attributes = File.GetAttributes(fullPath);
            if ((attributes & FileAttributes.Directory) == 0 ||
                (attributes & FileAttributes.ReparsePoint) != 0)
                throw new NotSupportedException("A regular local directory is required.");
        }
        else if (File.Exists(fullPath))
        {
            throw new NotSupportedException("A regular local directory is required.");
        }

        return fullPath;
    }

    private static string ValidateFilePath(string filePath)
    {
        if (!Path.IsPathFullyQualified(filePath))
        {
            throw new ArgumentException("An absolute local file path is required.", nameof(filePath));
        }

        var fullPath = Path.GetFullPath(filePath);
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new NotSupportedException("UNC and device paths are not local file paths.");
        }

        ValidateLocalFixedPath(fullPath);

        if (!HasNoReparsePointParent(fullPath))
            throw new NotSupportedException("The path must not traverse a reparse-point parent.");

        var fileInfo = new FileInfo(fullPath);
        var attributes = File.GetAttributes(fullPath);
        if ((attributes & FileAttributes.Directory) != 0 ||
            (attributes & FileAttributes.ReparsePoint) != 0 ||
            fileInfo.LinkTarget is not null)
        {
            throw new NotSupportedException("The path must identify a regular local file without reparse points.");
        }

        return fullPath;
    }

    private static string CreateMutexName(string fullPath)
    {
        var canonicalPath = OperatingSystem.IsWindows() ? fullPath.ToUpperInvariant() : fullPath;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalPath));
        return $"Local\\HostAgent.NotificationCenter.Persistence.{Convert.ToHexString(hash)}";
    }

    internal static string CreateInitializationMutexName(string fullPath) =>
        CreateMutexName(fullPath) + ".initialize";

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static NotificationPreferenceStoreCasResult MapReadStatusToCas(
        NotificationPreferenceStoreReadResult read)
    {
        var status = read.Status switch
        {
            NotificationPreferenceStoreReadStatus.Missing => NotificationPreferenceStoreCasStatus.Missing,
            NotificationPreferenceStoreReadStatus.Corrupt => NotificationPreferenceStoreCasStatus.Conflict,
            NotificationPreferenceStoreReadStatus.Denied => NotificationPreferenceStoreCasStatus.Denied,
            NotificationPreferenceStoreReadStatus.Uncertain => NotificationPreferenceStoreCasStatus.Uncertain,
            _ => NotificationPreferenceStoreCasStatus.Unavailable
        };
        return new NotificationPreferenceStoreCasResult(status, read.Record, read.Code);
    }

    private static NotificationPreferenceStoreReadResult UnavailableRead(string code) =>
        new(NotificationPreferenceStoreReadStatus.Unavailable, null, code);

    private static NotificationPreferenceStoreReadResult CorruptRead(string code) =>
        new(NotificationPreferenceStoreReadStatus.Corrupt, null, code);

    private static NotificationPreferenceStoreReadResult DeniedRead() =>
        new(NotificationPreferenceStoreReadStatus.Denied, null, PersistenceCodes.Denied);

    private static NotificationPreferenceStoreCasResult UnavailableCas(string code) =>
        new(NotificationPreferenceStoreCasStatus.Unavailable, null, code);

    private static NotificationPreferenceStoreCasResult DeniedCas() =>
        new(NotificationPreferenceStoreCasStatus.Denied, null, PersistenceCodes.Denied);

    private static NotificationPreferenceStoreCasResult MissingCas() =>
        new(NotificationPreferenceStoreCasStatus.Missing, null, PersistenceCodes.Missing);

    private static NotificationPreferenceStoreCasResult UncertainCas() =>
        new(NotificationPreferenceStoreCasStatus.Uncertain, null, PersistenceCodes.Uncertain);
}
