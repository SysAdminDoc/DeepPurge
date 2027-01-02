using DeepPurge.Core.App;
using DeepPurge.Core.Safety;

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
    private readonly ProtectedJsonFile<List<CleanerApproval>> _store;
    private readonly bool _requireElevation;

    internal CleanerApprovals(string root, bool requireTrustedAcl)
    {
        _store = new ProtectedJsonFile<List<CleanerApproval>>(root, "approvals.json", requireTrustedAcl);
        _requireElevation = requireTrustedAcl;
    }

    public static CleanerApprovals Production =>
        new(DataPaths.CleanerApprovals, requireTrustedAcl: true);

    internal bool IsApproved(string filePath, string sha256)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(sha256)) return false;
        string full;
        try { full = Path.GetFullPath(filePath); }
        catch { return false; }
        return (_store.Read() ?? new()).Any(a =>
            a.Path.Equals(full, StringComparison.OrdinalIgnoreCase) &&
            a.Sha256.Equals(sha256, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Approves the definition as it is right now. Refuses an invalid one, and
    /// needs an elevated process outside tests.
    /// </summary>
    public string Approve(string filePath)
    {
        if (filePath.EndsWith(".signatures.json", StringComparison.OrdinalIgnoreCase))
            return ApproveSignatures(filePath);

        var report = CleanerDefinitionRunner.ValidateFile(filePath);
        if (!report.IsValid)
            throw new InvalidOperationException(
                $"{report.FileName} has validation errors, so it can't be approved: {report.IssuesDisplay}");
        if (_requireElevation && !UserIdentity.IsProcessElevated)
            throw new InvalidOperationException("Approving a cleaner for elevated runs needs an elevated DeepPurge.");

        var full = Path.GetFullPath(filePath);
        var approvals = _store.ReadForUpdate(() => new())
            .Where(a => !a.Path.Equals(full, StringComparison.OrdinalIgnoreCase))
            .Append(new CleanerApproval(full, report.ContentSha256, DateTime.UtcNow))
            .OrderBy(a => a.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        _store.Write(approvals);
        return report.ContentSha256;
    }

    /// <summary>
    /// Approves a leftover signature file (<c>*.signatures.json</c>) as it is
    /// right now, so its matches count as leftover evidence.
    /// </summary>
    private string ApproveSignatures(string filePath)
    {
        var bytes = File.ReadAllBytes(filePath);
        if (Data.LeftoverSignatureDb.Parse(bytes, out var reason) is null)
            throw new InvalidOperationException($"{Path.GetFileName(filePath)} can't be approved: {reason}.");
        if (_requireElevation && !UserIdentity.IsProcessElevated)
            throw new InvalidOperationException("Approving a signature file needs an elevated DeepPurge.");

        var full = Path.GetFullPath(filePath);
        var sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        var approvals = _store.ReadForUpdate(() => new())
            .Where(a => !a.Path.Equals(full, StringComparison.OrdinalIgnoreCase))
            .Append(new CleanerApproval(full, sha256, DateTime.UtcNow))
            .OrderBy(a => a.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        _store.Write(approvals);
        return sha256;
    }
}
