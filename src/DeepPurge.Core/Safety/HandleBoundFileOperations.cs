using System.ComponentModel;
using System.Security.AccessControl;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace DeepPurge.Core.Safety;

internal enum FileOperationScopeKind
{
    Exact,
    Tree,
    Sibling,
}

internal readonly record struct FileOperationScope(string RootPath, FileOperationScopeKind Kind)
{
    public static FileOperationScope Exact(string path)
        => new(SafetyGuard.NormalizePath(path), FileOperationScopeKind.Exact);

    public static FileOperationScope Tree(string path)
        => new(SafetyGuard.NormalizePath(path), FileOperationScopeKind.Tree);

    public static FileOperationScope Sibling(string path)
        => new(SafetyGuard.NormalizePath(path), FileOperationScopeKind.Sibling);

    public bool Allows(string path)
    {
        var normalized = SafetyGuard.NormalizePath(path);
        return Kind switch
        {
            FileOperationScopeKind.Exact =>
                normalized.Equals(RootPath, StringComparison.OrdinalIgnoreCase),
            FileOperationScopeKind.Tree =>
                SafetyGuard.IsSamePathOrDescendant(normalized, RootPath),
            FileOperationScopeKind.Sibling =>
                string.Equals(
                    Path.GetDirectoryName(normalized),
                    Path.GetDirectoryName(RootPath),
                    StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }
}

internal readonly record struct FileObjectIdentity(uint VolumeSerialNumber, ulong FileIndex);

internal enum IdentityDeleteOutcome
{
    Deleted,
    Missing,
    Replaced,
    Failed,
}

/// <summary>
/// An opened filesystem object whose reparse status, final path, type, and
/// object identity have been validated. The handle deliberately withholds
/// delete sharing so the object cannot be renamed or replaced between
/// validation and disposition.
/// </summary>
internal sealed class ValidatedFileTarget : IDisposable
{
    private bool _disposed;
    private bool _markedForDeletion;

    internal ValidatedFileTarget(
        SafeFileHandle handle,
        string finalPath,
        FileObjectIdentity identity,
        FileAttributes attributes,
        long sizeBytes,
        FileOperationScope scope,
        bool requireGlobalSafety)
    {
        Handle = handle;
        CurrentPath = finalPath;
        Identity = identity;
        Attributes = attributes;
        SizeBytes = sizeBytes;
        Scope = scope;
        RequireGlobalSafety = requireGlobalSafety;
    }

    internal SafeFileHandle Handle { get; }
    internal string CurrentPath { get; private set; }
    internal FileObjectIdentity Identity { get; }
    internal FileAttributes Attributes { get; private set; }
    internal long SizeBytes { get; }
    internal FileOperationScope Scope { get; }
    internal bool RequireGlobalSafety { get; }
    internal bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;

    internal bool Revalidate(out string reason)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!HandleBoundFileOperations.TryOpenValidated(
                CurrentPath,
                IsDirectory,
                Scope,
                HandleBoundFileOperations.ReadAttributes,
                FileShare.Read | FileShare.Write | FileShare.Delete,
                out var current,
                out reason,
                out _,
                RequireGlobalSafety))
            return false;

        using (current)
        {
            if (current!.Identity != Identity ||
                !current.CurrentPath.Equals(CurrentPath, StringComparison.OrdinalIgnoreCase))
            {
                reason = "The path no longer resolves to the validated filesystem object.";
                return false;
            }
        }

        reason = "";
        return true;
    }

    internal bool TryOverwriteWithRandomData(out string reason)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsDirectory)
        {
            reason = "Directories cannot be overwritten.";
            return false;
        }

        if (!Revalidate(out reason))
            return false;

        // Every hard link names the same data, so overwriting one link wipes
        // the file under all of its names (a "duplicate" that is really a
        // link to the copy being kept, for one).
        if (!HandleBoundFileOperations.TryReadLinkCount(Handle, out var links, out reason))
            return false;
        if (links > 1)
        {
            var others = links == 2 ? "the other link" : $"the other {links - 1} links";
            reason = $"This file has {links} hard links, so overwriting it would also wipe {others}. " +
                     "Secure delete was refused; a normal delete removes just this link.";
            return false;
        }

        if (!HandleBoundFileOperations.TryClearReadOnly(this, out reason))
            return false;

        try
        {
            const int bufferSize = 64 * 1024;
            var buffer = new byte[bufferSize];
            long offset = 0;
            while (offset < SizeBytes)
            {
                RandomNumberGenerator.Fill(buffer);
                var count = (int)Math.Min(buffer.Length, SizeBytes - offset);
                RandomAccess.Write(Handle, buffer.AsSpan(0, count), offset);
                offset += count;
            }

            RandomAccess.FlushToDisk(Handle);
            reason = "";
            return true;
        }
        catch (Exception ex)
        {
            reason = $"Random overwrite failed: {ex.Message}";
            return false;
        }
    }

    internal bool TryRenameToOpaqueSibling(out string reason)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!Revalidate(out reason)) return false;

        var parent = Path.GetDirectoryName(CurrentPath);
        if (string.IsNullOrWhiteSpace(parent))
        {
            reason = "The target has no valid parent directory.";
            return false;
        }

        for (var attempt = 0; attempt < 8; attempt++)
        {
            var candidate = Path.Combine(
                parent,
                Convert.ToHexString(RandomNumberGenerator.GetBytes(12)) + ".tmp");
            if (!Scope.Allows(candidate)) continue;

            if (!HandleBoundFileOperations.TryRename(
                    Handle,
                    candidate,
                    out reason,
                    out var win32Error))
            {
                if (win32Error is 80 or 183) continue;
                return false;
            }

            if (!HandleBoundFileOperations.TryReadMetadata(
                    Handle,
                    out var identity,
                    out var attributes,
                    out _,
                    out reason))
                return false;
            if (identity != Identity)
            {
                reason = "The filesystem object identity changed after rename.";
                return false;
            }

            if (!HandleBoundFileOperations.TryGetFinalPath(
                    Handle,
                    out var finalPath,
                    out reason))
                return false;
            if (!Scope.Allows(finalPath))
            {
                reason = $"The renamed target escaped its sibling scope: {finalPath}";
                return false;
            }

            CurrentPath = finalPath;
            Attributes = attributes;
            reason = "";
            return true;
        }

        reason = "Could not allocate a collision-free opaque filename.";
        return false;
    }

    internal bool TryDelete(out string reason)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_markedForDeletion)
        {
            reason = "";
            return true;
        }

        if (!Revalidate(out reason)) return false;

        var disposition = new HandleBoundFileOperations.FileDispositionInfo
        {
            DeleteFile = 1,
        };
        if (!HandleBoundFileOperations.SetFileInformationByHandle(
                Handle,
                HandleBoundFileOperations.FileDispositionInfoClass,
                ref disposition,
                (uint)Marshal.SizeOf<HandleBoundFileOperations.FileDispositionInfo>()))
        {
            reason = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }

        _markedForDeletion = true;
        reason = "";
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        Handle.Dispose();
        _disposed = true;
    }
}

/// <summary>
/// Windows filesystem deletion primitives that operate on validated object
/// handles rather than re-resolving untrusted path strings at delete time.
/// </summary>
internal static class HandleBoundFileOperations
{
    internal const uint DeleteAccess = 0x00010000;
    internal const uint ReadAttributes = 0x00000080;
    private const uint GenericRead = 0x80000000;
    private const uint ReadControl = 0x00020000;
    private const uint WriteDac = 0x00040000;
    private const uint WriteOwner = 0x00080000;
    private const uint WriteAttributes = 0x00000100;
    private const uint GenericWrite = 0x40000000;

    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileAttributeReadOnly = 0x00000001;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint OwnerSecurityInformation = 0x00000001;
    private const uint DaclSecurityInformation = 0x00000004;
    private const int FileBasicInfoClass = 0;
    internal const int FileDispositionInfoClass = 4;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;

    internal static bool DeleteFile(string path, out string reason)
        => DeleteFile(path, "delete", out reason, idempotentMissing: true);

    internal static bool DeleteFile(
        string path,
        string operation,
        out string reason,
        bool idempotentMissing = true)
    {
        if (!SafetyGuard.IsPathSafeToDelete(path))
        {
            reason = "The path is protected or invalid.";
            return false;
        }

        FileOperationScope scope;
        try { scope = FileOperationScope.Exact(path); }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }

        if (!TryOpenValidated(
                path,
                expectedDirectory: false,
                scope,
                DeleteAccess | ReadAttributes | WriteAttributes,
                FileShare.Read | FileShare.Write,
                out var target,
                out reason,
                out var error))
            return idempotentMissing &&
                (error is ErrorFileNotFound or ErrorPathNotFound);

        var recordedPath = target!.CurrentPath;
        var size = target.SizeBytes;
        bool deleted;
        using (target)
            deleted = TryClearReadOnly(target, out reason) && target.TryDelete(out reason);

        if (deleted)
            Diagnostics.DeletionManifest.Record(
                recordedPath,
                "file",
                size,
                operation,
                outcome: "PermanentlyDeleted");
        return deleted;
    }

    /// <summary>
    /// Deletes one file only when the object at the path is still the one
    /// recorded earlier: same volume and file ID, size and last write time,
    /// checked on the handle that carries the delete. Anything else there is
    /// left alone and reported as replaced.
    /// </summary>
    internal static IdentityDeleteOutcome DeleteFileIfIdentityMatches(
        string path,
        FileObjectIdentity expected,
        long expectedSizeBytes,
        long expectedLastWriteUtcTicks,
        string operation,
        out string reason)
    {
        if (!SafetyGuard.IsPathSafeToDelete(path))
        {
            reason = "The path is protected or invalid.";
            return IdentityDeleteOutcome.Failed;
        }

        FileOperationScope scope;
        try { scope = FileOperationScope.Exact(path); }
        catch (Exception ex)
        {
            reason = ex.Message;
            return IdentityDeleteOutcome.Failed;
        }

        if (!TryOpenValidated(
                path,
                expectedDirectory: false,
                scope,
                DeleteAccess | ReadAttributes | WriteAttributes,
                FileShare.Read | FileShare.Write,
                out var target,
                out reason,
                out var error))
            return error is ErrorFileNotFound or ErrorPathNotFound
                ? IdentityDeleteOutcome.Missing
                : IdentityDeleteOutcome.Failed;

        var recordedPath = target!.CurrentPath;
        using (target)
        {
            if (target.Identity != expected ||
                target.SizeBytes != expectedSizeBytes ||
                !TryReadLastWriteTicks(target.Handle, out var lastWrite) ||
                lastWrite != expectedLastWriteUtcTicks)
            {
                reason = "A different file sits at this path now.";
                return IdentityDeleteOutcome.Replaced;
            }

            if (!TryClearReadOnly(target, out reason) || !target.TryDelete(out reason))
                return IdentityDeleteOutcome.Failed;
        }

        // The file goes when the handle closes, so the manifest line follows it.
        Diagnostics.DeletionManifest.Record(
            recordedPath,
            "file",
            expectedSizeBytes,
            operation,
            outcome: "PermanentlyDeleted");
        reason = "";
        return IdentityDeleteOutcome.Deleted;
    }

    /// <summary>The file's last write time in UTC ticks, read from an open handle.</summary>
    internal static bool TryReadLastWriteTicks(SafeFileHandle handle, out long utcTicks)
    {
        utcTicks = 0;
        if (!GetFileInformationByHandle(handle, out var info)) return false;
        var fileTime = ((long)info.LastWriteTime.HighDateTime << 32) | info.LastWriteTime.LowDateTime;
        utcTicks = DateTime.FromFileTimeUtc(fileTime).Ticks;
        return true;
    }

    internal static bool DeleteDirectoryTree(string path, out string reason)
        => DeleteDirectoryTree(path, "delete", out reason);

    internal static bool DeleteDirectoryTree(
        string path,
        string operation,
        out string reason)
        => DeleteDirectoryTree(path, secure: false, operation: operation, out reason);

    /// <summary>
    /// Deletes an app-owned or explicitly approved file without applying the
    /// global user-data blocklist. The handle still has to resolve within the
    /// caller-provided root and pass every no-follow identity check.
    /// </summary>
    internal static bool DeleteFileWithinScope(
        string path,
        string allowedRoot,
        out string reason)
    {
        FileOperationScope scope;
        try { scope = FileOperationScope.Tree(allowedRoot); }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }

        if (!TryOpenValidated(
                path,
                expectedDirectory: false,
                scope,
                DeleteAccess | ReadAttributes | WriteAttributes,
                FileShare.Read | FileShare.Write,
                out var target,
                out reason,
                out var error,
                requireGlobalSafety: false))
            return error is ErrorFileNotFound or ErrorPathNotFound;

        using (target)
            return target!.TryDelete(out reason);
    }

    /// <summary>
    /// Reads and hashes an app-owned file through the same no-follow handle.
    /// Delete sharing is withheld for the complete read so the path cannot be
    /// swapped after validation.
    /// </summary>
    internal static bool TryReadFileWithinScope(
        string path,
        string allowedRoot,
        long maximumBytes,
        out byte[] bytes,
        out string sha256,
        out string reason)
    {
        bytes = Array.Empty<byte>();
        sha256 = string.Empty;
        FileOperationScope scope;
        try { scope = FileOperationScope.Tree(allowedRoot); }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }

        if (!TryOpenValidated(
                path,
                expectedDirectory: false,
                scope,
                GenericRead | ReadAttributes,
                FileShare.Read,
                out var target,
                out reason,
                out _,
                requireGlobalSafety: false))
            return false;

        using (target)
        {
            if (target!.SizeBytes < 0 || target.SizeBytes > maximumBytes ||
                target.SizeBytes > int.MaxValue)
            {
                reason = $"The file exceeds the {maximumBytes} byte read limit.";
                return false;
            }

            try
            {
                bytes = new byte[checked((int)target.SizeBytes)];
                var offset = 0;
                while (offset < bytes.Length)
                {
                    var read = RandomAccess.Read(
                        target.Handle,
                        bytes.AsSpan(offset),
                        offset);
                    if (read == 0)
                        throw new EndOfStreamException(
                            "The file ended before its validated length.");
                    offset += read;
                }

                sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                reason = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                bytes = Array.Empty<byte>();
                sha256 = string.Empty;
                reason = $"Handle-bound file read failed: {ex.Message}";
                return false;
            }
        }
    }

    /// <summary>
    /// Applies owner/DACL security to the exact no-follow filesystem object.
    /// The held handle prevents path replacement between validation and the
    /// security change.
    /// </summary>
    internal static bool TrySetSecurityExact(
        string path,
        bool expectedDirectory,
        FileSystemSecurity security,
        out string reason)
    {
        FileOperationScope scope;
        try { scope = FileOperationScope.Exact(path); }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }

        if (!TryOpenValidated(
                path,
                expectedDirectory,
                scope,
                ReadAttributes | ReadControl | WriteDac | WriteOwner,
                FileShare.Read | FileShare.Write,
                out var target,
                out reason,
                out _,
                requireGlobalSafety: false))
            return false;

        using (target)
        {
            try
            {
                if (!SetKernelObjectSecurity(
                        target!.Handle,
                        OwnerSecurityInformation | DaclSecurityInformation,
                        security.GetSecurityDescriptorBinaryForm()))
                {
                    reason = new Win32Exception(
                        Marshal.GetLastWin32Error(),
                        "Could not set owner/DACL on the exact filesystem object.").Message;
                    return false;
                }

                reason = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                reason = $"Handle-bound security update failed: {ex.Message}";
                return false;
            }
        }
    }

    /// <summary>
    /// Recursively deletes an app-owned or explicitly approved tree while
    /// keeping every opened object inside the caller-provided root.
    /// </summary>
    internal static bool DeleteDirectoryTreeWithinScope(
        string path,
        string allowedRoot,
        out string reason)
    {
        FileOperationScope scope;
        try { scope = FileOperationScope.Tree(allowedRoot); }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }

        if (!TryOpenValidated(
                path,
                expectedDirectory: true,
                scope,
                DeleteAccess | ReadAttributes | WriteAttributes,
                FileShare.Read | FileShare.Write,
                out var root,
                out reason,
                out _,
                requireGlobalSafety: false))
            return false;

        using (root)
            return DeleteTree(
                root!,
                scope,
                secure: false,
                recordManifest: false,
                requireGlobalSafety: false,
                operation: "delete",
                out reason);
    }

    internal static bool SecureDeleteFile(string path, out string reason)
        => SecureDeleteFile(path, "secure-delete", out reason);

    internal static bool SecureDeleteFile(
        string path,
        string operation,
        out string reason)
    {
        if (!SafetyGuard.IsPathSafeToDelete(path))
        {
            reason = "The path is protected or invalid.";
            return false;
        }

        FileOperationScope scope;
        try { scope = FileOperationScope.Sibling(path); }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }

        if (!TryOpenValidated(
                path,
                expectedDirectory: false,
                scope,
                GenericWrite | DeleteAccess | ReadAttributes | WriteAttributes,
                FileShare.Read,
                out var target,
                out reason,
                out _))
            return false;

        var recordedPath = target!.CurrentPath;
        var size = target.SizeBytes;
        bool deleted;
        using (target)
        {
            if (!target.TryOverwriteWithRandomData(out reason))
                return false;

            if (!target.TryRenameToOpaqueSibling(out var renameReason))
                Diagnostics.Log.Warn(
                    $"Secure delete could not obscure the filename '{recordedPath}': {renameReason}");

            deleted = target.TryDelete(out reason);
        }

        if (deleted)
            Diagnostics.DeletionManifest.Record(
                recordedPath,
                "file",
                size,
                operation,
                outcome: "SecurelyDeleted");
        return deleted;
    }

    internal static bool SecureDeleteDirectoryTree(string path, out string reason)
        => SecureDeleteDirectoryTree(path, "secure-delete-recursive", out reason);

    internal static bool SecureDeleteDirectoryTree(
        string path,
        string operation,
        out string reason)
        => DeleteDirectoryTree(path, secure: true, operation: operation, out reason);

    private static bool DeleteDirectoryTree(
        string path,
        bool secure,
        string operation,
        out string reason)
    {
        if (!SafetyGuard.IsPathSafeToDelete(path))
        {
            reason = "The path is protected or invalid.";
            return false;
        }

        FileOperationScope scope;
        try { scope = FileOperationScope.Tree(path); }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }

        if (!TryOpenValidated(
                path,
                expectedDirectory: true,
                scope,
                DeleteAccess | ReadAttributes | WriteAttributes,
                FileShare.Read | FileShare.Write,
                out var root,
                out reason,
                out _))
            return false;

        var recordedPath = root!.CurrentPath;
        bool deleted;
        using (root)
            deleted = DeleteTree(
                root,
                scope,
                secure,
                recordManifest: true,
                requireGlobalSafety: true,
                operation: operation,
                out reason);

        if (deleted)
        {
                Diagnostics.DeletionManifest.Record(
                    recordedPath,
                    "directory",
                    0,
                    operation,
                    outcome: secure ? "SecurelyDeleted" : "PermanentlyDeleted");
        }
        return deleted;
    }

    private static bool DeleteTree(
        ValidatedFileTarget directory,
        FileOperationScope scope,
        bool secure,
        bool recordManifest,
        bool requireGlobalSafety,
        string operation,
        out string reason)
    {
        string[] entries;
        try
        {
            entries = Directory.GetFileSystemEntries(
                directory.CurrentPath,
                "*",
                SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex)
        {
            reason = $"Could not enumerate '{directory.CurrentPath}': {ex.Message}";
            return false;
        }

        foreach (var entry in entries)
        {
            var access = DeleteAccess | ReadAttributes | WriteAttributes;
            if (secure) access |= GenericWrite;

            if (!TryOpenValidated(
                    entry,
                    expectedDirectory: null,
                    scope,
                    access,
                    secure ? FileShare.Read : FileShare.Read | FileShare.Write,
                    out var child,
                    out reason,
                    out _,
                    requireGlobalSafety))
                return false;

            var recordedPath = child!.CurrentPath;
            var size = child.SizeBytes;
            bool deleted;
            using (child)
            {
                // A delete disposition on a read-only object fails with
                // access denied; secure delete clears it while overwriting.
                if ((child.IsDirectory || !secure) && !TryClearReadOnly(child, out reason))
                    return false;

                if (child.IsDirectory)
                {
                    deleted = DeleteTree(
                        child,
                        scope,
                        secure,
                        recordManifest,
                        requireGlobalSafety,
                        operation,
                        out reason);
                }
                else
                {
                    if (secure && !child.TryOverwriteWithRandomData(out reason))
                        return false;

                    if (secure && !child.TryRenameToOpaqueSibling(out var renameReason))
                    {
                        Diagnostics.Log.Warn(
                            $"Secure delete could not obscure the filename '{recordedPath}': {renameReason}");
                    }

                    deleted = child.TryDelete(out reason);
                }
            }

            if (!deleted) return false;
            if (recordManifest && !child.IsDirectory)
            {
                Diagnostics.DeletionManifest.Record(
                    recordedPath,
                    "file",
                    size,
                    operation,
                    outcome: secure ? "SecurelyDeleted" : "PermanentlyDeleted");
            }
        }

        return directory.TryDelete(out reason);
    }

    internal static bool TryOpenForDeletion(
        string path,
        bool expectedDirectory,
        FileOperationScope scope,
        out ValidatedFileTarget? target,
        out string reason)
        => TryOpenValidated(
            path,
            expectedDirectory,
            scope,
            DeleteAccess | ReadAttributes | WriteAttributes,
            FileShare.Read | FileShare.Write,
            out target,
            out reason,
            out _);

    internal static bool TryCaptureStablePathIdentity(
        string path,
        bool expectedDirectory,
        out string finalPath,
        out FileObjectIdentity identity,
        out long sizeBytes,
        out string reason)
    {
        finalPath = "";
        identity = default;
        sizeBytes = 0;

        if (!SafetyGuard.IsPathSafeToDelete(path))
        {
            reason = "The path is protected or invalid.";
            return false;
        }

        FileOperationScope scope;
        try { scope = FileOperationScope.Exact(path); }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }

        if (!TryOpenValidated(
                path,
                expectedDirectory,
                scope,
                ReadAttributes,
                FileShare.Read | FileShare.Write,
                out var first,
                out reason,
                out _))
            return false;

        using (first)
        {
            if (!first!.Revalidate(out reason)) return false;
            finalPath = first.CurrentPath;
            identity = first.Identity;
            sizeBytes = first.SizeBytes;
        }

        if (!TryOpenValidated(
                path,
                expectedDirectory,
                scope,
                ReadAttributes,
                FileShare.Read | FileShare.Write,
                out var second,
                out reason,
                out _))
            return false;

        using (second)
        {
            if (!second!.Revalidate(out reason) ||
                second.Identity != identity ||
                !second.CurrentPath.Equals(finalPath, StringComparison.OrdinalIgnoreCase))
            {
                reason = "The target drifted while preparing the path-based operation.";
                return false;
            }
        }

        reason = "";
        return true;
    }

    internal static bool TryOpenValidated(
        string path,
        bool? expectedDirectory,
        FileOperationScope scope,
        uint desiredAccess,
        FileShare share,
        out ValidatedFileTarget? target,
        out string reason,
        out int win32Error,
        bool requireGlobalSafety = true)
    {
        target = null;
        reason = "";
        win32Error = 0;

        string normalized;
        try { normalized = SafetyGuard.NormalizePath(path); }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }

        if (!scope.Allows(normalized) ||
            (requireGlobalSafety && !SafetyGuard.IsPathSafeToDelete(normalized)))
        {
            reason = "The requested path is outside the approved operation scope.";
            return false;
        }

        var handle = CreateFileW(
            normalized,
            desiredAccess,
            share,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            win32Error = Marshal.GetLastWin32Error();
            reason = new Win32Exception(win32Error).Message;
            handle.Dispose();
            return false;
        }

        if (!TryReadMetadata(
                handle,
                out var identity,
                out var attributes,
                out var sizeBytes,
                out reason))
        {
            handle.Dispose();
            return false;
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            reason = "Reparse points are not valid destructive-operation targets.";
            handle.Dispose();
            return false;
        }

        var isDirectory = (attributes & FileAttributes.Directory) != 0;
        if (expectedDirectory.HasValue && expectedDirectory.Value != isDirectory)
        {
            reason = expectedDirectory.Value
                ? "The target is not a directory."
                : "The target is not a file.";
            handle.Dispose();
            return false;
        }

        if (!TryGetFinalPath(handle, out var finalPath, out reason) ||
            !scope.Allows(finalPath) ||
            (requireGlobalSafety && !SafetyGuard.IsPathSafeToDelete(finalPath)))
        {
            if (string.IsNullOrEmpty(reason))
                reason = $"The final path escaped its approved scope: {finalPath}";
            handle.Dispose();
            return false;
        }

        target = new ValidatedFileTarget(
            handle,
            finalPath,
            identity,
            attributes,
            sizeBytes,
            scope,
            requireGlobalSafety);
        return true;
    }

    internal static bool TryReadMetadata(
        SafeFileHandle handle,
        out FileObjectIdentity identity,
        out FileAttributes attributes,
        out long sizeBytes,
        out string reason)
    {
        if (!GetFileInformationByHandle(handle, out var info))
        {
            identity = default;
            attributes = default;
            sizeBytes = 0;
            reason = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }

        identity = new FileObjectIdentity(
            info.VolumeSerialNumber,
            ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow);
        attributes = (FileAttributes)info.FileAttributes;
        sizeBytes = (long)(((ulong)info.FileSizeHigh << 32) | info.FileSizeLow);
        reason = "";
        return true;
    }

    internal static bool TryReadLinkCount(
        SafeFileHandle handle,
        out uint links,
        out string reason)
    {
        if (!GetFileInformationByHandle(handle, out var info))
        {
            links = 0;
            reason = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }

        links = info.NumberOfLinks;
        reason = "";
        return true;
    }

    /// <summary>
    /// Reads the volume serial and file ID of a file without following a
    /// reparse point. Two paths with the same identity are hard links to one
    /// file.
    /// </summary>
    internal static bool TryReadFileIdentity(string path, out FileObjectIdentity identity)
    {
        identity = default;
        try
        {
            using var handle = CreateFileW(
                path,
                ReadAttributes,
                FileShare.ReadWrite | FileShare.Delete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagOpenReparsePoint | FileFlagBackupSemantics,
                IntPtr.Zero);
            if (handle.IsInvalid) return false;
            return TryReadMetadata(handle, out identity, out _, out _, out _);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Reads a regular file's identity, size and last write time from one
    /// handle that needs no sharing from whoever holds the file open, so a
    /// locked file can still be described exactly.
    /// </summary>
    internal static bool TryReadFileFacts(
        string path,
        out FileObjectIdentity identity,
        out long sizeBytes,
        out long lastWriteUtcTicks)
    {
        identity = default;
        sizeBytes = 0;
        lastWriteUtcTicks = 0;
        try
        {
            using var handle = CreateFileW(
                path,
                ReadAttributes,
                FileShare.ReadWrite | FileShare.Delete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagOpenReparsePoint | FileFlagBackupSemantics,
                IntPtr.Zero);
            if (handle.IsInvalid) return false;
            return TryReadMetadata(handle, out identity, out var attributes, out sizeBytes, out _) &&
                   (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0 &&
                   TryReadLastWriteTicks(handle, out lastWriteUtcTicks);
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryGetFinalPath(
        SafeFileHandle handle,
        out string finalPath,
        out string reason)
    {
        var buffer = new StringBuilder(512);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length >= buffer.Capacity)
        {
            buffer = new StringBuilder(checked((int)length + 1));
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        }

        if (length == 0 || length >= buffer.Capacity)
        {
            finalPath = "";
            reason = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }

        try
        {
            var raw = buffer.ToString();
            if (raw.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                raw = @"\\" + raw[8..];
            else if (raw.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
                raw = raw[4..];

            finalPath = SafetyGuard.NormalizePath(raw);
            reason = "";
            return true;
        }
        catch (Exception ex)
        {
            finalPath = "";
            reason = ex.Message;
            return false;
        }
    }

    internal static bool TryClearReadOnly(ValidatedFileTarget target, out string reason)
    {
        if ((target.Attributes & FileAttributes.ReadOnly) == 0)
        {
            reason = "";
            return true;
        }

        if (!GetFileInformationByHandleEx(
                target.Handle,
                FileBasicInfoClass,
                out var basic,
                (uint)Marshal.SizeOf<FileBasicInfo>()))
        {
            reason = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }

        basic.FileAttributes &= ~FileAttributeReadOnly;
        if (basic.FileAttributes == 0) basic.FileAttributes = FileAttributeNormal;
        if (!SetFileInformationByHandle(
                target.Handle,
                FileBasicInfoClass,
                ref basic,
                (uint)Marshal.SizeOf<FileBasicInfo>()))
        {
            reason = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }

        reason = "";
        return true;
    }

    internal static bool TryRename(
        SafeFileHandle handle,
        string destination,
        out string reason,
        out int win32Error)
    {
        win32Error = 0;
        var nameBytes = Encoding.Unicode.GetBytes(destination);
        var rootOffset = IntPtr.Size == 8 ? 8 : 4;
        var lengthOffset = rootOffset + IntPtr.Size;
        var nameOffset = lengthOffset + sizeof(uint);
        var bufferSize = checked(nameOffset + nameBytes.Length);
        var buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            for (var offset = 0; offset < nameOffset; offset += sizeof(int))
                Marshal.WriteInt32(buffer, offset, 0);
            Marshal.WriteInt32(buffer, 0, 0);
            Marshal.WriteIntPtr(buffer, rootOffset, IntPtr.Zero);
            Marshal.WriteInt32(buffer, lengthOffset, nameBytes.Length);
            Marshal.Copy(nameBytes, 0, IntPtr.Add(buffer, nameOffset), nameBytes.Length);

            if (SetFileInformationByHandle(
                    handle,
                    FileRenameInfoClass,
                    buffer,
                    (uint)bufferSize))
            {
                reason = "";
                return true;
            }

            win32Error = Marshal.GetLastWin32Error();
            reason = new Win32Exception(win32Error).Message;
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileDispositionInfo
    {
        internal int DeleteFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        internal long CreationTime;
        internal long LastAccessTime;
        internal long LastWriteTime;
        internal long ChangeTime;
        internal uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        internal uint LowDateTime;
        internal uint HighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        internal uint FileAttributes;
        internal FileTime CreationTime;
        internal FileTime LastAccessTime;
        internal FileTime LastWriteTime;
        internal uint VolumeSerialNumber;
        internal uint FileSizeHigh;
        internal uint FileSizeLow;
        internal uint NumberOfLinks;
        internal uint FileIndexHigh;
        internal uint FileIndexLow;
    }

    private const int FileRenameInfoClass = 3;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        FileShare shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKernelObjectSecurity(
        SafeFileHandle handle,
        uint securityInformation,
        byte[] securityDescriptor);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle file,
        out ByHandleFileInformation fileInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle file,
        StringBuilder filePath,
        uint filePathLength,
        uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle file,
        int fileInformationClass,
        out FileBasicInfo fileInformation,
        uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle file,
        int fileInformationClass,
        ref FileBasicInfo fileInformation,
        uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool SetFileInformationByHandle(
        SafeFileHandle file,
        int fileInformationClass,
        ref FileDispositionInfo fileInformation,
        uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle file,
        int fileInformationClass,
        IntPtr fileInformation,
        uint bufferSize);
}
