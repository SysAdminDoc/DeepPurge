using DeepPurge.Core.Export;
using DeepPurge.Core.Models;
using DeepPurge.Core.Safety;
using Xunit;

namespace DeepPurge.Tests;

public sealed class LeftoverReportTests
{
    [Fact]
    public void The_report_names_each_outcome_and_failure_and_escapes_formula_cells()
    {
        var scan = new ScanResult
        {
            Program = new InstalledProgram { DisplayName = "=HYPERLINK(\"x\")", Publisher = "Contoso" },
            FileLeftovers =
            {
                new LeftoverItem { Path = @"C:\Apps\Tool\cache", Type = LeftoverType.Folder, IsSelected = true },
                new LeftoverItem { Path = @"C:\Apps\Tool\locked.dll", Type = LeftoverType.File, IsSelected = true },
                new LeftoverItem { Path = @"C:\Apps\Tool\+notes.txt", Type = LeftoverType.File, IsSelected = false, Details = "-2+3" },
            },
        };
        var results = new[]
        {
            new DeletionResult(@"C:\Apps\Tool\cache", DeletionOutcomeKind.Recycled),
            new DeletionResult(@"C:\Apps\Tool\locked.dll", DeletionOutcomeKind.Failed, Reason: "In use by another process"),
        };

        var report = LeftoverReport.Build(scan, results);

        Assert.Equal("Moved to the Recycle Bin", report.Leftovers[0].Outcome);
        Assert.Equal(("Failed", "In use by another process"), (report.Leftovers[1].Outcome, report.Leftovers[1].Reason));
        Assert.Equal("Kept", report.Leftovers[2].Outcome);

        var csv = LeftoverReport.ToCsv(report);
        Assert.Contains("\"'=HYPERLINK(\"\"x\"\")\"", csv);
        Assert.Contains("\"'-2+3\"", csv);
        Assert.Contains("In use by another process", csv);
    }
}
