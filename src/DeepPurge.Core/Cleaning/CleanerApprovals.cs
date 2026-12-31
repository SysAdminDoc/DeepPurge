using System.Text.Json;
using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Safety;
using DeepPurge.Core.Schedule;

namespace DeepPurge.Core.Cleaning;

internal sealed record CleanerApproval(string Path, string Sha256, DateTime ApprovedUtc);

/// <summary>
/// Local cleaner definitions an administrator approved to run elevated, each
/// bound to its full path and exact SHA-256. The list counts only when it and
/// its folder are administrator-owned and nobody else can change them, so a
/// list written anywhere else (the per-user Cleaners folder included) is
/// ignored, and any edit to an approved file needs approving again.
/// </summary>
public sealed class CleanerApprovals
{
    private const string FileName = "approvals.json";
    private const long MaximumBytes = 1024 * 1024;

    private readonly string _root;
    private readonly bool _requireTrustedAcl;

    internal CleanerApprovals(string root, bool requireTrustedAcl)
    {
        _root = Path.GetFullPath(root);
        _requireTrustedAcl = requireTrustedAcl;
    }

    public static CleanerApprovals Production =>
        new(DataPaths.CleanerApprovals, requireTrustedAcl: true);

    internal bool IsApproved(string filePath, string sha256)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(sha256)) return false;
        string full;
        try { full = Path.GetFullPath(filePath); }
        catch { return false; }
        return Read().Any(a =>
            a.Path.Equals(full, StringComparison.OrdinalIgnoreCase) &&
            a.Sha256.Equals(sha256, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Approves the definition as it is right now. Refuses an invalid one, and
    /// needs an elevated process outside tests.
    /// </summary>
    public string Approve(string filePath)
    {
        var report = CleanerDefinitionRunner.ValidateFile(filePath);
        if (!report.IsValid)
            throw new InvalidOperationException(
                $"{report.FileName} has validation errors, so it can't be approved: {report.IssuesDisplay}");
        if (_requireTrustedAcl && !UserIdentity.IsProcessElevated)
            throw new InvalidOperationException("Approving a cleaner for elevated runs needs an elevated DeepPurge.");

        var full = Path.GetFullPath(filePath);
        var approvals = Read()
            .Where(a => !a.Path.Equals(full, StringComparison.OrdinalIgnoreCase))
            .Append(new CleanerApproval(full, report.ContentSha256, DateTime.UtcNow))
            .OrderBy(a => a.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (_requireTrustedAcl)
        {
            var parent = Path.GetDirectoryName(_root)
                ?? throw new InvalidOperationException("Approval folder has no parent.");
            ScheduledExecutableStore.ProtectDirectory(parent);
            ScheduledExecutableStore.ProtectDirectory(_root);
        }
        else
        {
            Directory.CreateDirectory(_root);
        }

        var target = Path.Combine(_root, FileName);
        var staging = Path.Combine(_root, $"{FileName}.{Guid.NewGuid():N}.tmp");
        File.WriteAllBytes(staging, JsonSerializer.SerializeToUtf8Bytes(approvals));
        if (_requireTrustedAcl && !ScheduledExecutableStore.ProtectFile(staging, out var reason))
        {
            HandleBoundFileOperations.DeleteFileWithinScope(staging, _root, out _);
            throw new InvalidOperationException(reason);
        }
        File.Move(staging, target, overwrite: true);
        return report.ContentSha256;
    }

    private List<CleanerApproval> Read()
    {
        var file = Path.Combine(_root, FileName);
        try
        {
            if (!File.Exists(file)) return new();
            if (_requireTrustedAcl &&
                (!ScheduledExecutableStore.TryValidateDirectory(_root, out var reason) ||
                 !ScheduledExecutableStore.TryReadTrustedSecurity(file, out _, out _, out reason)))
            {
                Log.Warn($"Ignoring cleaner approvals that aren't administrator-owned: {reason}");
                return new();
            }
            if (!HandleBoundFileOperations.TryReadFileWithinScope(
                    file, _root, MaximumBytes, out var bytes, out _, out var readReason))
            {
                Log.Warn($"Cleaner approvals could not be read: {readReason}");
                return new();
            }
            return JsonSerializer.Deserialize<List<CleanerApproval>>(bytes) ?? new();
        }
        catch (Exception ex)
        {
            Log.Warn($"Cleaner approvals could not be read: {ex.Message}");
            return new();
        }
    }
}
