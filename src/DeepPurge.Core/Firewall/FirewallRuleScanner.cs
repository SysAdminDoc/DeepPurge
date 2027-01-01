using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Execution;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.Firewall;

/// <summary>A firewall rule as Windows holds it, read right before a change.</summary>
internal sealed record FirewallRuleDefinition(
    string Name,
    string DisplayName,
    string Description,
    string Group,
    string Direction,
    string Action,
    string Enabled,
    string Profile,
    string Program,
    string Service,
    string Protocol,
    IReadOnlyList<string> IcmpType,
    IReadOnlyList<string> LocalPort,
    IReadOnlyList<string> RemotePort,
    IReadOnlyList<string> LocalAddress,
    IReadOnlyList<string> RemoteAddress);

public class FirewallRuleEntry : INotifyPropertyChanged
{
    private bool _isSelected;

    public string Name { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Direction { get; set; } = "";
    public string Action { get; set; } = "";
    public string Program { get; set; } = "";
    public string Enabled { get; set; } = "";
    public string Profile { get; set; } = "";
    public bool IsOrphaned { get; set; }
    public string Status => IsOrphaned ? "Orphaned" : "Valid";
    public bool IsProtected => !SafetyGuard.IsFirewallRuleSafeToDelete(DisplayName);
    public bool MutationSupported => !string.IsNullOrWhiteSpace(Name) && !IsProtected;

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// Scans Windows Firewall rules for orphaned entries — rules whose Program
/// path points to a non-existent executable. These are left behind when
/// programs are uninstalled without cleaning up their firewall registrations.
/// </summary>
public static class FirewallRuleScanner
{
    private static readonly string SystemRoot =
        Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    /// <summary>
    /// Enumerate all firewall rules and flag those referencing deleted programs.
    /// Uses <c>Get-NetFirewallRule</c> + <c>Get-NetFirewallApplicationFilter</c>
    /// via PowerShell for reliable JSON output.
    /// </summary>
    public static List<FirewallRuleEntry> GetAllRules(bool orphanedOnly = false)
        => GetAllRulesDetailed(orphanedOnly).Items.ToList();

    public static ScanResult<FirewallRuleEntry> GetAllRulesDetailed(
        bool orphanedOnly = false,
        CancellationToken ct = default)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var entries = new List<FirewallRuleEntry>();
        var failures = new List<ScanIssue>();
        var warnings = new List<string>();
        ScanCompletionStatus? forcedStatus = null;

        try
        {
            ct.ThrowIfCancellationRequested();
            // Step 1: Get all firewall rules with their application filters in one call.
            // We join rules with their application filters to get the Program path.
            var result = ExternalProcessRunner.Run(PowerShellCommand(
                "$rules = Get-NetFirewallRule | Select-Object Name,DisplayName,Direction,Action,Enabled,Profile; " +
                "$appFilters = Get-NetFirewallApplicationFilter | Select-Object InstanceID,Program; " +
                "$lookup = @{}; foreach ($f in $appFilters) { $lookup[$f.InstanceID] = $f.Program }; " +
                "$result = foreach ($r in $rules) { " +
                "  [PSCustomObject]@{ " +
                "    Name=$r.Name; DisplayName=$r.DisplayName; " +
                "    Direction=$r.Direction.ToString(); Action=$r.Action.ToString(); " +
                "    Enabled=$r.Enabled.ToString(); Profile=$r.Profile.ToString(); " +
                "    Program=if($lookup.ContainsKey($r.Name)){$lookup[$r.Name]}else{''} " +
                "  } " +
                "}; " +
                "$result | ConvertTo-Json -Depth 2 -Compress",
                TimeSpan.FromSeconds(60)));
            var output = result.Output;
            if (!result.Success)
            {
                failures.Add(new ScanIssue(
                    "firewall-rules",
                    string.IsNullOrWhiteSpace(result.CombinedOutput)
                        ? "PowerShell could not enumerate firewall rules."
                        : result.CombinedOutput,
                    result.Started ? null : "ProcessStartFailure"));
                forcedStatus = result.TimedOut
                    ? ScanCompletionStatus.TimedOut
                    : result.Canceled
                        ? ScanCompletionStatus.Cancelled
                        : null;
            }

            if (string.IsNullOrWhiteSpace(output))
            {
                var emptyResult = ScanResult<FirewallRuleEntry>.Create(
                    "firewall-rules",
                    entries,
                    failures,
                    warnings,
                    stopwatch.Elapsed,
                    forcedStatus,
                    forcedStatus == ScanCompletionStatus.Cancelled);
                ScanDiagnosticsLedger.Record("firewall-rules", emptyResult);
                return emptyResult;
            }

            using var doc = JsonDocument.Parse(output);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in root.EnumerateArray())
                {
                    try { TryAddRule(entries, el, orphanedOnly); }
                    catch (Exception ex)
                    {
                        warnings.Add($"A firewall rule record could not be parsed: {ex.Message}");
                    }
                }
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                try { TryAddRule(entries, root, orphanedOnly); }
                catch (Exception ex)
                {
                    warnings.Add($"The firewall response could not be parsed: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            forcedStatus = ScanCompletionStatus.Cancelled;
        }
        catch (Exception ex)
        {
            failures.Add(new ScanIssue("firewall-rules", ex.Message, ex.GetType().Name));
        }

        var ordered = entries.OrderByDescending(e => e.IsOrphaned).ThenBy(e => e.DisplayName).ToList();
        var scanResult = ScanResult<FirewallRuleEntry>.Create(
            "firewall-rules",
            ordered,
            failures,
            warnings,
            stopwatch.Elapsed,
            forcedStatus,
            forcedStatus == ScanCompletionStatus.Cancelled);
        ScanDiagnosticsLedger.Record("firewall-rules", scanResult);
        return scanResult;
    }

    /// <summary>
    /// Delete the specified firewall rules using <c>Remove-NetFirewallRule</c>.
    /// </summary>
    public static int DeleteRules(IEnumerable<FirewallRuleEntry> rules)
        => DeleteRulesDetailed(rules).Count(result => result.Succeeded);

    public static IReadOnlyList<AdministrativeMutationResult> DeleteRulesDetailed(
        IEnumerable<FirewallRuleEntry> rules,
        bool dryRun = false)
        => rules
            .Where(rule => rule.IsSelected)
            .Select(rule => DeleteRuleDetailed(rule, dryRun))
            .ToList();

    public static bool DeleteRule(FirewallRuleEntry rule)
        => DeleteRuleDetailed(rule).Succeeded;

    public static AdministrativeMutationResult DeleteRuleDetailed(
        FirewallRuleEntry rule,
        bool dryRun = false)
    {
        const string operation = "firewall-rule-delete";
        var target = string.IsNullOrWhiteSpace(rule.DisplayName)
            ? rule.Name
            : rule.DisplayName;

        if (string.IsNullOrWhiteSpace(rule.Name))
            return AdministrativeMutationPolicy.Unsupported(
                operation,
                target,
                "The firewall rule has no stable rule name.");

        if (!SafetyGuard.IsFirewallRuleSafeToDelete(rule.DisplayName))
            return AdministrativeMutationPolicy.Skipped(
                operation,
                target,
                "Present",
                "Protected Windows firewall rule.");

        // The scan keeps only a few fields, and New-NetFirewallRule defaults
        // the rest to Any, so read the whole rule now. Without it the rule
        // can't be put back as it was, so it stays.
        var definition = CaptureRule(rule.Name, out var captureError);
        if (definition is null)
            return AdministrativeMutationPolicy.Failed(
                operation,
                target,
                "Present",
                $"DeepPurge couldn't read the rule's full definition, so it wasn't deleted: {captureError}");
        var before = JsonSerializer.Serialize(definition);
        var rollback = BuildRollbackCommand(definition);

        if (dryRun)
            return AdministrativeMutationPolicy.Preview(
                operation,
                target,
                before,
                "Absent (planned)",
                rollback);

        try
        {
            var result = ExternalProcessRunner.Run(new ExternalProcessCommand("powershell.exe")
            {
                Arguments = new[]
                {
                    "-NoProfile",
                    "-EncodedCommand",
                    EncodePsCommand(
                        $"Remove-NetFirewallRule -Name '{EscapePs(rule.Name)}' -ErrorAction Stop; " +
                        $"if (Get-NetFirewallRule -Name '{EscapePs(rule.Name)}' -ErrorAction SilentlyContinue) " +
                        "{ throw 'The firewall rule still exists after removal.' }"),
                },
                Timeout = TimeSpan.FromSeconds(15),
            });
            if (!result.Success)
                return AdministrativeMutationPolicy.Failed(
                    operation,
                    target,
                    before,
                    result.CombinedOutput,
                    rollback);

            SystemRefreshNotifier.NotifyShellChanged();
            return AdministrativeMutationPolicy.Changed(
                operation,
                target,
                before,
                "Absent",
                rollback);
        }
        catch (Exception ex)
        {
            return AdministrativeMutationPolicy.Failed(
                operation,
                target,
                before,
                ex.Message,
                rollback);
        }
    }

    // ===============================================================
    //  Helpers
    // ===============================================================

    private static void TryAddRule(List<FirewallRuleEntry> entries, JsonElement el, bool orphanedOnly)
    {
        try
        {
            var program = GetStr(el, "Program");
            var isOrphaned = IsOrphanedRule(program);

            if (orphanedOnly && !isOrphaned) return;

            entries.Add(new FirewallRuleEntry
            {
                Name = GetStr(el, "Name"),
                DisplayName = GetStr(el, "DisplayName"),
                Direction = GetStr(el, "Direction"),
                Action = GetStr(el, "Action"),
                Program = program,
                Enabled = GetStr(el, "Enabled"),
                Profile = GetStr(el, "Profile"),
                IsOrphaned = isOrphaned,
            });
        }
        catch { /* skip malformed entry */ }
    }

    /// <summary>
    /// A firewall rule is orphaned when its Program path references a
    /// specific executable that no longer exists on disk. Rules with no
    /// program ("Any") or system-path programs are never considered orphaned.
    /// </summary>
    private static bool IsOrphanedRule(string program)
    {
        if (string.IsNullOrWhiteSpace(program)) return false;

        // "Any" or "*" means all programs — not orphaned.
        if (program == "*" || program.Equals("Any", StringComparison.OrdinalIgnoreCase))
            return false;

        var path = Environment.ExpandEnvironmentVariables(program.Trim());

        // System paths are never considered orphaned.
        if (IsSystemPath(path)) return false;

        // Only flag fully-qualified paths we can actually check.
        if (!Path.IsPathRooted(path)) return false;

        return !File.Exists(path);
    }

    private static bool IsSystemPath(string path)
    {
        var lower = path.ToLowerInvariant();
        return lower.StartsWith(SystemRoot.ToLowerInvariant()) ||
               lower.Contains("system32") ||
               lower.Contains("syswow64") ||
               lower.Contains("svchost.exe");
    }

    private static string EscapePs(string s) =>
        string.IsNullOrEmpty(s) ? "" : s.Replace("\0", "").Replace("'", "''");

    /// <summary>
    /// Reads one rule with its port, address, application and service
    /// filters, or returns null with the reason.
    /// </summary>
    internal static FirewallRuleDefinition? CaptureRule(string name, out string reason)
    {
        var quoted = $"'{EscapePs(name)}'";
        var script =
            $"$r = Get-NetFirewallRule -Name {quoted} -ErrorAction Stop; " +
            "$p = $r | Get-NetFirewallPortFilter; " +
            "$a = $r | Get-NetFirewallAddressFilter; " +
            "$app = $r | Get-NetFirewallApplicationFilter; " +
            "$s = $r | Get-NetFirewallServiceFilter; " +
            "[pscustomobject]@{ " +
            "Name = $r.Name; DisplayName = $r.DisplayName; Description = $r.Description; Group = $r.Group; " +
            "Direction = $r.Direction.ToString(); Action = $r.Action.ToString(); " +
            "Enabled = $r.Enabled.ToString(); Profile = $r.Profile.ToString(); " +
            "Program = $app.Program; Service = $s.Service; Protocol = [string]$p.Protocol; " +
            "IcmpType = @($p.IcmpType); LocalPort = @($p.LocalPort); RemotePort = @($p.RemotePort); " +
            "LocalAddress = @($a.LocalAddress); RemoteAddress = @($a.RemoteAddress) } | ConvertTo-Json -Compress";
        try
        {
            var result = ExternalProcessRunner.Run(PowerShellCommand(script, TimeSpan.FromSeconds(30)));
            if (!result.Success || string.IsNullOrWhiteSpace(result.Output))
            {
                reason = string.IsNullOrWhiteSpace(result.CombinedOutput) ? result.Status.ToString() : result.CombinedOutput.Trim();
                return null;
            }
            using var doc = JsonDocument.Parse(result.Output);
            reason = "";
            return ParseDefinition(doc.RootElement);
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return null;
        }
    }

    internal static FirewallRuleDefinition ParseDefinition(JsonElement el) => new(
        GetStr(el, "Name"),
        GetStr(el, "DisplayName"),
        GetStr(el, "Description"),
        GetStr(el, "Group"),
        GetStr(el, "Direction"),
        GetStr(el, "Action"),
        GetStr(el, "Enabled"),
        GetStr(el, "Profile"),
        GetStr(el, "Program"),
        GetStr(el, "Service"),
        GetStr(el, "Protocol"),
        GetList(el, "IcmpType"),
        GetList(el, "LocalPort"),
        GetList(el, "RemotePort"),
        GetList(el, "LocalAddress"),
        GetList(el, "RemoteAddress"));

    /// <summary>
    /// The New-NetFirewallRule command that puts the rule back. A value left
    /// at Any is left out, since that's the cmdlet's default.
    /// </summary>
    internal static string BuildRollbackCommand(FirewallRuleDefinition rule)
    {
        var command = new System.Text.StringBuilder(
            $"New-NetFirewallRule -Name {Quote(rule.Name)} " +
            $"-DisplayName {Quote(rule.DisplayName)} " +
            $"-Direction {Quote(rule.Direction)} " +
            $"-Action {Quote(rule.Action)} " +
            $"-Enabled {Quote(rule.Enabled)} " +
            $"-Profile {Quote(rule.Profile)}");
        AddValue(command, "Description", rule.Description);
        AddValue(command, "Group", rule.Group);
        AddValue(command, "Program", rule.Program);
        AddValue(command, "Service", rule.Service);
        AddValue(command, "Protocol", rule.Protocol);
        AddList(command, "IcmpType", rule.IcmpType);
        AddList(command, "LocalPort", rule.LocalPort);
        AddList(command, "RemotePort", rule.RemotePort);
        AddList(command, "LocalAddress", rule.LocalAddress);
        AddList(command, "RemoteAddress", rule.RemoteAddress);
        return command.ToString();
    }

    private static string Quote(string value) => $"'{EscapePs(value)}'";

    private static bool IsAny(string value) =>
        string.IsNullOrWhiteSpace(value) ||
        value.Equals("Any", StringComparison.OrdinalIgnoreCase) ||
        value == "*";

    private static void AddValue(System.Text.StringBuilder command, string parameter, string value)
    {
        if (!IsAny(value)) command.Append($" -{parameter} {Quote(value)}");
    }

    private static void AddList(System.Text.StringBuilder command, string parameter, IReadOnlyList<string> values)
    {
        var kept = values.Where(v => !IsAny(v)).ToList();
        if (kept.Count > 0) command.Append($" -{parameter} {string.Join(",", kept.Select(Quote))}");
    }

    private static IReadOnlyList<string> GetList(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var val)) return Array.Empty<string>();
        return val.ValueKind switch
        {
            JsonValueKind.Array => val.EnumerateArray()
                .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : item.ToString())
                .Where(item => item.Length > 0)
                .ToList(),
            JsonValueKind.String => new[] { val.GetString() ?? "" },
            JsonValueKind.Number => new[] { val.ToString() },
            _ => Array.Empty<string>(),
        };
    }

    public static string EncodePsCommand(string script) =>
        Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));

    private static ExternalProcessCommand PowerShellCommand(string script, TimeSpan timeout)
        => PowerShellScript.Command(script, timeout) with { RedactAbsolutePaths = true };

    private static string GetStr(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var val)) return "";
        return val.ValueKind switch
        {
            JsonValueKind.String => val.GetString() ?? "",
            JsonValueKind.Number => val.ToString(),
            JsonValueKind.True => "True",
            JsonValueKind.False => "False",
            JsonValueKind.Null => "",
            JsonValueKind.Undefined => "",
            _ => "",
        };
    }
}
