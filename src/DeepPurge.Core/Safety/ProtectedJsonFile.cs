using System.Text.Json;
using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Schedule;

namespace DeepPurge.Core.Safety;

/// <summary>
/// A small JSON record kept in an administrator-owned folder under
/// ProgramData. Reads count only when the folder and file are owned by
/// Administrators or SYSTEM and nobody else can change them, so a copy the
/// desktop user wrote is ignored. Writes need an elevated process.
/// </summary>
internal sealed class ProtectedJsonFile<T> where T : class
{
    private const long DefaultMaximumBytes = 1024 * 1024;

    private readonly string _root;
    private readonly string _fileName;
    private readonly bool _requireTrustedAcl;
    private readonly long _maximumBytes;

    internal ProtectedJsonFile(string root, string fileName, bool requireTrustedAcl, long maximumBytes = DefaultMaximumBytes)
    {
        _root = Path.GetFullPath(root);
        _fileName = fileName;
        _requireTrustedAcl = requireTrustedAcl;
        _maximumBytes = maximumBytes;
    }

    internal string Root => _root;
    internal string FilePath => Path.Combine(_root, _fileName);

    internal T? Read() => TryRead(out var value) == StoreReadStatus.Ok ? value : null;

    /// <summary>
    /// Reads the record and says why when there's none, so a caller can tell
    /// a file that was never written from one it must not overwrite blindly.
    /// </summary>
    internal StoreReadStatus TryRead(out T? value)
    {
        value = null;
        var file = FilePath;
        try
        {
            if (!File.Exists(file)) return StoreReadStatus.Missing;
            if (_requireTrustedAcl &&
                (!ScheduledExecutableStore.TryValidateDirectory(_root, out var reason) ||
                 !ScheduledExecutableStore.TryReadTrustedSecurity(file, out _, out _, out reason)))
            {
                Log.Warn($"Ignoring {file}: it isn't administrator-owned. {reason}");
                return StoreReadStatus.Untrusted;
            }
            if (!HandleBoundFileOperations.TryReadFileWithinScope(
                    file, _root, _maximumBytes, out var bytes, out _, out var readReason))
            {
                Log.Warn($"{file} could not be read: {readReason}");
                return StoreReadStatus.Unreadable;
            }
            value = JsonSerializer.Deserialize<T>(bytes);
            return value is null ? StoreReadStatus.Unreadable : StoreReadStatus.Ok;
        }
        catch (Exception ex)
        {
            Log.Warn($"{file} could not be read: {ex.Message}");
            return StoreReadStatus.Unreadable;
        }
    }

    /// <summary>
    /// The current record for a read-modify-write, or <paramref name="empty"/>
    /// when there's none yet. A file that can't be read (corrupt, too large,
    /// locked) is moved aside first, so the write that follows doesn't
    /// silently destroy it. One that isn't administrator-owned is replaced.
    /// </summary>
    internal T ReadForUpdate(Func<T> empty)
    {
        var status = TryRead(out var value);
        if (status == StoreReadStatus.Unreadable) SetAsideUnreadable();
        return status == StoreReadStatus.Ok ? value! : empty();
    }

    /// <summary>Creates the store folder with its administrator-only ACL.</summary>
    internal void EnsureRoot()
    {
        if (_requireTrustedAcl)
        {
            if (!UserIdentity.IsProcessElevated)
                throw new InvalidOperationException($"Writing {_fileName} needs an elevated DeepPurge.");
            var parent = Path.GetDirectoryName(_root)
                ?? throw new InvalidOperationException($"{_root} has no parent folder.");
            ScheduledExecutableStore.ProtectDirectory(parent);
            ScheduledExecutableStore.ProtectDirectory(_root);
        }
        else
        {
            Directory.CreateDirectory(_root);
        }
    }

    /// <summary>
    /// Moves a file that can't be read out of the way, keeping one copy, so
    /// the next write starts fresh without destroying what was there.
    /// </summary>
    internal void SetAsideUnreadable()
    {
        var file = FilePath;
        try
        {
            if (File.Exists(file))
                File.Move(file, Path.Combine(_root, Path.GetFileNameWithoutExtension(_fileName) + ".unreadable.json"), overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Warn($"Couldn't move the unreadable {file} aside: {ex.Message}");
        }
    }

    internal void Write(T value)
    {
        EnsureRoot();

        var target = Path.Combine(_root, _fileName);
        var staging = Path.Combine(_root, $"{_fileName}.{Guid.NewGuid():N}.tmp");
        File.WriteAllBytes(staging, JsonSerializer.SerializeToUtf8Bytes(value));
        if (_requireTrustedAcl && !ScheduledExecutableStore.ProtectFile(staging, out var reason))
        {
            HandleBoundFileOperations.DeleteFileWithinScope(staging, _root, out _);
            throw new InvalidOperationException(reason);
        }
        File.Move(staging, target, overwrite: true);
    }
}

internal enum StoreReadStatus
{
    Ok,
    /// <summary>No file yet; starting empty is safe.</summary>
    Missing,
    /// <summary>The file or folder isn't administrator-owned, so its content is ignored.</summary>
    Untrusted,
    /// <summary>Corrupt, too large, or locked; never overwrite it without moving it aside first.</summary>
    Unreadable,
}
