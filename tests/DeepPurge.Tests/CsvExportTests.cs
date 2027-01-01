using DeepPurge.Core.Export;
using DeepPurge.Core.Models;
using Xunit;

namespace DeepPurge.Tests;

public class CsvExportTests
{
    [Theory]
    [InlineData("=HYPERLINK(\"http://x\",\"y\")", "'=HYPERLINK(\"\"http://x\"\",\"\"y\"\")")]
    [InlineData("+1+1", "'+1+1")]
    [InlineData("-2+3", "'-2+3")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("\tcmd", "'\tcmd")]
    [InlineData("\rcmd", "'\rcmd")]
    [InlineData("Contoso Widget 2.0", "Contoso Widget 2.0")]
    [InlineData("a=b", "a=b")]
    [InlineData("say \"hi\"", "say \"\"hi\"\"")]
    [InlineData("", "")]
    public void Formula_leads_get_an_apostrophe_and_plain_values_stay(string value, string expected)
    {
        Assert.Equal(expected, CsvCell.Escape(value));
    }

    [Fact]
    public void A_program_named_like_a_formula_exports_as_text()
    {
        var path = Path.Combine(Path.GetTempPath(), $"DeepPurgeCsv-{Guid.NewGuid():N}.csv");
        try
        {
            ProgramExporter.ExportToCsv(new[]
            {
                new InstalledProgram { DisplayName = "=cmd|' /C calc'!A0", Publisher = "@Contoso", DisplayVersion = "1.0" },
            }, path);

            var row = File.ReadAllLines(path)[1];
            Assert.StartsWith("\"'=cmd|' /C calc'!A0\",\"1.0\",\"'@Contoso\"", row);
        }
        finally { File.Delete(path); }
    }
}
