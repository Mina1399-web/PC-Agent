using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HostAgent.OfflineBuild
{
    public sealed class OfflineNuGetSnapshotLease : IDisposable
    {
        private readonly List<SafeFileHandle> handles = new List<SafeFileHandle>();
        private readonly List<OfflineNuGetSnapshotSecurityState> securityStates = new List<OfflineNuGetSnapshotSecurityState>();
        private bool disposed;

        public string SnapshotPath { get; internal set; }
        public int PackageCount { get; internal set; }
        public long TotalBytes { get; internal set; }
        public bool LockAttempted { get; internal set; }
        public bool FullyLockedAndVerified { get; internal set; }
        public bool RetainWork { get; internal set; }
        public bool SecurityRestored { get; internal set; }

        internal void Keep(SafeFileHandle handle)
        {
            handles.Add(handle);
        }

        internal bool Owns(SafeFileHandle handle)
        {
            return handles.Contains(handle);
        }

        internal void Release(SafeFileHandle handle)
        {
            if (!handles.Remove(handle)) throw new InvalidOperationException("beta_offline_nuget_handle_ownership_invalid");
            handle.Dispose();
        }

        internal void KeepSecurityState(OfflineNuGetSnapshotSecurityState state) => securityStates.Add(state);

        internal IList<OfflineNuGetSnapshotSecurityState> SecurityStates => securityStates;

        public void VerifyLockedSnapshot() => OfflineNuGetFeedSnapshot.VerifyLockedSnapshot(this);

        public void RestoreOriginalSecurity() => OfflineNuGetFeedSnapshot.RestoreOriginalSecurity(this, null, null, null);

        public void RestoreOriginalSecurityForTest(Action<string> afterOriginalDaclRestored, Action<string> afterRelockDaclApplied, Action beforeFinalVerificationForTest) =>
            OfflineNuGetFeedSnapshot.RestoreOriginalSecurity(this, afterOriginalDaclRestored, afterRelockDaclApplied, beforeFinalVerificationForTest);

        public void RestoreFixtureDescriptorsForTest() => OfflineNuGetFeedSnapshot.RestoreFixtureDescriptorsForTest(this);

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            for (int i = handles.Count - 1; i >= 0; i--)
            {
                handles[i].Dispose();
            }
            handles.Clear();
        }
    }

    public sealed class OfflineNuGetSnapshotException : IOException
    {
        public OfflineNuGetSnapshotLease Lease { get; private set; }
        public OfflineNuGetSnapshotException(string message, OfflineNuGetSnapshotLease lease, Exception innerException)
            : base(message, innerException) { Lease = lease; }
    }

    internal sealed class OfflineNuGetSnapshotSecurityState
    {
        internal SafeFileHandle Handle;
        internal string RelativePath;
        internal ulong VolumeSerial;
        internal byte[] FileId;
        internal bool IsDirectory;
        internal byte[] OriginalDacl;
        internal byte[] OriginalDaclProtectedVersion;
        internal bool OriginalDaclPresent;
        internal bool OriginalDaclProtected;
        internal byte[] OriginalOwnerSid;
        internal byte[] OriginalGroupSid;
        internal byte[] RestrictedDacl;
        internal bool RestrictedDaclApplied;
        internal bool OriginalDaclApplied;
        internal List<OfflineNuGetFeedSnapshot.Entry> ExpectedEntries;
        internal byte[] ExpectedSha256;
        internal long ExpectedLength;
    }

    public static class OfflineNuGetFeedSnapshot
    {
        public const long MaximumPackageBytes = 64L * 1024L * 1024L;
        public const long MaximumTotalBytes = 1024L * 1024L * 1024L;
        private const uint GenericRead = 0x80000000;
        private const uint GenericWrite = 0x40000000;
        private const uint FileReadAttributes = 0x00000080;
        private const uint ReadControl = 0x00020000;
        private const uint WriteDac = 0x00040000;
        private const uint FileListDirectory = 0x00000001;
        private const uint ShareRead = 0x00000001;
        private const uint ShareWrite = 0x00000002;
        private const uint OpenExisting = 3;
        private const uint CreateNew = 1;
        private const uint FileAttributeNormal = 0x00000080;
        private const uint FileFlagBackupSemantics = 0x02000000;
        private const uint FileFlagOpenReparsePoint = 0x00200000;
        private const uint FileFlagSequentialScan = 0x08000000;
        private const uint FileAttributeDirectory = 0x00000010;
        private const uint FileAttributeReparsePoint = 0x00000400;
        private const int FileIdExtdDirectoryInfo = 0x13;
        private const int FileIdExtdDirectoryRestartInfo = 0x14;
        private const int FileAttributeTagInfo = 9;
        private const int FileIdInfo = 18;
        private const int SecurityInformationOwner = 0x00000001;
        private const int SecurityInformationGroup = 0x00000002;
        private const int SecurityInformationDacl = 0x00000004;
        private const int ProtectedDaclSecurityInformation = unchecked((int)0x80000000);
        private const int UnprotectedDaclSecurityInformation = 0x20000000;
        private const int SeFileObject = 1;
        private const ushort SeDaclProtected = 0x1000;
        private const uint DaclRevision = 1;
        private const int ErrorNoMoreFiles = 18;
        private const int DirectoryEntryHeaderSize = 88;
        private const int DirectoryEnumerationBufferSize = 64 * 1024;
        private const int CopyBufferSize = 1024 * 1024;
        private const int MaximumDirectories = 4096;
        private const int MaximumPackageFiles = 100000;

        private sealed class Identity
        {
            public ulong VolumeSerial;
            public byte[] FileId;
        }

        internal sealed class Entry
        {
            public string Name;
            public uint Attributes;
            public uint ReparseTag;
            public long Length;
            public byte[] FileId;
        }

        private sealed class DirectoryNode
        {
            public string RelativePath;
            public string SourcePath;
            public string DestinationPath;
            public Identity Identity;
            public Identity DestinationIdentity;
            public SafeFileHandle SourceHandle;
            public SafeFileHandle DestinationHandle;
            public List<Entry> Entries;
            public List<Entry> ExpectedDestinationEntries;
        }

        private sealed class DescriptorSnapshot
        {
            public byte[] Dacl;
            public bool DaclPresent;
            public bool DaclProtected;
            public byte[] OwnerSid;
            public byte[] GroupSid;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
        private static extern SafeFileHandle CreateFile(string path, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateDirectoryW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateDirectory(string path, IntPtr securityAttributes);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern uint GetSecurityInfo(SafeFileHandle handle, int objectType, int securityInfo,
            out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr securityDescriptor);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern uint SetSecurityInfo(SafeFileHandle handle, int objectType, int securityInfo,
            IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string descriptor, uint revision, out IntPtr securityDescriptor, out uint size);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSecurityDescriptorDacl(IntPtr securityDescriptor, out bool daclPresent, out IntPtr dacl, out bool daclDefaulted);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSecurityDescriptorControl(IntPtr securityDescriptor, out ushort control, out uint revision);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSecurityDescriptorOwner(IntPtr securityDescriptor, out IntPtr owner, out bool ownerDefaulted);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSecurityDescriptorGroup(IntPtr securityDescriptor, out IntPtr group, out bool groupDefaulted);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern uint GetLengthSid(IntPtr sid);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumeNameForVolumeMountPointW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumeNameForVolumeMountPoint(string volumeMountPoint, StringBuilder volumeName, uint bufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetFinalPathNameByHandleW")]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint pathLength, uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, [Out] byte[] buffer, uint bufferSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ReadFile(SafeFileHandle file, [Out] byte[] buffer, uint bytesToRead, out uint bytesRead, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WriteFile(SafeFileHandle file, byte[] buffer, uint bytesToWrite, out uint bytesWritten, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FlushFileBuffers(SafeFileHandle file);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFilePointerEx(SafeFileHandle file, long distanceToMove, out long newFilePointer, uint moveMethod);

        public static void AssertNoReparsePoint(uint attributes, string path)
        {
            if ((attributes & FileAttributeReparsePoint) != 0)
            {
                throw new InvalidDataException("beta_offline_reparse_point:" + path);
            }
        }

        public static void AssertCopyBounds(long fileBytes, long totalBytes, int packageCount, int maximumPackages, long maximumFileBytes, long maximumTotalBytes)
        {
            if (fileBytes < 0 || totalBytes < 0 || packageCount < 0 || maximumPackages < 1 ||
                maximumFileBytes < 1 || maximumTotalBytes < 1 || fileBytes > maximumFileBytes ||
                totalBytes > maximumTotalBytes || fileBytes > maximumTotalBytes - totalBytes ||
                packageCount >= maximumPackages)
            {
                throw new InvalidDataException("beta_offline_nuget_source_limit");
            }
        }

        public static OfflineNuGetSnapshotLease CopySnapshot(
            string sourcePath,
            string destinationPath,
            int maximumPackages,
            Action<string> validateDirectory,
            Action<string> validateFile,
            Action<string> afterEnumerationForTest,
            Action<string> afterLockForTest,
            long maximumFileBytes,
            long maximumTotalBytes,
            string currentSid)
        {
            if (String.IsNullOrWhiteSpace(sourcePath) || String.IsNullOrWhiteSpace(destinationPath) ||
                validateDirectory == null || validateFile == null || maximumPackages < 1 ||
                String.IsNullOrWhiteSpace(currentSid) || !System.Text.RegularExpressions.Regex.IsMatch(currentSid, @"^S-1-(?:\d+-){1,14}\d+$", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            {
                throw new InvalidDataException("beta_offline_nuget_snapshot_invalid");
            }

            string sourceFullPath = Path.GetFullPath(sourcePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string destinationFullPath = Path.GetFullPath(destinationPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            List<SafeFileHandle> sourceHandles = new List<SafeFileHandle>();
            OfflineNuGetSnapshotLease lease = new OfflineNuGetSnapshotLease();
            List<SafeFileHandle> sourceFileHandles = new List<SafeFileHandle>();
            List<DirectoryNode> directories = new List<DirectoryNode>();
            List<OfflineNuGetSnapshotSecurityState> fileSecurityStates = new List<OfflineNuGetSnapshotSecurityState>();
            try
            {
                List<DirectoryNode> sourceChain = OpenDirectoryChain(sourceFullPath, sourceHandles);
                DirectoryNode sourceRoot = sourceChain[sourceChain.Count - 1];
                string destinationParentPath = Path.GetDirectoryName(destinationFullPath);
                if (String.IsNullOrWhiteSpace(destinationParentPath)) throw new InvalidDataException("beta_offline_nuget_destination_path_invalid");
                DirectoryNode destinationParent = OpenParentChain(destinationParentPath, lease);
                validateDirectory(destinationParentPath);
                VerifyIdentity(destinationParent.DestinationHandle, destinationParent.Identity.VolumeSerial, destinationParent.Identity.FileId, destinationParent.RelativePath);
                CreateDirectoryExclusive(destinationParent.SourcePath, Path.GetFileName(destinationFullPath));

                string destinationLeaf = JoinChild(destinationParent.SourcePath, Path.GetFileName(destinationFullPath));
                SafeFileHandle destinationRootHandle = OpenDirectory(destinationLeaf, destinationParent.Identity.VolumeSerial);
                Identity destinationRootIdentity = GetIdentity(destinationRootHandle);
                string destinationCanonical = GetFinalPath(destinationRootHandle);
                lease.Keep(destinationRootHandle);
                validateDirectory(destinationFullPath);
                VerifyIdentity(destinationRootHandle, destinationRootIdentity.VolumeSerial, destinationRootIdentity.FileId, destinationCanonical);
                lease.SnapshotPath = destinationFullPath;

                DirectoryNode copyRoot = new DirectoryNode
                {
                    RelativePath = String.Empty,
                    SourcePath = sourceRoot.SourcePath,
                    DestinationPath = destinationCanonical,
                    Identity = sourceRoot.Identity,
                    DestinationIdentity = destinationRootIdentity,
                    SourceHandle = sourceRoot.SourceHandle,
                    DestinationHandle = destinationRootHandle,
                    Entries = null,
                    ExpectedDestinationEntries = new List<Entry>()
                };
                directories.Add(copyRoot);
                Stack<DirectoryNode> pending = new Stack<DirectoryNode>();
                pending.Push(copyRoot);
                HashSet<string> packageNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long totalBytes = 0;
                int packageCount = 0;

                while (pending.Count > 0)
                {
                    DirectoryNode directory = pending.Pop();
                    List<Entry> entries = Enumerate(directory.SourceHandle, directory.RelativePath);
                    directory.Entries = entries;
                    if (afterEnumerationForTest != null) afterEnumerationForTest(directory.RelativePath);

                    foreach (Entry entry in entries)
                    {
                        string relativeEntry = JoinRelative(directory.RelativePath, entry.Name);
                        AssertNoReparsePoint(entry.Attributes, relativeEntry);
                        string sourceEntryPath = JoinChild(directory.SourcePath, entry.Name);
                        string destinationEntryPath = JoinChild(directory.DestinationPath, entry.Name);

                        if ((entry.Attributes & FileAttributeDirectory) != 0)
                        {
                            if (directories.Count >= MaximumDirectories) throw new InvalidDataException("beta_offline_nuget_source_limit");
                            CreateDirectoryExclusive(directory.DestinationPath, entry.Name);
                            SafeFileHandle sourceChild = OpenDirectory(sourceEntryPath, sourceRoot.Identity.VolumeSerial);
                            sourceHandles.Add(sourceChild);
                            Identity sourceChildIdentity = GetIdentity(sourceChild);
                            VerifyExpectedIdentity(sourceChildIdentity, entry.FileId, sourceRoot.Identity.VolumeSerial, relativeEntry);
                            SafeFileHandle destinationChild = OpenDirectory(destinationEntryPath, destinationRootIdentity.VolumeSerial);
                            lease.Keep(destinationChild);
                            Identity destinationChildIdentity = GetIdentity(destinationChild);
                            validateDirectory(JoinChild(destinationFullPath, relativeEntry));
                            VerifyIdentity(destinationChild, destinationChildIdentity.VolumeSerial, destinationChildIdentity.FileId, relativeEntry);
                            directory.ExpectedDestinationEntries.Add(new Entry
                            {
                                Name = entry.Name,
                                Attributes = GetAttributes(destinationChild, relativeEntry),
                                ReparseTag = 0,
                                Length = 0,
                                FileId = destinationChildIdentity.FileId
                            });
                            DirectoryNode child = new DirectoryNode
                            {
                                RelativePath = relativeEntry,
                                SourcePath = GetFinalPath(sourceChild),
                                DestinationPath = GetFinalPath(destinationChild),
                                Identity = sourceChildIdentity,
                                DestinationIdentity = destinationChildIdentity,
                                SourceHandle = sourceChild,
                                DestinationHandle = destinationChild,
                                Entries = null,
                                ExpectedDestinationEntries = new List<Entry>()
                            };
                            directories.Add(child);
                            pending.Push(child);
                            continue;
                        }

                        if (!entry.Name.EndsWith(".nupkg", StringComparison.Ordinal))
                        {
                            throw new InvalidDataException("beta_offline_nuget_unexpected_file:" + relativeEntry);
                        }
                        AssertCopyBounds(entry.Length, totalBytes, packageCount, maximumPackages, maximumFileBytes, maximumTotalBytes);
                        packageCount++;
                        totalBytes += entry.Length;
                        if (packageCount > MaximumPackageFiles) throw new InvalidDataException("beta_offline_nuget_source_limit");
                        if (!packageNames.Add(relativeEntry)) throw new InvalidDataException("beta_offline_nuget_duplicate_package:" + relativeEntry);

                        if (afterEnumerationForTest != null) afterEnumerationForTest(relativeEntry);
                        SafeFileHandle sourceFile = OpenFileForRead(sourceEntryPath, sourceRoot.Identity.VolumeSerial);
                        sourceFileHandles.Add(sourceFile);
                        Identity actualFileIdentity = GetIdentity(sourceFile);
                        VerifyExpectedIdentity(actualFileIdentity, entry.FileId, sourceRoot.Identity.VolumeSerial, relativeEntry);
                        VerifyFileLength(sourceFile, entry.Length, relativeEntry);

                        SafeFileHandle destinationFile = CreateFileExclusive(destinationEntryPath, destinationRootIdentity.VolumeSerial);
                        Identity destinationFileIdentity;
                        byte[] sourceSha256;
                        byte[] sourceSha512;
                        long copiedBytes;
                        try
                        {
                            destinationFileIdentity = GetIdentity(destinationFile);
                            validateFile(Path.Combine(destinationFullPath, relativeEntry));
                            VerifyIdentity(destinationFile, destinationFileIdentity.VolumeSerial, destinationFileIdentity.FileId, relativeEntry);
                            copiedBytes = CopyAndHash(sourceFile, destinationFile, entry.Length, maximumFileBytes, maximumTotalBytes, totalBytes - entry.Length, out sourceSha256, out sourceSha512);
                            if (copiedBytes != entry.Length) throw new InvalidDataException("beta_offline_nuget_source_changed:" + relativeEntry);
                            if (!FlushFileBuffers(destinationFile)) ThrowWin32("beta_offline_nuget_snapshot_write_failed");
                        }
                        finally { destinationFile.Dispose(); }

                        SafeFileHandle destinationReadHandle = OpenSnapshotFileForRead(destinationEntryPath, destinationRootIdentity.VolumeSerial);
                        try
                        {
                            Identity destinationReadIdentity = GetIdentity(destinationReadHandle);
                            VerifyExpectedIdentity(destinationReadIdentity, destinationFileIdentity.FileId, destinationRootIdentity.VolumeSerial, relativeEntry);
                            VerifyFileLength(destinationReadHandle, entry.Length, relativeEntry);
                            byte[] destinationSha256;
                            byte[] destinationSha512;
                            long verifiedBytes = HashHandle(destinationReadHandle, entry.Length, maximumFileBytes, out destinationSha256, out destinationSha512);
                            if (verifiedBytes != copiedBytes || !EqualBytes(sourceSha256, destinationSha256) || !EqualBytes(sourceSha512, destinationSha512))
                                throw new InvalidDataException("beta_offline_nuget_snapshot_hash_mismatch:" + relativeEntry);
                            validateFile(Path.Combine(destinationFullPath, relativeEntry));
                            directory.ExpectedDestinationEntries.Add(new Entry
                            {
                                Name = entry.Name,
                                Attributes = GetAttributes(destinationReadHandle, relativeEntry),
                                ReparseTag = 0,
                                Length = entry.Length,
                                FileId = destinationReadIdentity.FileId
                            });
                            lease.Keep(destinationReadHandle);
                            fileSecurityStates.Add(new OfflineNuGetSnapshotSecurityState
                            {
                                Handle = destinationReadHandle,
                                RelativePath = relativeEntry,
                                VolumeSerial = destinationReadIdentity.VolumeSerial,
                                FileId = (byte[])destinationReadIdentity.FileId.Clone(),
                                IsDirectory = false,
                                ExpectedSha256 = (byte[])destinationSha256.Clone(),
                                ExpectedLength = entry.Length
                            });
                        }
                        catch
                        {
                            if (!lease.Owns(destinationReadHandle)) destinationReadHandle.Dispose();
                            throw;
                        }
                    }
                }

                if (packageCount < 1 || packageCount > maximumPackages) throw new InvalidDataException("beta_offline_nuget_source_limit");
                foreach (DirectoryNode directory in directories)
                {
                    VerifyIdentity(directory.SourceHandle, directory.Identity.VolumeSerial, directory.Identity.FileId, directory.RelativePath);
                    VerifyIdentity(directory.DestinationHandle, directory.DestinationIdentity.VolumeSerial, directory.DestinationIdentity.FileId, directory.RelativePath);
                    List<Entry> finalEntries = Enumerate(directory.SourceHandle, directory.RelativePath);
                    if (!SameEntries(directory.Entries, finalEntries)) throw new InvalidDataException("beta_offline_nuget_source_changed:" + directory.RelativePath);
                }

                FreezeDestinationDirectories(directories, fileSecurityStates, destinationFullPath, currentSid, lease, validateDirectory, afterLockForTest);

                lease.PackageCount = packageCount;
                lease.TotalBytes = totalBytes;
                foreach (SafeFileHandle handle in sourceFileHandles) handle.Dispose();
                sourceFileHandles.Clear();
                foreach (SafeFileHandle handle in sourceHandles) handle.Dispose();
                sourceHandles.Clear();
                return lease;
            }
            catch (Exception ex)
            {
                foreach (SafeFileHandle handle in sourceFileHandles) handle.Dispose();
                foreach (SafeFileHandle handle in sourceHandles) handle.Dispose();
                if (lease.LockAttempted && lease.RetainWork)
                {
                    throw new OfflineNuGetSnapshotException("beta_offline_nuget_snapshot_retained", lease, ex);
                }
                lease.Dispose();
                throw;
            }
        }

        private static List<DirectoryNode> OpenDirectoryChain(string path, List<SafeFileHandle> handles)
        {
            string root = Path.GetPathRoot(path);
            if (String.IsNullOrWhiteSpace(root) || root.StartsWith("\\\\", StringComparison.Ordinal)) throw new InvalidDataException("beta_offline_nuget_source_not_local");
            DriveInfo drive = new DriveInfo(root);
            if (drive.DriveType != DriveType.Fixed) throw new InvalidDataException("beta_offline_nuget_source_not_fixed");
            StringBuilder volumeName = new StringBuilder(128);
            if (!GetVolumeNameForVolumeMountPoint(root, volumeName, (uint)volumeName.Capacity)) ThrowWin32("beta_offline_nuget_volume_invalid");

            SafeFileHandle rootHandle = OpenDirectory(root, null);
            handles.Add(rootHandle);
            Identity rootIdentity = GetIdentity(rootHandle);
            string canonicalRoot = GetFinalPath(rootHandle);
            if (!canonicalRoot.StartsWith(volumeName.ToString(), StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("beta_offline_nuget_volume_changed");
            DirectoryNode rootNode = new DirectoryNode { SourcePath = canonicalRoot, DestinationPath = canonicalRoot, Identity = rootIdentity, SourceHandle = rootHandle, DestinationHandle = rootHandle, RelativePath = String.Empty };
            List<DirectoryNode> chain = new List<DirectoryNode> { rootNode };
            string remainder = path.Substring(root.Length).Trim(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string currentPath = canonicalRoot;
            Identity currentIdentity = rootIdentity;
            foreach (string component in remainder.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            {
                ValidateComponent(component);
                string childPath = JoinChild(currentPath, component);
                SafeFileHandle childHandle = OpenDirectory(childPath, rootIdentity.VolumeSerial);
                handles.Add(childHandle);
                Identity childIdentity = GetIdentity(childHandle);
                string canonicalChild = GetFinalPath(childHandle);
                if (!canonicalChild.StartsWith(canonicalRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("beta_offline_nuget_path_changed");
                DirectoryNode childNode = new DirectoryNode { SourcePath = canonicalChild, DestinationPath = canonicalChild, Identity = childIdentity, SourceHandle = childHandle, DestinationHandle = childHandle, RelativePath = component };
                chain.Add(childNode);
                currentPath = canonicalChild;
                currentIdentity = childIdentity;
            }
            DirectoryNode leaf = chain[chain.Count - 1];
            leaf.Identity = currentIdentity;
            return chain;
        }

        private static void FreezeDestinationDirectories(
            List<DirectoryNode> directories,
            List<OfflineNuGetSnapshotSecurityState> files,
            string destinationRootPath,
            string currentSid,
            OfflineNuGetSnapshotLease lease,
            Action<string> validateDirectory,
            Action<string> afterLockForTest)
        {
            List<OfflineNuGetSnapshotSecurityState> directoryStates = new List<OfflineNuGetSnapshotSecurityState>();
            foreach (DirectoryNode directory in directories)
            {
                Identity expectedIdentity = directory.DestinationIdentity;
                lease.Release(directory.DestinationHandle);
                SafeFileHandle frozenHandle = OpenDirectory(directory.DestinationPath, expectedIdentity.VolumeSerial, false, true);
                lease.Keep(frozenHandle);
                VerifyIdentity(frozenHandle, expectedIdentity.VolumeSerial, expectedIdentity.FileId, directory.RelativePath);
                string path = String.IsNullOrEmpty(directory.RelativePath)
                    ? destinationRootPath
                    : Path.Combine(destinationRootPath, directory.RelativePath);
                validateDirectory(path);
                directory.DestinationHandle = frozenHandle;
                OfflineNuGetSnapshotSecurityState state = new OfflineNuGetSnapshotSecurityState
                {
                    Handle = frozenHandle,
                    RelativePath = directory.RelativePath,
                    VolumeSerial = expectedIdentity.VolumeSerial,
                    FileId = (byte[])expectedIdentity.FileId.Clone(),
                    IsDirectory = true,
                    ExpectedEntries = directory.ExpectedDestinationEntries
                };
                directoryStates.Add(state);
            }

            List<OfflineNuGetSnapshotSecurityState> allStates = new List<OfflineNuGetSnapshotSecurityState>();
            allStates.AddRange(directoryStates);
            allStates.AddRange(files);
            foreach (OfflineNuGetSnapshotSecurityState state in allStates)
            {
                DescriptorSnapshot original = CaptureDescriptor(state.Handle);
                if (!original.DaclPresent || original.Dacl == null || original.OwnerSid == null || original.GroupSid == null)
                    throw new InvalidDataException("beta_offline_nuget_snapshot_descriptor_invalid:" + state.RelativePath);
                System.Security.Principal.SecurityIdentifier ownerSid = new System.Security.Principal.SecurityIdentifier(currentSid);
                byte[] expectedOwner = new byte[ownerSid.BinaryLength];
                ownerSid.GetBinaryForm(expectedOwner, 0);
                if (!EqualBytes(original.OwnerSid, expectedOwner)) throw new InvalidDataException("beta_offline_nuget_snapshot_owner_invalid:" + state.RelativePath);
                state.OriginalDacl = original.Dacl;
                state.OriginalDaclProtectedVersion = NormalizeInheritedAclFlags(original.Dacl);
                state.OriginalDaclPresent = original.DaclPresent;
                state.OriginalDaclProtected = original.DaclProtected;
                state.OriginalOwnerSid = original.OwnerSid;
                state.OriginalGroupSid = original.GroupSid;
                state.RestrictedDacl = BuildRestrictedDacl(currentSid, state.IsDirectory);
                lease.KeepSecurityState(state);
            }

            // From the first ACL operation onward, retain the attempt unless a later explicit
            // restore has verified every original descriptor. A partial lock is never reusable.
            lease.LockAttempted = true;
            lease.RetainWork = true;
            foreach (OfflineNuGetSnapshotSecurityState state in directoryStates)
            {
                SetDacl(state.Handle, state.RestrictedDacl, true);
                state.RestrictedDaclApplied = true;
                VerifyRestrictedDescriptor(state);
                if (afterLockForTest != null) afterLockForTest(state.RelativePath);
            }
            foreach (OfflineNuGetSnapshotSecurityState state in files)
            {
                SetDacl(state.Handle, state.RestrictedDacl, true);
                state.RestrictedDaclApplied = true;
                VerifyRestrictedDescriptor(state);
                if (afterLockForTest != null) afterLockForTest(state.RelativePath);
            }
            ValidateLockedSnapshot(lease);
        }

        internal static void VerifyLockedSnapshot(OfflineNuGetSnapshotLease lease)
        {
            if (lease == null || !lease.FullyLockedAndVerified)
                throw new InvalidDataException("beta_offline_nuget_snapshot_not_locked");
            ValidateLockedSnapshot(lease);
        }

        private static void ValidateLockedSnapshot(OfflineNuGetSnapshotLease lease)
        {
            if (lease == null || !lease.LockAttempted || !lease.RetainWork || lease.SecurityRestored || lease.SecurityStates.Count == 0)
                throw new InvalidDataException("beta_offline_nuget_snapshot_not_locked");
            lease.FullyLockedAndVerified = false;
            foreach (OfflineNuGetSnapshotSecurityState state in lease.SecurityStates)
            {
                if (!state.RestrictedDaclApplied) throw new InvalidDataException("beta_offline_nuget_snapshot_lock_incomplete:" + state.RelativePath);
                VerifyRestrictedDescriptor(state);
                VerifyIdentity(state.Handle, state.VolumeSerial, state.FileId, state.RelativePath);
                if (state.IsDirectory)
                {
                    if (!SameEntries(state.ExpectedEntries, Enumerate(state.Handle, state.RelativePath)))
                        throw new InvalidDataException("beta_offline_nuget_snapshot_changed:" + state.RelativePath);
                }
                else
                {
                    VerifyFileLength(state.Handle, state.ExpectedLength, state.RelativePath);
                    long bytes;
                    byte[] sha256;
                    byte[] sha512;
                    SeekToStart(state.Handle);
                    bytes = HashHandle(state.Handle, state.ExpectedLength, MaximumPackageBytes, out sha256, out sha512);
                    if (bytes != state.ExpectedLength || !EqualBytes(sha256, state.ExpectedSha256))
                        throw new InvalidDataException("beta_offline_nuget_snapshot_hash_mismatch:" + state.RelativePath);
                }
            }
            lease.FullyLockedAndVerified = true;
        }

        internal static void RestoreOriginalSecurity(
            OfflineNuGetSnapshotLease lease,
            Action<string> afterOriginalDaclRestoredForTest,
            Action<string> afterRelockDaclAppliedForTest,
            Action beforeFinalVerificationForTest)
        {
            if (lease == null || !lease.LockAttempted || !lease.RetainWork || !lease.FullyLockedAndVerified || lease.SecurityRestored)
                throw new InvalidDataException("beta_offline_nuget_snapshot_restore_state_invalid");
            List<OfflineNuGetSnapshotSecurityState> restoreOrder = new List<OfflineNuGetSnapshotSecurityState>(lease.SecurityStates);
            restoreOrder.Sort((left, right) => GetDepth(right.RelativePath, right.IsDirectory).CompareTo(GetDepth(left.RelativePath, left.IsDirectory)));
            try
            {
                VerifyLockedSnapshot(lease);
                lease.FullyLockedAndVerified = false;
                // Restore original ACL bytes child-first while keeping each descriptor protected.
                // This avoids inheriting the still-restricted parent DACL during the first pass.
                foreach (OfflineNuGetSnapshotSecurityState state in restoreOrder)
                {
                    SetDacl(state.Handle, state.OriginalDacl, true);
                    state.OriginalDaclApplied = true;
                    VerifyDescriptor(state, state.OriginalDaclProtectedVersion, true);
                    if (afterOriginalDaclRestoredForTest != null) afterOriginalDaclRestoredForTest(state.RelativePath);
                }

                // Restore the root last in the descriptor pass, then restore inherited/protected
                // state parent-first so inherited ACEs come from the original parent descriptors.
                OfflineNuGetSnapshotSecurityState root = null;
                foreach (OfflineNuGetSnapshotSecurityState state in lease.SecurityStates)
                    if (state.IsDirectory && String.IsNullOrEmpty(state.RelativePath)) { root = state; break; }
                if (root == null) throw new InvalidDataException("beta_offline_nuget_snapshot_root_missing");
                SetDacl(root.Handle, root.OriginalDacl, root.OriginalDaclProtected);
                VerifyOriginalDescriptor(root);

                List<OfflineNuGetSnapshotSecurityState> stateRestoreOrder = new List<OfflineNuGetSnapshotSecurityState>();
                foreach (OfflineNuGetSnapshotSecurityState state in lease.SecurityStates)
                    if (!Object.ReferenceEquals(state, root)) stateRestoreOrder.Add(state);
                stateRestoreOrder.Sort((left, right) => GetDepth(left.RelativePath, left.IsDirectory).CompareTo(GetDepth(right.RelativePath, right.IsDirectory)));
                foreach (OfflineNuGetSnapshotSecurityState state in stateRestoreOrder)
                {
                    SetDacl(state.Handle, state.OriginalDacl, state.OriginalDaclProtected);
                    state.OriginalDaclApplied = true;
                    VerifyOriginalDescriptor(state);
                }
                lease.SecurityRestored = true;
                lease.FullyLockedAndVerified = false;
                lease.RetainWork = false;
            }
            catch (Exception ex)
            {
                lease.RetainWork = true;
                lease.FullyLockedAndVerified = false;
                lease.SecurityRestored = false;
                Exception relockFailure = null;
                try
                {
                    // Re-lock root first, then descendants, so a failed restoration remains private.
                    List<OfflineNuGetSnapshotSecurityState> relockOrder = new List<OfflineNuGetSnapshotSecurityState>(lease.SecurityStates);
                    relockOrder.Sort((left, right) => GetDepth(left.RelativePath, left.IsDirectory).CompareTo(GetDepth(right.RelativePath, right.IsDirectory)));
                    foreach (OfflineNuGetSnapshotSecurityState state in relockOrder)
                    {
                        SetDacl(state.Handle, state.RestrictedDacl, true);
                        state.RestrictedDaclApplied = true;
                        VerifyRestrictedDescriptor(state);
                        if (afterRelockDaclAppliedForTest != null) afterRelockDaclAppliedForTest(state.RelativePath);
                    }
                    if (beforeFinalVerificationForTest != null) beforeFinalVerificationForTest();
                    ValidateLockedSnapshot(lease);
                }
                catch (Exception relockEx)
                {
                    relockFailure = relockEx;
                    lease.FullyLockedAndVerified = false;
                }
                if (relockFailure == null)
                    throw new InvalidDataException("beta_offline_nuget_snapshot_acl_restore_failed_relocked_verified", ex);
                throw new InvalidDataException("beta_offline_nuget_snapshot_acl_restore_failed_relock_unverified", new AggregateException(ex, relockFailure));
            }
        }

        // Test-fixture recovery only. Production code never calls this escape hatch; it exists so
        // injected partial-lock/relock failures can restore disposable fixture ACLs after assertions.
        internal static void RestoreFixtureDescriptorsForTest(OfflineNuGetSnapshotLease lease)
        {
            if (lease == null || !lease.LockAttempted || lease.SecurityRestored || lease.SecurityStates.Count == 0)
                throw new InvalidDataException("beta_offline_nuget_snapshot_fixture_recovery_state_invalid");
            List<OfflineNuGetSnapshotSecurityState> protectedOrder = new List<OfflineNuGetSnapshotSecurityState>(lease.SecurityStates);
            protectedOrder.Sort((left, right) => GetDepth(right.RelativePath, right.IsDirectory).CompareTo(GetDepth(left.RelativePath, left.IsDirectory)));
            foreach (OfflineNuGetSnapshotSecurityState state in protectedOrder)
            {
                VerifyIdentity(state.Handle, state.VolumeSerial, state.FileId, state.RelativePath);
                SetDacl(state.Handle, state.OriginalDacl, true);
                VerifyDescriptor(state, state.OriginalDaclProtectedVersion, true);
            }
            OfflineNuGetSnapshotSecurityState root = null;
            foreach (OfflineNuGetSnapshotSecurityState state in lease.SecurityStates)
                if (state.IsDirectory && String.IsNullOrEmpty(state.RelativePath)) { root = state; break; }
            if (root == null) throw new InvalidDataException("beta_offline_nuget_snapshot_root_missing");
            SetDacl(root.Handle, root.OriginalDacl, root.OriginalDaclProtected);
            VerifyOriginalDescriptor(root);
            List<OfflineNuGetSnapshotSecurityState> stateRestoreOrder = new List<OfflineNuGetSnapshotSecurityState>();
            foreach (OfflineNuGetSnapshotSecurityState state in lease.SecurityStates)
                if (!Object.ReferenceEquals(state, root)) stateRestoreOrder.Add(state);
            stateRestoreOrder.Sort((left, right) => GetDepth(left.RelativePath, left.IsDirectory).CompareTo(GetDepth(right.RelativePath, right.IsDirectory)));
            foreach (OfflineNuGetSnapshotSecurityState state in stateRestoreOrder)
            {
                SetDacl(state.Handle, state.OriginalDacl, state.OriginalDaclProtected);
                VerifyOriginalDescriptor(state);
            }
            lease.FullyLockedAndVerified = false;
            lease.RetainWork = false;
            lease.SecurityRestored = true;
        }

        private static int GetDepth(string relativePath, bool isDirectory)
        {
            if (String.IsNullOrEmpty(relativePath)) return 0;
            int depth = 1;
            for (int i = 0; i < relativePath.Length; i++) if (relativePath[i] == Path.DirectorySeparatorChar || relativePath[i] == Path.AltDirectorySeparatorChar) depth++;
            return isDirectory ? depth : depth + 1;
        }

        private static DescriptorSnapshot CaptureDescriptor(SafeFileHandle handle)
        {
            IntPtr owner;
            IntPtr group;
            IntPtr dacl;
            IntPtr sacl;
            IntPtr descriptor;
            uint result = GetSecurityInfo(handle, SeFileObject, SecurityInformationOwner | SecurityInformationGroup | SecurityInformationDacl,
                out owner, out group, out dacl, out sacl, out descriptor);
            if (result != 0) throw new Win32Exception((int)result, "beta_offline_nuget_security_read_failed");
            try
            {
                bool present;
                bool defaulted;
                if (!GetSecurityDescriptorDacl(descriptor, out present, out dacl, out defaulted)) ThrowWin32("beta_offline_nuget_dacl_read_failed");
                ushort control;
                uint revision;
                if (!GetSecurityDescriptorControl(descriptor, out control, out revision)) ThrowWin32("beta_offline_nuget_descriptor_control_read_failed");
                IntPtr descriptorOwner;
                IntPtr descriptorGroup;
                bool sidDefaulted;
                if (!GetSecurityDescriptorOwner(descriptor, out descriptorOwner, out sidDefaulted)) ThrowWin32("beta_offline_nuget_owner_read_failed");
                if (!GetSecurityDescriptorGroup(descriptor, out descriptorGroup, out sidDefaulted)) ThrowWin32("beta_offline_nuget_group_read_failed");
                return new DescriptorSnapshot
                {
                    Dacl = present && dacl != IntPtr.Zero ? CopyAcl(dacl) : null,
                    DaclPresent = present,
                    DaclProtected = (control & SeDaclProtected) != 0,
                    OwnerSid = CopySid(descriptorOwner),
                    GroupSid = CopySid(descriptorGroup)
                };
            }
            finally { LocalFree(descriptor); }
        }

        private static byte[] CopyAcl(IntPtr acl)
        {
            int size = (ushort)Marshal.ReadInt16(acl, 2);
            if (size < 8) throw new InvalidDataException("beta_offline_nuget_dacl_invalid");
            byte[] bytes = new byte[size];
            Marshal.Copy(acl, bytes, 0, size);
            return bytes;
        }

        private static byte[] NormalizeInheritedAclFlags(byte[] acl)
        {
            byte[] normalized = (byte[])acl.Clone();
            if (normalized.Length < 8) throw new InvalidDataException("beta_offline_nuget_dacl_invalid");
            int aceCount = BitConverter.ToUInt16(normalized, 4);
            int offset = 8;
            for (int i = 0; i < aceCount; i++)
            {
                if (offset > normalized.Length - 4) throw new InvalidDataException("beta_offline_nuget_dacl_invalid");
                int aceSize = BitConverter.ToUInt16(normalized, offset + 2);
                if (aceSize < 4 || aceSize > normalized.Length - offset) throw new InvalidDataException("beta_offline_nuget_dacl_invalid");
                normalized[offset + 1] = (byte)(normalized[offset + 1] & ~0x10); // INHERITED_ACE is reconstructed from the restored parent.
                offset += aceSize;
            }
            if (offset > normalized.Length) throw new InvalidDataException("beta_offline_nuget_dacl_invalid");
            return normalized;
        }

        private static byte[] CopySid(IntPtr sid)
        {
            if (sid == IntPtr.Zero) return null;
            uint length = GetLengthSid(sid);
            if (length == 0 || length > 1024) ThrowWin32("beta_offline_nuget_sid_invalid");
            byte[] bytes = new byte[(int)length];
            Marshal.Copy(sid, bytes, 0, (int)length);
            return bytes;
        }

        private static byte[] BuildRestrictedDacl(string currentSid, bool directory)
        {
            // Deny only mutating file rights. GenericWrite also includes READ_CONTROL and SYNCHRONIZE,
            // which would otherwise block the read-only NuGet restore that this snapshot serves.
            string userDeny = "(D;;0x000D0156;;;" + currentSid + ")";
            string ownerDeny = "(D;;WDWO;;;OW)";
            string principals = "(A;;FA;;;SY)(A;;FA;;;BA)(A;;" + (directory ? "FRFX" : "FR") + ";;;" + currentSid + ")";
            IntPtr descriptor;
            uint size;
            string sddl = "D:P" + userDeny + ownerDeny + principals;
            if (!ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, DaclRevision, out descriptor, out size))
                ThrowWin32("beta_offline_nuget_dacl_build_failed");
            try
            {
                bool present;
                bool defaulted;
                IntPtr dacl;
                if (!GetSecurityDescriptorDacl(descriptor, out present, out dacl, out defaulted) || !present || dacl == IntPtr.Zero)
                    ThrowWin32("beta_offline_nuget_dacl_build_failed");
                return CopyAcl(dacl);
            }
            finally { LocalFree(descriptor); }
        }

        private static void SetDacl(SafeFileHandle handle, byte[] aclBytes, bool protect)
        {
            IntPtr acl = Marshal.AllocHGlobal(aclBytes.Length);
            try
            {
                Marshal.Copy(aclBytes, 0, acl, aclBytes.Length);
                int securityInfo = SecurityInformationDacl | (protect ? ProtectedDaclSecurityInformation : UnprotectedDaclSecurityInformation);
                uint result = SetSecurityInfo(handle, SeFileObject, securityInfo, IntPtr.Zero, IntPtr.Zero, acl, IntPtr.Zero);
                if (result != 0) throw new Win32Exception((int)result, "beta_offline_nuget_dacl_write_failed");
            }
            finally { Marshal.FreeHGlobal(acl); }
        }

        private static void VerifyRestrictedDescriptor(OfflineNuGetSnapshotSecurityState state)
        {
            DescriptorSnapshot current = CaptureDescriptor(state.Handle);
            if (!current.DaclPresent || !current.DaclProtected || !EqualBytes(current.Dacl, state.RestrictedDacl) ||
                !EqualBytes(current.OwnerSid, state.OriginalOwnerSid) || !EqualBytes(current.GroupSid, state.OriginalGroupSid))
                throw new InvalidDataException("beta_offline_nuget_snapshot_dacl_changed:" + state.RelativePath);
        }

        private static void VerifyOriginalDescriptor(OfflineNuGetSnapshotSecurityState state)
        {
            VerifyDescriptor(state, state.OriginalDacl, state.OriginalDaclProtected);
        }

        private static void VerifyDescriptor(OfflineNuGetSnapshotSecurityState state, byte[] expectedDacl, bool expectedProtected)
        {
            DescriptorSnapshot current = CaptureDescriptor(state.Handle);
            if (current.DaclPresent != state.OriginalDaclPresent || current.DaclProtected != expectedProtected ||
                !EqualBytes(current.Dacl, expectedDacl) || !EqualBytes(current.OwnerSid, state.OriginalOwnerSid) ||
                !EqualBytes(current.GroupSid, state.OriginalGroupSid))
                throw new InvalidDataException("beta_offline_nuget_snapshot_dacl_restore_mismatch:" + state.RelativePath);
        }

        private static void SeekToStart(SafeFileHandle handle)
        {
            long position;
            if (!SetFilePointerEx(handle, 0, out position, 0)) ThrowWin32("beta_offline_nuget_snapshot_seek_failed");
        }

        private static DirectoryNode OpenParentChain(string path, OfflineNuGetSnapshotLease lease)
        {
            List<SafeFileHandle> handles = new List<SafeFileHandle>();
            try
            {
                List<DirectoryNode> chain = OpenDirectoryChain(path, handles);
                DirectoryNode leaf = chain[chain.Count - 1];
                foreach (SafeFileHandle handle in handles) lease.Keep(handle);
                handles.Clear();
                return leaf;
            }
            catch
            {
                foreach (SafeFileHandle handle in handles) handle.Dispose();
                throw;
            }
        }

        private static SafeFileHandle OpenDirectory(string path, ulong? expectedVolumeSerial, bool allowWriteShare = true, bool requestWriteDac = false)
        {
            uint shareMode = ShareRead | (allowWriteShare ? ShareWrite : 0);
            uint desiredAccess = FileListDirectory | FileReadAttributes | (requestWriteDac ? ReadControl | WriteDac : 0);
            SafeFileHandle handle = CreateFile(path, desiredAccess, shareMode, IntPtr.Zero, OpenExisting,
                FileAttributeNormal | FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
            CheckHandle(handle, "beta_offline_nuget_directory_open_failed");
            try
            {
                Identity identity = GetIdentity(handle);
                if (expectedVolumeSerial.HasValue && identity.VolumeSerial != expectedVolumeSerial.Value) throw new InvalidDataException("beta_offline_nuget_volume_changed:" + path);
                uint attributes = GetAttributes(handle, path);
                AssertNoReparsePoint(attributes, path);
                if ((attributes & FileAttributeDirectory) == 0) throw new InvalidDataException("beta_offline_nuget_not_directory:" + path);
                return handle;
            }
            catch { handle.Dispose(); throw; }
        }

        private static SafeFileHandle OpenFileForRead(string path, ulong expectedVolumeSerial)
        {
            SafeFileHandle handle = CreateFile(path, GenericRead | FileReadAttributes, ShareRead, IntPtr.Zero, OpenExisting,
                FileAttributeNormal | FileFlagOpenReparsePoint | FileFlagSequentialScan, IntPtr.Zero);
            CheckHandle(handle, "beta_offline_nuget_source_open_failed:" + path);
            try
            {
                Identity identity = GetIdentity(handle);
                if (identity.VolumeSerial != expectedVolumeSerial) throw new InvalidDataException("beta_offline_nuget_volume_changed:" + path);
                uint attributes = GetAttributes(handle, path);
                AssertNoReparsePoint(attributes, path);
                if ((attributes & FileAttributeDirectory) != 0) throw new InvalidDataException("beta_offline_nuget_source_not_file:" + path);
                return handle;
            }
            catch { handle.Dispose(); throw; }
        }

        private static SafeFileHandle OpenSnapshotFileForRead(string path, ulong expectedVolumeSerial)
        {
            SafeFileHandle handle = CreateFile(path, GenericRead | WriteDac, ShareRead, IntPtr.Zero, OpenExisting,
                FileAttributeNormal | FileFlagOpenReparsePoint | FileFlagSequentialScan, IntPtr.Zero);
            CheckHandle(handle, "beta_offline_nuget_snapshot_security_open_failed:" + path);
            try
            {
                Identity identity = GetIdentity(handle);
                if (identity.VolumeSerial != expectedVolumeSerial) throw new InvalidDataException("beta_offline_nuget_volume_changed:" + path);
                uint attributes = GetAttributes(handle, path);
                AssertNoReparsePoint(attributes, path);
                if ((attributes & FileAttributeDirectory) != 0) throw new InvalidDataException("beta_offline_nuget_snapshot_not_file:" + path);
                return handle;
            }
            catch { handle.Dispose(); throw; }
        }

        private static SafeFileHandle CreateFileExclusive(string path, ulong expectedVolumeSerial)
        {
            SafeFileHandle handle = CreateFile(path, GenericRead | GenericWrite | FileReadAttributes, ShareRead, IntPtr.Zero, CreateNew,
                FileAttributeNormal | FileFlagOpenReparsePoint | FileFlagSequentialScan, IntPtr.Zero);
            CheckHandle(handle, "beta_offline_nuget_snapshot_create_failed:" + path);
            try
            {
                Identity identity = GetIdentity(handle);
                if (identity.VolumeSerial != expectedVolumeSerial) throw new InvalidDataException("beta_offline_nuget_destination_volume_changed:" + path);
                uint attributes = GetAttributes(handle, path);
                AssertNoReparsePoint(attributes, path);
                if ((attributes & FileAttributeDirectory) != 0) throw new InvalidDataException("beta_offline_nuget_snapshot_not_file:" + path);
                return handle;
            }
            catch { handle.Dispose(); throw; }
        }

        private static void CreateDirectoryExclusive(string parentPath, string name)
        {
            ValidateComponent(name);
            string path = JoinChild(parentPath, name);
            if (!CreateDirectory(path, IntPtr.Zero)) ThrowWin32("beta_offline_nuget_snapshot_directory_create_failed:" + path);
        }

        private static List<Entry> Enumerate(SafeFileHandle directory, string relativePath)
        {
            List<Entry> entries = new List<Entry>();
            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            byte[] buffer = new byte[DirectoryEnumerationBufferSize];
            int infoClass = FileIdExtdDirectoryRestartInfo;
            while (true)
            {
                if (!GetFileInformationByHandleEx(directory, infoClass, buffer, (uint)buffer.Length))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == ErrorNoMoreFiles) break;
                    throw new Win32Exception(error, "beta_offline_nuget_directory_enumeration_failed:" + relativePath);
                }
                infoClass = FileIdExtdDirectoryInfo;
                int offset = 0;
                while (true)
                {
                    if (offset < 0 || offset > buffer.Length - DirectoryEntryHeaderSize) throw new InvalidDataException("beta_offline_nuget_directory_entry_invalid:" + relativePath);
                    uint nextOffset = BitConverter.ToUInt32(buffer, offset);
                    uint fileAttributes = BitConverter.ToUInt32(buffer, offset + 56);
                    uint fileNameLength = BitConverter.ToUInt32(buffer, offset + 60);
                    uint reparseTag = BitConverter.ToUInt32(buffer, offset + 68);
                    if ((fileNameLength & 1) != 0 || fileNameLength > buffer.Length - offset - DirectoryEntryHeaderSize)
                        throw new InvalidDataException("beta_offline_nuget_directory_entry_invalid:" + relativePath);
                    string name = Encoding.Unicode.GetString(buffer, offset + DirectoryEntryHeaderSize, (int)fileNameLength);
                    if (name != "." && name != "..")
                    {
                        if (entries.Count >= MaximumPackageFiles + MaximumDirectories) throw new InvalidDataException("beta_offline_nuget_source_limit");
                        ValidateComponent(name);
                        if (!names.Add(name)) throw new InvalidDataException("beta_offline_nuget_duplicate_name:" + JoinRelative(relativePath, name));
                        AssertNoReparsePoint(fileAttributes, JoinRelative(relativePath, name));
                        long length = BitConverter.ToInt64(buffer, offset + 40);
                        if ((fileAttributes & FileAttributeDirectory) == 0 && length < 0) throw new InvalidDataException("beta_offline_nuget_source_size_invalid");
                        byte[] fileId = new byte[16];
                        Buffer.BlockCopy(buffer, offset + 72, fileId, 0, fileId.Length);
                        entries.Add(new Entry { Name = name, Attributes = fileAttributes, ReparseTag = reparseTag, Length = length, FileId = fileId });
                    }
                    if (nextOffset == 0) break;
                    if (nextOffset < DirectoryEntryHeaderSize || nextOffset > buffer.Length - offset - DirectoryEntryHeaderSize)
                        throw new InvalidDataException("beta_offline_nuget_directory_entry_invalid:" + relativePath);
                    offset += (int)nextOffset;
                }
            }
            return entries;
        }

        private static Identity GetIdentity(SafeFileHandle handle)
        {
            byte[] data = new byte[24];
            if (!GetFileInformationByHandleEx(handle, FileIdInfo, data, (uint)data.Length)) ThrowWin32("beta_offline_file_identity_unavailable");
            ulong volume = BitConverter.ToUInt64(data, 0);
            byte[] fileId = new byte[16];
            Buffer.BlockCopy(data, 8, fileId, 0, fileId.Length);
            return new Identity { VolumeSerial = volume, FileId = fileId };
        }

        private static uint GetAttributes(SafeFileHandle handle, string path)
        {
            byte[] data = new byte[8];
            if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfo, data, (uint)data.Length)) ThrowWin32("beta_offline_handle_attributes_unavailable:" + path);
            return BitConverter.ToUInt32(data, 0);
        }

        private static string GetFinalPath(SafeFileHandle handle)
        {
            StringBuilder path = new StringBuilder(32768);
            uint length = GetFinalPathNameByHandle(handle, path, (uint)path.Capacity, 0x1);
            if (length == 0 || length >= path.Capacity) ThrowWin32("beta_offline_canonical_path_unavailable");
            return path.ToString();
        }

        private static void VerifyIdentity(SafeFileHandle handle, ulong volumeSerial, byte[] fileId, string path)
        {
            Identity current = GetIdentity(handle);
            VerifyExpectedIdentity(current, fileId, volumeSerial, path);
        }

        private static void VerifyExpectedIdentity(Identity actual, byte[] expectedFileId, ulong expectedVolumeSerial, string path)
        {
            if (actual.VolumeSerial != expectedVolumeSerial || !EqualBytes(actual.FileId, expectedFileId))
                throw new InvalidDataException("beta_offline_nuget_source_identity_changed:" + path);
        }

        private static void VerifyFileLength(SafeFileHandle handle, long expected, string path)
        {
            byte[] data = new byte[24];
            if (!GetFileInformationByHandleEx(handle, 1, data, (uint)data.Length)) ThrowWin32("beta_offline_nuget_file_info_unavailable:" + path);
            long length = BitConverter.ToInt64(data, 8);
            bool isDirectory = data[21] != 0;
            if (isDirectory || length != expected) throw new InvalidDataException("beta_offline_nuget_source_changed:" + path);
        }

        private static long CopyAndHash(SafeFileHandle source, SafeFileHandle destination, long expectedLength, long maximumFileBytes, long maximumTotalBytes, long totalBefore, out byte[] sha256, out byte[] sha512)
        {
            using (IncrementalHash hash256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            using (IncrementalHash hash512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512))
            {
                byte[] buffer = new byte[CopyBufferSize];
                long count = 0;
                while (true)
                {
                    uint read;
                    if (!ReadFile(source, buffer, (uint)buffer.Length, out read, IntPtr.Zero)) ThrowWin32("beta_offline_nuget_source_read_failed");
                    if (read == 0) break;
                    if (count > maximumFileBytes - read || totalBefore > maximumTotalBytes - count - read)
                        throw new InvalidDataException("beta_offline_nuget_source_limit");
                    uint written;
                    if (!WriteFile(destination, buffer, read, out written, IntPtr.Zero) || written != read) ThrowWin32("beta_offline_nuget_snapshot_write_failed");
                    hash256.AppendData(buffer, 0, (int)read);
                    hash512.AppendData(buffer, 0, (int)read);
                    count += read;
                }
                if (count != expectedLength) throw new InvalidDataException("beta_offline_nuget_source_changed");
                sha256 = hash256.GetHashAndReset();
                sha512 = hash512.GetHashAndReset();
                return count;
            }
        }

        private static long HashHandle(SafeFileHandle handle, long expectedLength, long maximumFileBytes, out byte[] sha256, out byte[] sha512)
        {
            using (IncrementalHash hash256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            using (IncrementalHash hash512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512))
            {
                byte[] buffer = new byte[CopyBufferSize];
                long count = 0;
                while (true)
                {
                    uint read;
                    if (!ReadFile(handle, buffer, (uint)buffer.Length, out read, IntPtr.Zero)) ThrowWin32("beta_offline_nuget_snapshot_read_failed");
                    if (read == 0) break;
                    if (count > maximumFileBytes - read) throw new InvalidDataException("beta_offline_nuget_source_limit");
                    hash256.AppendData(buffer, 0, (int)read);
                    hash512.AppendData(buffer, 0, (int)read);
                    count += read;
                }
                if (count != expectedLength) throw new InvalidDataException("beta_offline_nuget_snapshot_size_mismatch");
                sha256 = hash256.GetHashAndReset();
                sha512 = hash512.GetHashAndReset();
                return count;
            }
        }

        private static bool SameEntries(List<Entry> expected, List<Entry> actual)
        {
            if (expected == null || actual == null || expected.Count != actual.Count) return false;
            Dictionary<string, Entry> byName = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            foreach (Entry entry in actual) byName.Add(entry.Name, entry);
            foreach (Entry entry in expected)
            {
                Entry other;
                if (!byName.TryGetValue(entry.Name, out other) || entry.Attributes != other.Attributes || entry.ReparseTag != other.ReparseTag ||
                    entry.Length != other.Length || !EqualBytes(entry.FileId, other.FileId)) return false;
            }
            return true;
        }

        private static void ValidateComponent(string component)
        {
            if (String.IsNullOrEmpty(component) || component == "." || component == ".." ||
                component.IndexOfAny(new[] { '\\', '/', ':' }) >= 0 || component.IndexOf('\0') >= 0)
                throw new InvalidDataException("beta_offline_nuget_path_component_invalid");
        }

        private static string JoinChild(string directory, string name)
        {
            return Path.Combine(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), name);
        }

        private static string JoinRelative(string directory, string name)
        {
            return String.IsNullOrEmpty(directory) ? name : directory + Path.DirectorySeparatorChar + name;
        }

        private static bool EqualBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }

        private static void CheckHandle(SafeFileHandle handle, string errorCode)
        {
            if (handle == null) throw new InvalidDataException(errorCode);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error, errorCode);
            }
        }

        private static void ThrowWin32(string errorCode)
        {
            int error = Marshal.GetLastWin32Error();
            throw new Win32Exception(error, errorCode);
        }
    }
}
