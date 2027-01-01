using System.Text.Json;
using DeepPurge.Core.Export;
using DeepPurge.Core.Models;
using NJsonSchema;
using Xunit;

namespace DeepPurge.Tests;

public sealed class CycloneDxExportTests
{
    private static readonly string SchemaPath = Path.Combine(
        AppContext.BaseDirectory, "Schemas", "CycloneDX", "bom-1.6.schema.json");

    [Fact]
    public async Task The_inventory_validates_against_the_CycloneDX_1_6_schema()
    {
        var programs = new[]
        {
            new InstalledProgram
            {
                DisplayName = "Contoso Editor",
                DisplayVersion = "2.4.1",
                Publisher = "Contoso Ltd.",
                InstallDate = "20261130",
                Source = RegistrySource.HKLM_Uninstall,
                PackageManager = "winget",
                PackageId = "Contoso.Editor",
                InstallLocation = @"C:\Program Files\Contoso Editor",
            },
            new InstalledProgram { DisplayName = "Fabrikam Tool", Source = RegistrySource.HKCU_Uninstall },
            new InstalledProgram { DisplayName = "  " },
        };

        var json = ProgramExporter.BuildCycloneDx(
            programs,
            new DateTimeOffset(2026, 12, 31, 17, 0, 0, TimeSpan.Zero),
            Guid.Parse("6f1c2d3e-4b5a-4c6d-8e7f-90a1b2c3d4e5"));

        var schema = await JsonSchema.FromFileAsync(SchemaPath, TestContext.Current.CancellationToken);
        var errors = schema.Validate(json);
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors.Select(e => $"{e.Path}: {e.Kind}")));

        using var doc = JsonDocument.Parse(json);
        var components = doc.RootElement.GetProperty("components");
        Assert.Equal(2, components.GetArrayLength());
        var editor = components[0];
        Assert.Equal("Contoso Editor", editor.GetProperty("name").GetString());
        Assert.Equal("2.4.1", editor.GetProperty("version").GetString());
        Assert.Equal("Contoso Ltd.", editor.GetProperty("publisher").GetString());
        Assert.Contains(
            editor.GetProperty("properties").EnumerateArray(),
            p => p.GetProperty("name").GetString() == "deeppurge:packageId" &&
                 p.GetProperty("value").GetString() == "Contoso.Editor");
        Assert.DoesNotContain("Program Files", json);

        // The validator has to reject a component without a name, or the check above proves nothing.
        var broken = json.Replace("\"name\": \"Fabrikam Tool\",", "", StringComparison.Ordinal);
        Assert.NotEqual(json, broken);
        Assert.NotEmpty(schema.Validate(broken));
    }

    [Theory]
    [InlineData("inventory.cdx.json", ProgramExportFormat.CycloneDx)]
    [InlineData("bom.json", ProgramExportFormat.CycloneDx)]
    [InlineData("programs.json", ProgramExportFormat.Json)]
    [InlineData("programs.csv", ProgramExportFormat.Csv)]
    [InlineData("programs.html", ProgramExportFormat.Html)]
    public void The_file_name_picks_the_format(string fileName, ProgramExportFormat expected)
        => Assert.Equal(expected, ProgramExporter.FormatFromPath(Path.Combine(Path.GetTempPath(), fileName)));
}
