using System.Xml;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Execution;

namespace DeepPurge.Core.Drivers;

/// <summary>A device Windows reports as using a driver package.</summary>
public sealed record DriverDevice(string InstanceId, string Description, string Status)
{
    /// <summary>pnputil says "Disconnected" for a device that isn't plugged in or present.</summary>
    public bool IsPresent => !Status.Equals("Disconnected", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A boot- or system-start service and the binary it loads.</summary>
public sealed record DriverServiceInfo(string Name, int Start, string ImagePath);

public class DriverPackage
{
    public string PublishedName { get; set; } = "";
    /// <summary>The FileRepository folder name, such as nvlt.inf_amd64_0123456789abcdef.</summary>
    public string DriverPackageId { get; set; } = "";
    public List<DriverDevice> Devices { get; } = new();
    public string OriginalName  { get; set; } = "";
    public string ProviderName  { get; set; } = "";
    public string ClassName     { get; set; } = "";
    public string ClassGuid     { get; set; } = "";
    public string DriverVersion { get; set; } = "";
    public DateTime? DriverDate { get; set; }
    public Version? ParsedVersion { get; set; }
    public string SignerName    { get; set; } = "";
    public long   SizeBytes     { get; set; }
    public bool   IsOldVersion  { get; set; }

    /// <summary>System/firmware packages and malformed records stay pinned.</summary>
    public bool IsProtected { get; set; }

    /// <summary>Reserved for operator/configuration exclusions.</summary>
    public bool IsExcluded { get; set; }

    public string SafetyReason { get; set; } = "";
    public string? LastOperationId { get; set; }
    public string? BackupDirectory { get; set; }
    public string? PackageSha256 { get; set; }
    public DriverMutationOutcome? LastMutationOutcome { get; set; }

    public bool MutationSupported =>
        RegexValidPublishedName(PublishedName) && !IsProtected && !IsExcluded;

    public string SafetyStatus => IsProtected
        ? "PROTECTED"
        : IsExcluded
            ? "EXCLUDED"
            : MutationSupported
                ? "ELIGIBLE"
                : "UNAVAILABLE";

    public string RollbackStatus => LastMutationOutcome switch
    {
        DriverMutationOutcome.Deleted => "ROLLBACK READY",
        DriverMutationOutcome.Failed when !string.IsNullOrWhiteSpace(BackupDirectory) => "BACKUP RETAINED",
        DriverMutationOutcome.Restored => "RESTORED",
        _ => "—",
    };

    private static bool RegexValidPublishedName(string? name)
        => !string.IsNullOrWhiteSpace(name) &&
           System.Text.RegularExpressions.Regex.IsMatch(
               name,
               @"^oem\d+\.inf$",
               System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
}

/// <summary>
/// Enumerates and removes third-party driver packages from the DriverStore
/// (<c>C:\Windows\System32\DriverStore\FileRepository</c>).
///
/// Shells out to <c>pnputil.exe /enum-drivers</c> and <c>pnputil.exe /delete-driver</c>.
/// Windows 11 22621+ supports <c>/format:xml</c> but older builds print help
/// for the unknown flag — we probe the XML branch by content sniffing and
/// fall back to the stable label-based text parser otherwise. The XML
/// schema also drifts across builds (<c>&lt;Driver&gt;</c>, <c>&lt;DriverPackage&gt;</c>,
/// or <c>&lt;PnpUtilInfo&gt;</c>) so we walk descendants by <c>LocalName</c>
/// instead of pinning a specific element name.
///
/// Inspired by <c>lostindark/DriverStoreExplorer</c> (RAPR).
/// </summary>
public class DriverStoreScanner
{
    private readonly IDriverPackageTool _tool;
    private readonly DriverRollbackStore _rollbackStore;
    private readonly Func<IReadOnlyList<DriverServiceInfo>?> _startServices;

    public DriverStoreScanner(
        IDriverPackageTool? tool = null,
        DriverRollbackStore? rollbackStore = null)
        : this(tool, rollbackStore, ReadStartServices)
    {
    }

    internal DriverStoreScanner(
        IDriverPackageTool? tool,
        DriverRollbackStore? rollbackStore,
        Func<IReadOnlyList<DriverServiceInfo>?> startServices)
    {
        _tool = tool ?? new PnpUtilDriverPackageTool();
        _rollbackStore = rollbackStore ?? new DriverRollbackStore();
        _startServices = startServices;
    }

    public DriverOperationLedger OperationLedger => _rollbackStore.Ledger;

    public async Task<List<DriverPackage>> EnumerateAsync(CancellationToken ct = default)
    {
        // `/devices` lists the devices each package is installed on and `/ids`
        // its FileRepository folder. Builds that predate them print the help
        // text, so those fall back to a plain listing where nothing is
        // removable, since DeepPurge can't tell which packages are in use.
        var devicesKnown = true;
        var packages = new List<DriverPackage>();
        var xml = await RunPnpUtilAsync("/enum-drivers /devices /ids /format xml", ct);
        if (IsPnpUtilOutput(xml) && xml.Contains("<?xml", StringComparison.Ordinal))
            packages = ParseXml(xml);
        if (packages.Count == 0)
        {
            var text = await RunPnpUtilAsync("/enum-drivers /devices /ids", ct);
            if (IsPnpUtilOutput(text)) packages = ParseText(text);
        }
        if (packages.Count == 0)
        {
            devicesKnown = false;
            packages = ParseText(await RunPnpUtilAsync("/enum-drivers", ct));
        }

        ComputeSizes(packages);
        FlagOldVersions(packages);
        ApplySafetyPolicy(packages, devicesKnown, _startServices());
        return packages;
    }

    /// <summary>
    /// Export, hash, ledger, and then remove a driver package. The package
    /// artifact is retained even after a successful deletion for rollback.
    /// <paramref name="uninstallFromDevices"/> adds pnputil's /uninstall,
    /// which also removes the driver from devices still using it; it's off
    /// unless asked for on this one package.
    /// </summary>
    public Task<DriverMutationResult> DeleteAsync(
        DriverPackage package,
        bool force = false,
        bool dryRun = false,
        bool uninstallFromDevices = false,
        CancellationToken ct = default)
        => _rollbackStore.DeleteAsync(package, _tool, force, dryRun, uninstallFromDevices, ct);

    public Task<DriverMutationResult> RollbackAsync(
        string operationId,
        CancellationToken ct = default)
        => _rollbackStore.RollbackAsync(operationId, _tool, ct);

    public IReadOnlyList<DriverOperationEntry> LoadRollbackOperations(int max = 100)
        => _rollbackStore.Ledger.LoadRecent(max);

    // ═══════════════════════════════════════════════════════

    private Task<string> RunPnpUtilAsync(string args, CancellationToken ct)
        => RunPnpUtilAsync(args.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), ct);

    private async Task<string> RunPnpUtilAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var result = await _tool.RunAsync(args, ct).ConfigureAwait(false);
        return result.CombinedOutput;
    }

    private static bool IsPnpUtilOutput(string? output)
        => !string.IsNullOrWhiteSpace(output) &&
           output.IndexOf("PNPUTIL [", StringComparison.Ordinal) < 0;

    /// <summary>
    /// Pins every package DeepPurge can't remove safely: malformed records,
    /// firmware/system/boot classes, packages installed on a device that's
    /// present, and packages whose folder holds a boot- or system-start
    /// service. Without the device list or the service list, nothing is
    /// removable.
    /// </summary>
    internal static void ApplySafetyPolicy(
        IEnumerable<DriverPackage> packages,
        bool devicesKnown,
        IReadOnlyList<DriverServiceInfo>? startServices)
    {
        foreach (var package in packages)
        {
            var present = package.Devices.Where(d => d.IsPresent).ToList();
            var service = startServices is null || string.IsNullOrWhiteSpace(package.DriverPackageId)
                ? null
                : startServices.FirstOrDefault(s => s.ImagePath.Contains(
                    $@"\FileRepository\{package.DriverPackageId}\", StringComparison.OrdinalIgnoreCase));

            if (!RegexValidPublishedName(package.PublishedName))
            {
                package.IsProtected = true;
                package.SafetyReason = "The published package identity is invalid.";
            }
            else if (string.IsNullOrWhiteSpace(package.OriginalName))
            {
                package.IsProtected = true;
                package.SafetyReason = "The original INF identity is missing.";
            }
            else if (package.ClassName.Equals("Firmware", StringComparison.OrdinalIgnoreCase) ||
                     package.ClassName.Equals("System", StringComparison.OrdinalIgnoreCase) ||
                     package.ClassName.Equals("Boot", StringComparison.OrdinalIgnoreCase))
            {
                package.IsProtected = true;
                package.SafetyReason = $"{package.ClassName} driver packages remain pinned by safety policy.";
            }
            else if (!devicesKnown || string.IsNullOrWhiteSpace(package.DriverPackageId))
            {
                package.IsProtected = true;
                package.SafetyReason = "Windows didn't report which devices use this package, so it can't be removed safely.";
            }
            else if (startServices is null)
            {
                package.IsProtected = true;
                package.SafetyReason = "DeepPurge couldn't read the services that start with Windows, so it can't rule this package out.";
            }
            else if (present.Count > 0)
            {
                package.IsProtected = true;
                package.SafetyReason = present.Count == 1
                    ? $"In use by {present[0].Description}."
                    : $"In use by {present[0].Description} and {Plural.Of(present.Count - 1, "more device")}.";
            }
            else if (service is not null)
            {
                package.IsProtected = true;
                package.SafetyReason =
                    $"Holds {service.Name}, a {(service.Start == 0 ? "boot" : "system")}-start driver Windows loads at startup.";
            }
            else if (package.Devices.Count > 0)
            {
                package.SafetyReason =
                    $"Installed for {Plural.Of(package.Devices.Count, "disconnected device")}, such as {package.Devices[0].Description}.";
            }
        }
    }

    /// <summary>
    /// Boot-start (0) and system-start (1) services. Null when the Services
    /// key can't be read, which pins every package.
    /// </summary>
    internal static IReadOnlyList<DriverServiceInfo>? ReadStartServices()
    {
        try
        {
            using var root = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            if (root is null) return null;
            var list = new List<DriverServiceInfo>();
            foreach (var name in root.GetSubKeyNames())
            {
                using var key = root.OpenSubKey(name);
                if (key?.GetValue("Start") is not int start || start > 1) continue;
                if (key.GetValue("ImagePath", "", Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames)
                    is string image && image.Length > 0)
                    list.Add(new DriverServiceInfo(name, start, image));
            }
            return list;
        }
        catch (Exception ex)
        {
            Log.Warn($"Driver scan: start services unreadable: {ex.Message}");
            return null;
        }
    }

    private static bool RegexValidPublishedName(string? name)
        => !string.IsNullOrWhiteSpace(name) &&
           System.Text.RegularExpressions.Regex.IsMatch(
               name,
               @"^oem\d+\.inf$",
               System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static List<DriverPackage> ParseXml(string xml)
    {
        var list = new List<DriverPackage>();
        try
        {
            var doc = new XmlDocument { PreserveWhitespace = false };
            doc.LoadXml(xml);
            if (doc.DocumentElement == null) return list;

            // Schema-agnostic: every node with LocalName Driver / DriverPackage.
            // Windows 11 puts the published name in a DriverName attribute.
            foreach (var node in DescendantsByLocalName(doc.DocumentElement, "Driver", "DriverPackage"))
            {
                var p = new DriverPackage
                {
                    PublishedName = ReadField(node, "PublishedName", "Published Name", "DriverName"),
                    DriverPackageId = ReadField(node, "DriverPackageId", "Driver Package ID"),
                    OriginalName  = ReadField(node, "OriginalName",  "Original Name"),
                    ProviderName  = ReadField(node, "ProviderName",  "Provider Name", "DriverPackageProvider"),
                    ClassName     = ReadField(node, "ClassName",     "Class Name", "Class"),
                    ClassGuid     = ReadField(node, "ClassGuid",     "Class GUID"),
                    DriverVersion = ReadField(node, "DriverVersion", "Driver Version", "Driver date and version"),
                    SignerName    = ReadField(node, "SignerName",    "Signer Name"),
                };
                foreach (var device in DescendantsByLocalName(node, "Device"))
                {
                    p.Devices.Add(new DriverDevice(
                        ReadField(device, "InstanceId", "Instance ID"),
                        ReadField(device, "DeviceDescription", "Device Description"),
                        ReadField(device, "Status")));
                }
                ExtractDateAndVersion(p);
                if (!string.IsNullOrEmpty(p.PublishedName)) list.Add(p);
            }
        }
        catch (Exception ex) { Log.Warn($"ParseXml: {ex.Message}"); }
        return list;
    }

    // pnputil text output has stable field labels. Each record starts at its
    // Published Name; the device blocks under "Devices:" are separated by
    // blank lines, so a blank line doesn't end the record.
    internal static List<DriverPackage> ParseText(string text)
    {
        var list = new List<DriverPackage>();
        DriverPackage? cur = null;
        var inDevices = false;

        void Flush()
        {
            if (cur != null && !string.IsNullOrEmpty(cur.PublishedName))
            {
                ExtractDateAndVersion(cur);
                list.Add(cur);
            }
            cur = null;
            inDevices = false;
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
            {
                if (!inDevices) Flush();
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon < 0) continue;
            var key = line[..colon].Trim();
            var val = line[(colon + 1)..].Trim();

            if (Label(key, "Published Name", "Published name"))
            {
                Flush();
                cur = new() { PublishedName = val };
                continue;
            }
            if (cur != null && Label(key, "Devices"))
            {
                inDevices = true;
                continue;
            }
            if (cur != null && inDevices)
            {
                if (Label(key, "Instance ID"))
                    cur.Devices.Add(new DriverDevice(val, "", ""));
                else if (Label(key, "Device Description") && cur.Devices.Count > 0)
                    cur.Devices[^1] = cur.Devices[^1] with { Description = val };
                else if (Label(key, "Status") && cur.Devices.Count > 0)
                    cur.Devices[^1] = cur.Devices[^1] with { Status = val };
                else
                    inDevices = false;
                if (inDevices) continue;
            }

            // Recognise both modern ("/enum-drivers") and legacy ("-e") label sets.
            if      (Label(key, "Driver Package ID"))                                    { cur ??= new(); cur.DriverPackageId = val; }
            else if (Label(key, "Original Name",  "Original name"))                      { cur ??= new(); cur.OriginalName  = val; }
            else if (Label(key, "Provider Name",  "Provider name", "Driver package provider")) { cur ??= new(); cur.ProviderName = val; }
            else if (Label(key, "Class Name",     "Class name", "Class"))                { cur ??= new(); cur.ClassName = val; }
            else if (Label(key, "Class GUID",     "Class Guid"))                         { cur ??= new(); cur.ClassGuid = val; }
            else if (Label(key, "Driver Version", "Driver date and version"))            { cur ??= new(); cur.DriverVersion = val; }
            else if (Label(key, "Signer Name",    "Signer name"))                        { cur ??= new(); cur.SignerName = val; }
        }
        Flush();
        return list;
    }

    // Version strings come in two flavours:
    //   "31.0.15.3623"                        (just a Version)
    //   "12/15/2023 31.0.15.3623"             (date + Version)
    //   "15.12.2023 31.0.15.3623"             (locale-specific date)
    // Parse date with InvariantCulture AND CurrentCulture; accept the first win.
    private static void ExtractDateAndVersion(DriverPackage p)
    {
        if (string.IsNullOrWhiteSpace(p.DriverVersion)) return;
        var tokens = p.DriverVersion.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in tokens)
        {
            if (p.DriverDate == null &&
                (DateTime.TryParse(token, System.Globalization.CultureInfo.InvariantCulture,
                                   System.Globalization.DateTimeStyles.None, out var dtInv) ||
                 DateTime.TryParse(token, System.Globalization.CultureInfo.CurrentCulture,
                                   System.Globalization.DateTimeStyles.None, out dtInv)))
            {
                p.DriverDate = dtInv;
            }
            else if (p.ParsedVersion == null && Version.TryParse(token, out var v))
            {
                p.ParsedVersion = v;
            }
        }
    }

    private static void ComputeSizes(List<DriverPackage> packages)
    {
        var repo = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32", "DriverStore", "FileRepository");
        if (!Directory.Exists(repo)) return;

        // FileRepository dirs are named inf_arch_hash (e.g. nvlt.inf_amd64_abc123).
        // Map by the prefix before the first underscore so lookups are O(n).
        Dictionary<string, List<string>> repoMap;
        try
        {
            repoMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in Directory.EnumerateDirectories(repo))
            {
                var leaf = Path.GetFileName(dir);
                var underscore = leaf.IndexOf('_');
                if (underscore <= 0) continue;
                var prefix = leaf[..underscore];
                if (!repoMap.TryGetValue(prefix, out var bucket))
                    repoMap[prefix] = bucket = new List<string>();
                bucket.Add(dir);
            }
        }
        catch (Exception ex) { Log.Warn($"ComputeSizes: repo scan failed: {ex.Message}"); return; }

        foreach (var p in packages)
        {
            if (string.IsNullOrEmpty(p.OriginalName)) continue;
            if (!repoMap.TryGetValue(p.OriginalName, out var candidates)) continue;
            // Each version of an INF has its own folder. Size this package by
            // its own folder; without the ID, only an unambiguous single
            // folder counts, never the sum of every version.
            if (!string.IsNullOrWhiteSpace(p.DriverPackageId))
                candidates = candidates
                    .Where(d => Path.GetFileName(d).Equals(p.DriverPackageId, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            else if (candidates.Count != 1)
                continue;
            long total = 0;
            foreach (var dir in candidates)
            {
                try
                {
                    foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        try { total += new FileInfo(f).Length; }
                        catch { /* ACL / long-path: skip */ }
                    }
                }
                catch { /* permission denied on some sub-dir: skip */ }
            }
            p.SizeBytes = total;
        }
    }

    private static void FlagOldVersions(List<DriverPackage> packages)
    {
        var families = packages
            .Where(p => !string.IsNullOrEmpty(p.OriginalName))
            .GroupBy(p => p.OriginalName, StringComparer.OrdinalIgnoreCase);

        foreach (var family in families)
        {
            if (family.Count() < 2) continue;
            var newest = family
                .OrderByDescending(p => p.ParsedVersion ?? new Version(0, 0))
                .ThenByDescending(p => p.DriverDate ?? DateTime.MinValue)
                .First();
            foreach (var p in family)
                if (!ReferenceEquals(p, newest)) p.IsOldVersion = true;
        }
    }

    // ═══════════════════════════════════════════════════════
    //  Namespace-independent XML helpers (shared patterns with StartupImpactCalculator)
    // ═══════════════════════════════════════════════════════

    private static IEnumerable<XmlNode> DescendantsByLocalName(XmlNode root, params string[] localNames)
    {
        var targets = new HashSet<string>(localNames, StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<XmlNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            foreach (XmlNode child in cur.ChildNodes)
            {
                if (child.NodeType != XmlNodeType.Element) continue;
                if (targets.Contains(child.LocalName)) yield return child;
                stack.Push(child);
            }
        }
    }

    private static string ReadField(XmlNode node, params string[] candidates)
    {
        foreach (var name in candidates)
        {
            var attr = node.Attributes?[name];
            if (attr != null && !string.IsNullOrEmpty(attr.Value)) return attr.Value;
            foreach (XmlNode child in node.ChildNodes)
            {
                if (child.NodeType == XmlNodeType.Element &&
                    string.Equals(child.LocalName, name, StringComparison.OrdinalIgnoreCase))
                {
                    var text = child.InnerText?.Trim();
                    if (!string.IsNullOrEmpty(text)) return text;
                }
            }
        }
        return "";
    }

    private static bool Label(string key, params string[] labels)
    {
        foreach (var l in labels)
            if (string.Equals(key, l, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
