using DeepPurge.Core.App;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.Cleaning;

public enum Winapp2Integrity
{
    Missing,
    Verified,
    ModifiedLocally,
    Unrecorded,
}

internal sealed record Winapp2TrustRecord(string Path, string Sha256, string CommitSha, DateTime RecordedUtc);

/// <summary>
/// The SHA-256 of each winapp2.ini an elevated DeepPurge downloaded, kept in
/// an administrator-owned file beside the cleaner approvals. The per-user
/// metadata next to winapp2.ini is only informational, since the desktop user
/// can rewrite it; this record is what an elevated run checks before it
/// trusts the file.
/// </summary>
public sealed class Winapp2TrustStore
{
    private readonly ProtectedJsonFile<List<Winapp2TrustRecord>> _store;
    private readonly bool _requireElevation;

    internal Winapp2TrustStore(string root, bool requireTrustedAcl)
    {
        _store = new ProtectedJsonFile<List<Winapp2TrustRecord>>(root, "winapp2.json", requireTrustedAcl);
        _requireElevation = requireTrustedAcl;
    }

    public static Winapp2TrustStore Production =>
        new(DataPaths.CleanerApprovals, requireTrustedAcl: true);

    internal Winapp2Integrity Check(string filePath, string? sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256)) return Winapp2Integrity.Missing;
        var record = Find(filePath);
        if (record is null) return Winapp2Integrity.Unrecorded;
        return record.Sha256.Equals(sha256, StringComparison.OrdinalIgnoreCase)
            ? Winapp2Integrity.Verified
            : Winapp2Integrity.ModifiedLocally;
    }

    internal bool TryRecord(string filePath, string sha256, string commitSha, out string reason)
    {
        if (_requireElevation && !UserIdentity.IsProcessElevated)
        {
            reason = "this DeepPurge isn't elevated";
            return false;
        }
        try
        {
            var full = Path.GetFullPath(filePath);
            var records = _store.ReadForUpdate(() => new())
                .Where(r => !r.Path.Equals(full, StringComparison.OrdinalIgnoreCase))
                .Append(new Winapp2TrustRecord(full, sha256, commitSha, DateTime.UtcNow))
                .OrderBy(r => r.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            _store.Write(records);
            reason = "";
            return true;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
    }

    private Winapp2TrustRecord? Find(string filePath)
    {
        string full;
        try { full = Path.GetFullPath(filePath); }
        catch { return null; }
        return (_store.Read() ?? new())
            .FirstOrDefault(r => r.Path.Equals(full, StringComparison.OrdinalIgnoreCase));
    }
}
