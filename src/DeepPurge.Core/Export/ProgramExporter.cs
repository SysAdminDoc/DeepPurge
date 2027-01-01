using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeepPurge.Core.Models;

namespace DeepPurge.Core.Export;

public enum ProgramExportFormat
{
    Html,
    Csv,
    Json,
    CycloneDx,
}

public static class ProgramExporter
{
    public static string ExportToCsv(IEnumerable<InstalledProgram> programs, string filePath)
    {
        var sb = new StringBuilder();
        sb.AppendLine("\"Name\",\"Version\",\"Publisher\",\"Install Date\",\"Size (KB)\",\"Install Location\",\"Uninstall String\",\"Source\",\"Capability\",\"Source Identity\",\"Action\",\"Action Executable\",\"Action Arguments\",\"Action Owner\",\"Action Publisher\",\"Action Risk\",\"Flags\"");

        foreach (var p in programs)
        {
            sb.AppendLine($"\"{Esc(p.DisplayName)}\",\"{Esc(p.DisplayVersion)}\",\"{Esc(p.Publisher)}\",\"{p.InstallDateDisplay}\",\"{p.EstimatedSizeKB}\",\"{Esc(p.InstallLocation)}\",\"{Esc(p.UninstallString)}\",\"{p.SourceDisplay}\",\"{p.CapabilityDisplay}\",\"{Esc(p.RemovalSourceIdentity)}\",\"{Esc(p.RemovalStatus)}\",\"{Esc(p.UninstallerExecutablePath)}\",\"{Esc(p.UninstallerArguments)}\",\"{Esc(p.UninstallerOwner)}\",\"{Esc(p.UninstallerPublisher)}\",\"{Esc(p.UninstallerRisk)}\",\"{Esc(p.FlagsDisplay)}\"");
        }

        File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
        return filePath;
    }

    public static string ExportToHtml(IEnumerable<InstalledProgram> programs, string filePath)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html><html><head><meta charset='utf-8'>");
        sb.AppendLine("<title>Installed Programs - DeepPurge Export</title>");
        sb.AppendLine("<style>");
        sb.AppendLine("*{margin:0;padding:0;box-sizing:border-box}");
        sb.AppendLine("body{font-family:'Segoe UI',sans-serif;background:#1e1e2e;color:#cdd6f4;padding:32px}");
        sb.AppendLine("h1{color:#89b4fa;margin-bottom:8px;font-size:24px}");
        sb.AppendLine(".meta{color:#7f849c;margin-bottom:24px;font-size:13px}");
        sb.AppendLine("table{width:100%;border-collapse:collapse;background:#181825;border-radius:8px;overflow:hidden}");
        sb.AppendLine("th{background:#313244;color:#a6adc8;padding:12px 16px;text-align:left;font-size:11px;text-transform:uppercase;letter-spacing:.5px}");
        sb.AppendLine("td{padding:10px 16px;border-bottom:1px solid #313244;font-size:13px}");
        sb.AppendLine("tr:hover td{background:#313244}");
        sb.AppendLine(".size{text-align:right;white-space:nowrap}");
        sb.AppendLine("</style></head><body>");
        sb.AppendLine("<h1>Installed Programs</h1>");
        sb.AppendLine($"<p class='meta'>Exported by DeepPurge on {DateTime.Now:yyyy-MM-dd HH:mm} | {programs.Count()} programs</p>");
        sb.AppendLine("<table><thead><tr><th>Program</th><th>Version</th><th>Publisher</th><th>Installed</th><th class='size'>Size</th><th>Source</th><th>Capability</th><th>Action</th><th>Action executable</th><th>Risk</th><th>Flags</th></tr></thead><tbody>");

        foreach (var p in programs.OrderBy(p => p.DisplayName))
        {
            sb.AppendLine($"<tr><td>{H(p.DisplayName)}</td><td>{H(p.DisplayVersion)}</td><td>{H(p.Publisher)}</td><td>{p.InstallDateDisplay}</td><td class='size'>{p.EstimatedSizeDisplay}</td><td>{p.SourceDisplay}</td><td>{H(p.CapabilityDisplay)}</td><td>{H(p.RemovalStatus)}</td><td>{H(p.UninstallerExecutablePath)}</td><td>{H(p.UninstallerRisk)}</td><td>{H(p.FlagsDisplay)}</td></tr>");
        }

        sb.AppendLine("</tbody></table></body></html>");
        File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
        return filePath;
    }

    public static string ExportToJson(IEnumerable<InstalledProgram> programs, string filePath)
    {
        var data = programs.Select(p => new
        {
            p.DisplayName, p.DisplayVersion, p.Publisher,
            InstallDate = p.InstallDateDisplay,
            SizeKB = p.EstimatedSizeKB,
            Size = p.EstimatedSizeDisplay,
            p.InstallLocation, p.UninstallString,
            Source = p.SourceDisplay,
            Capability = p.CapabilityDisplay,
            p.RemovalSourceIdentity,
            Action = p.RemovalStatus,
            p.UninstallerExecutablePath,
            p.UninstallerArguments,
            p.UninstallerOwner,
            p.UninstallerPublisher,
            p.UninstallerRisk,
            Trust = p.ActionTrustDisplay,
            Flags = p.FlagsDisplay,
            p.IsSuspectedBundleware,
            p.OemBloatScore,
            p.OemBloatReason,
        });

        var json = System.Text.Json.JsonSerializer.Serialize(data,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(filePath, json, Encoding.UTF8);
        return filePath;
    }

    /// <summary>
    /// The format a file name asks for: <c>.cdx.json</c> or <c>bom.json</c>
    /// is CycloneDX (the names the CycloneDX spec recommends), then .csv,
    /// .json, and HTML for anything else.
    /// </summary>
    public static ProgramExportFormat FormatFromPath(string filePath)
    {
        var name = Path.GetFileName(filePath);
        if (name.EndsWith(".cdx.json", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("bom.json", StringComparison.OrdinalIgnoreCase))
            return ProgramExportFormat.CycloneDx;
        return Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".csv" => ProgramExportFormat.Csv,
            ".json" => ProgramExportFormat.Json,
            _ => ProgramExportFormat.Html,
        };
    }

    public static string Export(IEnumerable<InstalledProgram> programs, string filePath, ProgramExportFormat format)
        => format switch
        {
            ProgramExportFormat.Csv => ExportToCsv(programs, filePath),
            ProgramExportFormat.Json => ExportToJson(programs, filePath),
            ProgramExportFormat.CycloneDx => ExportToCycloneDx(programs, filePath),
            _ => ExportToHtml(programs, filePath),
        };

    public static string ExportToCycloneDx(IEnumerable<InstalledProgram> programs, string filePath)
    {
        File.WriteAllText(
            filePath,
            BuildCycloneDx(programs, DateTimeOffset.UtcNow, Guid.NewGuid()),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return filePath;
    }

    /// <summary>
    /// A CycloneDX 1.6 JSON inventory with one application component per
    /// program. None of the package managers DeepPurge reads (winget, Scoop,
    /// Chocolatey) has a registered purl type, so their identity goes in
    /// <c>deeppurge:</c> properties instead of a made-up purl. Paths and
    /// uninstall commands stay out, since inventories get shared.
    /// </summary>
    public static string BuildCycloneDx(
        IEnumerable<InstalledProgram> programs,
        DateTimeOffset timestamp,
        Guid serialNumber)
    {
        var components = new JsonArray();
        var index = 0;
        foreach (var p in programs
                     .Where(p => !string.IsNullOrWhiteSpace(p.DisplayName))
                     .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            var component = new JsonObject
            {
                ["type"] = "application",
                ["bom-ref"] = $"program-{++index}",
                ["name"] = p.DisplayName.Trim(),
            };
            if (!string.IsNullOrWhiteSpace(p.DisplayVersion))
                component["version"] = Truncate(p.DisplayVersion.Trim(), 1024);
            if (!string.IsNullOrWhiteSpace(p.Publisher))
                component["publisher"] = p.Publisher.Trim();

            var properties = new JsonArray();
            AddProperty(properties, "deeppurge:packageManager", p.PackageManager);
            AddProperty(properties, "deeppurge:packageId", p.PackageId);
            AddProperty(properties, "deeppurge:upgradeAvailable", p.UpgradeAvailable);
            AddProperty(properties, "deeppurge:scope", p.Source switch
            {
                RegistrySource.HKLM_Uninstall => "machine",
                RegistrySource.HKLM_WOW64_Uninstall => "machine-32-bit",
                RegistrySource.HKCU_Uninstall => "user",
                RegistrySource.Portable => "portable",
                _ => "",
            });
            AddProperty(properties, "deeppurge:installDate", p.InstallDateDisplay);
            if (properties.Count > 0) component["properties"] = properties;
            components.Add(component);
        }

        var bom = new JsonObject
        {
            ["bomFormat"] = "CycloneDX",
            ["specVersion"] = "1.6",
            ["serialNumber"] = $"urn:uuid:{serialNumber:D}",
            ["version"] = 1,
            ["metadata"] = new JsonObject
            {
                ["timestamp"] = timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                ["tools"] = new JsonObject
                {
                    ["components"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "application",
                            ["name"] = "DeepPurge",
                            ["version"] = typeof(ProgramExporter).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
                        },
                    },
                },
            },
            ["components"] = components,
        };
        return bom.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static void AddProperty(JsonArray properties, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            properties.Add(new JsonObject { ["name"] = name, ["value"] = value.Trim() });
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    private static string Esc(string s) => CsvCell.Escape(s);
    private static string H(string s) => System.Net.WebUtility.HtmlEncode(s);
}
