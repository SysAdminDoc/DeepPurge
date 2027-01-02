using System.Text;
using System.Text.Json;
using DeepPurge.Core.Models;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.Export;

/// <summary>One leftover from a scan and what happened to it.</summary>
public sealed record LeftoverReportRow(
    string Kind,
    string Path,
    string Confidence,
    bool Selected,
    string Outcome,
    string Reason,
    long SizeBytes,
    string Details);

/// <summary>A saved record of one program's leftovers: what was found, deleted, kept and why.</summary>
public sealed record LeftoverReportDocument(
    string Program,
    string Publisher,
    string Version,
    DateTime ScannedUtc,
    DateTime SavedUtc,
    string Mode,
    IReadOnlyList<LeftoverReportRow> Leftovers);

/// <summary>
/// Builds and saves the leftover report for one uninstall, failures
/// included. Build it before the deleted rows leave the scan result, since
/// the rows that were removed are the ones the report has to name.
/// </summary>
public static class LeftoverReport
{
    public static LeftoverReportDocument Build(ScanResult scan, IEnumerable<DeletionResult>? results = null)
    {
        var byPath = new Dictionary<string, DeletionResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var result in results ?? Enumerable.Empty<DeletionResult>())
            byPath[result.Path] = result;

        var rows = scan.RegistryLeftovers.Concat(scan.FileLeftovers)
            .Select(item => Row(item, byPath.GetValueOrDefault(item.Path)))
            .ToList();
        return new LeftoverReportDocument(
            scan.Program.DisplayName,
            scan.Program.Publisher,
            scan.Program.DisplayVersion,
            scan.ScanTime.ToUniversalTime(),
            DateTime.UtcNow,
            scan.Mode.ToString(),
            rows);
    }

    private static LeftoverReportRow Row(LeftoverItem item, DeletionResult? result)
    {
        var (outcome, reason) = result is not null
            ? (Describe(result.Outcome), result.Reason ?? string.Empty)
            : item.IsSelected
                ? ("Not deleted", "No delete was run for it")
                : ("Kept", item.IsReviewOnly ? item.OwnershipDisplay : "Not selected");
        return new LeftoverReportRow(
            item.Type.ToString(),
            item.Path,
            item.Confidence.ToString(),
            item.IsSelected,
            outcome,
            reason,
            item.SizeBytes,
            item.Details);
    }

    private static string Describe(DeletionOutcomeKind outcome) => outcome switch
    {
        DeletionOutcomeKind.Preview => "Would delete (preview)",
        DeletionOutcomeKind.Recycled => "Moved to the Recycle Bin",
        DeletionOutcomeKind.PermanentlyDeleted => "Deleted",
        DeletionOutcomeKind.SecurelyDeleted => "Securely deleted",
        DeletionOutcomeKind.MovedToBackup => "Deleted, with a backup",
        DeletionOutcomeKind.Queued => "Queued",
        DeletionOutcomeKind.Skipped => "Skipped",
        DeletionOutcomeKind.Cancelled => "Cancelled",
        _ => "Failed",
    };

    /// <summary>Writes the report as CSV when the path ends in .csv, otherwise as JSON.</summary>
    public static void Save(LeftoverReportDocument report, string path)
    {
        if (path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            File.WriteAllText(path, ToCsv(report), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        else
            File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    }

    internal static string ToCsv(LeftoverReportDocument report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Program,Kind,Path,Confidence,Selected,Outcome,Reason,SizeBytes,Details");
        foreach (var row in report.Leftovers)
        {
            sb.AppendLine(string.Join(",",
                Cell(report.Program), Cell(row.Kind), Cell(row.Path), Cell(row.Confidence),
                Cell(row.Selected ? "Yes" : "No"), Cell(row.Outcome), Cell(row.Reason),
                Cell(row.SizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)), Cell(row.Details)));
        }
        return sb.ToString();
    }

    private static string Cell(string value) => $"\"{CsvCell.Escape(value)}\"";
}
