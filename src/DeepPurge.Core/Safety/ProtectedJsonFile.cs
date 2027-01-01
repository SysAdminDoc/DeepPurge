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

    internal T? Read()
    {
        var file = Path.Combine(_root, _fileName);
        try
        {
            if (!File.Exists(file)) return null;
            if (_requireTrustedAcl &&
                (!ScheduledExecutableStore.TryValidateDirectory(_root, out var reason) ||
                 !ScheduledExecutableStore.TryReadTrustedSecurity(file, out _, out _, out reason)))
            {
                Log.Warn($"Ignoring {file}: it isn't administrator-owned. {reason}");
                return null;
            }
            if (!HandleBoundFileOperations.TryReadFileWithinScope(
                    file, _root, _maximumBytes, out var bytes, out _, out var readReason))
            {
                Log.Warn($"{file} could not be read: {readReason}");
                return null;
            }
            return JsonSerializer.Deserialize<T>(bytes);
        }
        catch (Exception ex)
        {
            Log.Warn($"{file} could not be read: {ex.Message}");
            return null;
        }
    }

    internal void Write(T value)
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
