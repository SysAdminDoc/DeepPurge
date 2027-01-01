using DeepPurge.Core.Models;
using DeepPurge.Core.Export;
using Xunit;

namespace DeepPurge.Tests;

/// <summary>
/// Exporter output compared with the approved files beside this class
/// (SnapshotTests.&lt;test&gt;.verified.txt, copied to the output folder).
/// When an export format changes on purpose, update the file in the same
/// commit.
/// </summary>
public class SnapshotTests
{
    [Fact]
    public void ProgramExporter_csv_format()
    {
        var programs = new List<InstalledProgram>
        {
            new() { DisplayName = "Test App", DisplayVersion = "1.0", Publisher = "Test Corp", InstallLocation = @"C:\Apps\Test" },
            new() { DisplayName = "Another App", DisplayVersion = "2.3.1", Publisher = "Another Inc", InstallLocation = @"D:\Programs\Another" },
        };
        AssertMatchesApproved(nameof(ProgramExporter_csv_format), ".csv", path => ProgramExporter.ExportToCsv(programs, path));
    }

    [Fact]
    public void ProgramExporter_json_format()
    {
        var programs = new List<InstalledProgram>
        {
            new() { DisplayName = "Test App", DisplayVersion = "1.0", Publisher = "Test Corp" },
        };
        AssertMatchesApproved(nameof(ProgramExporter_json_format), ".json", path => ProgramExporter.ExportToJson(programs, path));
    }

    private static void AssertMatchesApproved(string testName, string extension, Action<string> export)
    {
        var approvedPath = Path.Combine(AppContext.BaseDirectory, $"{nameof(SnapshotTests)}.{testName}.verified.txt");
        var tmpFile = Path.Combine(Path.GetTempPath(), $"DeepPurge-snapshot-{Guid.NewGuid():N}{extension}");
        try
        {
            export(tmpFile);
            Assert.Equal(Normalize(File.ReadAllText(approvedPath)), Normalize(File.ReadAllText(tmpFile)));
        }
        finally { try { File.Delete(tmpFile); } catch (IOException) { } }
    }

    private static string Normalize(string text)
        => text.TrimStart('\uFEFF').Replace("\r\n", "\n").TrimEnd('\n');
}
