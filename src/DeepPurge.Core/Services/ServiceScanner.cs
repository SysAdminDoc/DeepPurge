using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.ServiceProcess;
using System.Text.Json;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Execution;
using DeepPurge.Core.Safety;
using DeepPurge.Core.Security;
using Microsoft.Win32;

namespace DeepPurge.Core.Services;

public class ServiceEntry : INotifyPropertyChanged
{
    private bool _isSelected;
    private SignatureStatus _signatureStatus = SignatureStatus.Unknown;
    private string _signatureDisplay = "";

    public string Name { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Description { get; set; } = "";
    public string ImagePath { get; set; } = "";

    private Uninstall.ProgramOwner? _owner;
    /// <summary>The installed program whose folder holds the service's executable, if one does.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Uninstall.ProgramOwner? Owner
    {
        get => _owner;
        set { _owner = value; OnPropertyChanged(); OnPropertyChanged(nameof(OwnerDisplay)); }
    }
    public string OwnerDisplay => Owner?.DisplayName ?? "";
    public string StartType { get; set; } = "";
    public string Status { get; set; } = "";
    public bool IsOrphaned { get; set; }
    public string StatusDisplay => IsOrphaned ? "Orphaned" : Status;
    public bool IsProtected => !SafetyGuard.IsServiceSafeToModify(Name);
    public bool MutationSupported => !string.IsNullOrWhiteSpace(Name) && !IsProtected && PerUserRefusal.Length == 0;
    public bool DeletionSupported => false;

    /// <summary>The service's Type value from the registry.</summary>
    public int ServiceType { get; set; }
    /// <summary>A per-user service template, which Windows copies into one instance per signed-in user.</summary>
    public bool IsPerUserTemplate => ServiceScanner.IsPerUserTemplate(ServiceType);
    public bool IsPerUserInstance => ServiceScanner.IsPerUserInstance(ServiceType);
    /// <summary>For a per-user instance, the template it was made from (its name before the last '_').</summary>
    public string TemplateName { get; set; } = "";
    public string SignerSubject { get; set; } = "";
    public string KindDisplay => IsPerUserInstance
        ? $"Per-user instance of {TemplateName}"
        : IsPerUserTemplate ? "Per-user template" : "";
    /// <summary>Why this per-user service can't be changed here, or empty.</summary>
    public string PerUserRefusal => ServiceScanner.PerUserRefusal(ServiceType, SignatureStatus, SignerSubject);

    public SignatureStatus SignatureStatus
    {
        get => _signatureStatus;
        set { _signatureStatus = value; OnPropertyChanged(); OnPropertyChanged(nameof(MutationSupported)); }
    }

    public string SignatureDisplay
    {
        get => _signatureDisplay;
        set { _signatureDisplay = value; OnPropertyChanged(); }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public static class ServiceScanner
{
    // Only include Win32 services: own-process (16), share-process (32),
    // interactive own (272), interactive share (288), and per-user service
    // templates (0x50, 0x60) with their per-session instances (0xD0, 0xE0).
    // Drivers and adapters excluded.
    private static readonly HashSet<int> Win32ServiceTypes = new() { 16, 32, 272, 288, 0x50, 0x60, 0xD0, 0xE0 };

    private const int UserServiceFlag = 0x40;
    private const int UserServiceInstanceFlag = 0x80;

    internal static bool IsPerUserTemplate(int type)
        => (type & UserServiceFlag) != 0 && (type & UserServiceInstanceFlag) == 0;

    internal static bool IsPerUserInstance(int type)
        => (type & UserServiceFlag) != 0 && (type & UserServiceInstanceFlag) != 0;

    /// <summary>
    /// Instances follow their template and Windows recreates them at each
    /// sign-in, so only the template can change. A template Microsoft signed
    /// is Windows' own, and turning those off is debloat, so it's read-only.
    /// </summary>
    internal static string PerUserRefusal(int type, SignatureStatus status, string signer)
    {
        if (IsPerUserInstance(type))
            return "A per-user service instance follows its template. Change the template instead.";
        if (IsPerUserTemplate(type) && status == SignatureStatus.Signed &&
            signer.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase))
            return "This per-user service template is part of Windows, so it's read-only here.";
        return "";
    }

    /// <summary>Orders per-user instances right under their template.</summary>
    internal static List<ServiceEntry> GroupPerUserInstances(IEnumerable<ServiceEntry> entries)
    {
        var list = entries.ToList();
        var templates = list.Where(e => e.IsPerUserTemplate)
            .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().DisplayName, StringComparer.OrdinalIgnoreCase);
        string GroupKey(ServiceEntry e) => e.IsPerUserInstance && templates.TryGetValue(e.TemplateName, out var display)
            ? display
            : e.DisplayName;
        return list
            .OrderByDescending(e => e.IsOrphaned)
            .ThenBy(GroupKey, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(e => e.IsPerUserInstance)
            .ThenBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static readonly string SystemRoot =
        Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    public static List<ServiceEntry> GetAllServices(bool orphanedOnly = false)
        => GetAllServicesDetailed(orphanedOnly).Items.ToList();

    public static ScanResult<ServiceEntry> GetAllServicesDetailed(
        bool orphanedOnly = false,
        CancellationToken ct = default)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var entries = new List<ServiceEntry>();
        var failures = new List<ScanIssue>();
        var warnings = new List<string>();

        Dictionary<string, ServiceController> running;
        try
        {
            ct.ThrowIfCancellationRequested();
            running = ServiceController.GetServices()
                .ToDictionary(s => s.ServiceName, s => s, StringComparer.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            running = new Dictionary<string, ServiceController>(StringComparer.OrdinalIgnoreCase);
            warnings.Add("Service status enumeration was cancelled.");
        }
        catch (Exception ex)
        {
            running = new Dictionary<string, ServiceController>(StringComparer.OrdinalIgnoreCase);
            failures.Add(new ScanIssue("services:runtime", ex.Message, ex.GetType().Name));
        }

        try
        {
            using var servicesKey = global::Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services");
            if (servicesKey == null)
            {
                failures.Add(new ScanIssue("services:registry", "The Windows services registry hive could not be opened."));
            }
            else
            {
                foreach (var name in servicesKey.GetSubKeyNames())
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        using var svc = servicesKey.OpenSubKey(name);
                        if (svc == null) continue;

                        var typeVal = svc.GetValue("Type");
                        if (typeVal == null) continue;
                        var type = Convert.ToInt32(typeVal);
                        if (!Win32ServiceTypes.Contains(type)) continue;

                        var imagePath = svc.GetValue("ImagePath")?.ToString() ?? "";
                        var displayName = svc.GetValue("DisplayName")?.ToString() ?? name;
                        var description = svc.GetValue("Description")?.ToString() ?? "";
                        var startTypeRaw = svc.GetValue("Start")?.ToString() ?? "";
                        var startTypeDisplay = int.TryParse(startTypeRaw, out var startValue)
                            ? new ServiceStartConfig(
                                startValue,
                                svc.GetValue("DelayedAutostart") is { } delayed && Convert.ToInt32(delayed) != 0).Display
                            : startTypeRaw;

                        var status = running.TryGetValue(name, out var sc) ? sc.Status.ToString() : "Stopped";
                        var isOrphaned = IsOrphanedService(imagePath);

                        if (orphanedOnly && !isOrphaned) continue;

                        entries.Add(new ServiceEntry
                        {
                            Name = name,
                            DisplayName = displayName,
                            Description = description,
                            ImagePath = imagePath,
                            StartType = startTypeDisplay,
                            Status = status,
                            IsOrphaned = isOrphaned,
                            IsSelected = false,
                            ServiceType = type,
                            TemplateName = IsPerUserInstance(type) && name.LastIndexOf('_') is > 0 and var cut
                                ? name[..cut]
                                : "",
                        });
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        warnings.Add($"Service '{name}' could not be read: {ex.Message}");
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            warnings.Add("Service registry enumeration was cancelled.");
        }
        catch (Exception ex)
        {
            failures.Add(new ScanIssue("services:registry", ex.Message, ex.GetType().Name));
        }
        finally
        {
            foreach (var sc in running.Values) sc.Dispose();
        }

        PopulateSignatures(entries);
        var ordered = GroupPerUserInstances(entries);
        var result = ScanResult<ServiceEntry>.Create(
            "services",
            ordered,
            failures,
            warnings,
            stopwatch.Elapsed,
            isCancelled: ct.IsCancellationRequested);
        ScanDiagnosticsLedger.Record("services", result);
        return result;
    }

    /// <summary>
    /// Enrich each entry with its executable's WinVerifyTrust signature.
    /// Runs across 8 parallel workers because signature checks hit CryptoAPI
    /// which serializes internally on cert-chain validation — single-threaded
    /// makes this noticeably slow on systems with 500+ services.
    /// </summary>
    private static void PopulateSignatures(List<ServiceEntry> entries)
    {
        Parallel.ForEach(entries, new ParallelOptions { MaxDegreeOfParallelism = 8 }, entry =>
        {
            try
            {
                var path = StripServiceArguments(entry.ImagePath);
                if (string.IsNullOrEmpty(path)) return;
                if (!File.Exists(path)) return;

                var info = DigitalSignatureInspector.Inspect(path);
                entry.SignerSubject = info.Subject ?? "";
                entry.SignatureStatus = info.Status;
                entry.SignatureDisplay = info.Display;
            }
            catch { /* non-fatal */ }
        });
    }

    /// <summary>
    /// Extract just the executable path from an ImagePath — which frequently
    /// includes arguments (e.g. <c>"C:\Windows\System32\svchost.exe -k netsvcs"</c>).
    /// </summary>
    private static string StripServiceArguments(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return "";

        var trimmed = imagePath.Trim();
        if (trimmed.StartsWith('"'))
        {
            var end = trimmed.IndexOf('"', 1);
            if (end > 0) trimmed = trimmed[1..end];
        }
        else
        {
            var exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIdx > 0) trimmed = trimmed[..(exeIdx + 4)];
        }

        // Resolve the NT paths the SCM writes ("\SystemRoot\…", "system32\…")
        if (trimmed.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            trimmed = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                trimmed[@"\SystemRoot\".Length..]);
        else if (!Path.IsPathRooted(trimmed) &&
                 (trimmed.StartsWith("system32", StringComparison.OrdinalIgnoreCase) ||
                  trimmed.StartsWith("syswow64", StringComparison.OrdinalIgnoreCase)))
            trimmed = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                trimmed);

        return Environment.ExpandEnvironmentVariables(trimmed);
    }

    public static bool StopService(ServiceEntry entry)
        => StopServiceDetailed(entry).Succeeded;

    public static AdministrativeMutationResult StopServiceDetailed(
        ServiceEntry entry,
        bool dryRun = false)
    {
        const string operation = "service-stop";
        var target = entry.Name;
        var validation = ValidateService(entry, operation);
        if (validation != null) return validation;

        try
        {
            using var sc = new ServiceController(entry.Name);
            var before = sc.Status.ToString();
            if (sc.Status == ServiceControllerStatus.Stopped)
                return AdministrativeMutationPolicy.Skipped(
                    operation,
                    target,
                    before,
                    "The service is already stopped.");

            var rollback = $"sc.exe start '{EscapeSc(entry.Name)}'";
            if (dryRun)
                return AdministrativeMutationPolicy.Preview(
                    operation,
                    target,
                    before,
                    "Stopped (planned)",
                    rollback);

            sc.Stop();
            sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
            if (sc.Status != ServiceControllerStatus.Stopped)
                return AdministrativeMutationPolicy.Failed(
                    operation,
                    target,
                    before,
                    "The service did not reach Stopped after the stop request.",
                    rollback);

            SystemRefreshNotifier.NotifyShellChanged();
            return AdministrativeMutationPolicy.Changed(
                operation,
                target,
                before,
                "Stopped",
                rollback);
        }
        catch (Exception ex)
        {
            return AdministrativeMutationPolicy.Failed(
                operation,
                target,
                "Unknown",
                ex.Message);
        }
    }

    public static bool DisableService(ServiceEntry entry)
        => DisableServiceDetailed(entry).Succeeded;

    /// <summary>
    /// Sets the service to Disabled after recording its current start type
    /// (Delayed Start included), so <see cref="EnableServiceDetailed"/> can
    /// put that back.
    /// </summary>
    public static AdministrativeMutationResult DisableServiceDetailed(
        ServiceEntry entry,
        bool dryRun = false)
        => DisableServiceDetailed(entry, dryRun, RegistryServiceStartAccess.Instance, ServiceStartHistory.Production);

    public static bool EnableService(ServiceEntry entry)
        => EnableServiceDetailed(entry).Succeeded;

    /// <summary>
    /// Puts a disabled service back to the start type it had before DeepPurge
    /// disabled it. A service DeepPurge has no record for (disabled by
    /// something else) goes to Automatic.
    /// </summary>
    public static AdministrativeMutationResult EnableServiceDetailed(
        ServiceEntry entry,
        bool dryRun = false)
        => EnableServiceDetailed(entry, dryRun, RegistryServiceStartAccess.Instance, ServiceStartHistory.Production);

    internal static AdministrativeMutationResult DisableServiceDetailed(
        ServiceEntry entry,
        bool dryRun,
        IServiceStartAccess access,
        ServiceStartHistory history)
    {
        const string operation = "service-disable";
        var validation = ValidateService(entry, operation);
        if (validation != null) return validation;
        if (!access.TryRead(entry.Name, out var before, out var error))
            return AdministrativeMutationPolicy.Unsupported(
                operation,
                entry.Name,
                $"The service start value could not be captured for rollback: {error}");
        if (before.Start == 4)
            return AdministrativeMutationPolicy.Skipped(operation, entry.Name, Describe(before), "The service is already disabled.");

        if (!dryRun)
        {
            try { history.Record(entry.Name, before); }
            catch (Exception ex)
            {
                return AdministrativeMutationPolicy.Failed(
                    operation,
                    entry.Name,
                    Describe(before),
                    $"The previous start type couldn't be recorded, so the service was left as it is: {ex.Message}");
            }
        }

        return ApplyServiceStart(entry, operation, before, ServiceStartConfig.Disabled, dryRun, access);
    }

    internal static AdministrativeMutationResult EnableServiceDetailed(
        ServiceEntry entry,
        bool dryRun,
        IServiceStartAccess access,
        ServiceStartHistory history)
    {
        const string operation = "service-enable";
        var validation = ValidateService(entry, operation);
        if (validation != null) return validation;
        if (!access.TryRead(entry.Name, out var before, out var error))
            return AdministrativeMutationPolicy.Unsupported(
                operation,
                entry.Name,
                $"The service start value could not be captured for rollback: {error}");
        if (before.Start != 4)
            return AdministrativeMutationPolicy.Skipped(operation, entry.Name, Describe(before), "The service isn't disabled.");

        var desired = history.TryGet(entry.Name, out var prior) ? prior : ServiceStartConfig.Automatic;
        var result = ApplyServiceStart(entry, operation, before, desired, dryRun, access);
        if (result.Outcome == AdministrativeMutationOutcome.Changed)
        {
            try { history.Forget(entry.Name); }
            catch (Exception ex) { Log.Warn($"The start type record for {entry.Name} couldn't be cleared: {ex.Message}"); }
        }
        return result;
    }

    private static AdministrativeMutationResult ApplyServiceStart(
        ServiceEntry entry,
        string operation,
        ServiceStartConfig before,
        ServiceStartConfig desired,
        bool dryRun,
        IServiceStartAccess access)
    {
        var target = entry.Name;
        var beforeJson = Describe(before);
        var rollback = $"sc.exe config '{EscapeSc(entry.Name)}' start= {before.ScToken}";
        if (dryRun)
            return AdministrativeMutationPolicy.Preview(operation, target, beforeJson, Describe(desired), rollback);

        var result = access.Apply(entry.Name, desired);
        if (!result.Success)
            return AdministrativeMutationPolicy.Failed(operation, target, beforeJson, result.CombinedOutput, rollback);

        if (!access.TryRead(entry.Name, out var after, out var afterError) || !after.Matches(desired))
            return AdministrativeMutationPolicy.Failed(
                operation,
                target,
                beforeJson,
                $"The service start value was not verified as {desired.Display}: {afterError}",
                rollback);

        entry.StartType = after.Display;
        SystemRefreshNotifier.NotifyShellChanged();
        return AdministrativeMutationPolicy.Changed(operation, target, beforeJson, Describe(after), rollback);
    }

    private static string Describe(ServiceStartConfig config)
        => JsonSerializer.Serialize(new { config.Start, config.DelayedAutostart, StartType = config.Display });

    private sealed class RegistryServiceStartAccess : IServiceStartAccess
    {
        internal static readonly RegistryServiceStartAccess Instance = new();

        public bool TryRead(string serviceName, out ServiceStartConfig config, out string error)
        {
            config = default;
            error = "";
            try
            {
                using var key = global::Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    $@"SYSTEM\CurrentControlSet\Services\{serviceName}");
                if (key?.GetValue("Start") is not { } startValue)
                {
                    error = "The service registry value is missing.";
                    return false;
                }
                var start = Convert.ToInt32(startValue);
                var delayed = key.GetValue("DelayedAutostart") is { } d && Convert.ToInt32(d) != 0;
                config = new ServiceStartConfig(start, delayed);
                return start is >= 0 and <= 4;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public ExternalProcessResult Apply(string serviceName, ServiceStartConfig config)
            => RunScResult(new[] { "config", serviceName, "start=", config.ScToken });
    }

    public static bool DeleteService(ServiceEntry entry)
        => DeleteServiceDetailed(entry).Succeeded;

    public static AdministrativeMutationResult DeleteServiceDetailed(
        ServiceEntry entry,
        bool dryRun = false)
    {
        var validation = ValidateService(entry, "service-delete");
        if (validation != null) return validation;

        // SCM deletion also removes the service registration and its security
        // descriptor. Until a trusted service export/restore provider exists,
        // refusing this action is safer than pretending a text snapshot is a
        // rollback package.
        return AdministrativeMutationPolicy.Unsupported(
            "service-delete",
            entry.Name,
            "Service deletion is disabled until a trusted SCM rollback provider is available.");
    }

    // ═══════════════════════════════════════════════════════
    //  Internals
    // ═══════════════════════════════════════════════════════

    private static ExternalProcessResult RunScResult(IReadOnlyList<string> args)
    {
        try
        {
            return ExternalProcessRunner.Run(new ExternalProcessCommand("sc.exe")
            {
                Arguments = args,
                Timeout = TimeSpan.FromSeconds(15),
            });
        }
        catch (Exception ex)
        {
            return new ExternalProcessResult(
                new ExternalProcessCommand("sc.exe") { Arguments = args },
                -1,
                "",
                ex.Message,
                Started: false,
                TimedOut: false,
                Canceled: false,
                StartError: ex.Message);
        }
    }

    private static AdministrativeMutationResult? ValidateService(
        ServiceEntry entry,
        string operation)
    {
        if (string.IsNullOrWhiteSpace(entry.Name))
            return AdministrativeMutationPolicy.Unsupported(
                operation,
                entry.Name,
                "The service has no stable service name.");
        if (!SafetyGuard.IsServiceSafeToModify(entry.Name))
            return AdministrativeMutationPolicy.Skipped(
                operation,
                entry.Name,
                "Present",
                "Protected Windows service.");
        // Read live, not from the entry: a caller can build one with only a name.
        var perUser = LivePerUserRefusal(entry.Name);
        if (perUser.Length > 0)
            return AdministrativeMutationPolicy.Skipped(operation, entry.Name, "Present", perUser);
        return null;
    }

    private static string LivePerUserRefusal(string serviceName)
    {
        try
        {
            using var key = global::Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Services\{serviceName}");
            if (key?.GetValue("Type") is not int type || (type & UserServiceFlag) == 0) return "";
            if (IsPerUserInstance(type)) return PerUserRefusal(type, SignatureStatus.Unknown, "");
            var image = StripServiceArguments(key.GetValue("ImagePath")?.ToString() ?? "");
            var signature = image.Length > 0 && File.Exists(image)
                ? DigitalSignatureInspector.Inspect(image)
                : SignatureInfo.Missing;
            return PerUserRefusal(type, signature.Status, signature.Subject ?? "");
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return "";
        }
    }

    private static string EscapeSc(string value) =>
        value.Replace("\r", "").Replace("\n", "").Replace("'", "''");

    /// <summary>
    /// Returns true only when we are *confident* the ImagePath points to a
    /// non-existent executable. False positives here are dangerous: flagging a
    /// legitimate system service as orphaned invites the user to delete it.
    /// We therefore resolve \SystemRoot\ and relative `system32\...` paths
    /// before the existence check, and err on the side of "not orphaned" when
    /// the path is ambiguous.
    /// </summary>
    private static bool IsOrphanedService(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return false;

        var path = StripArguments(imagePath).Trim();
        if (string.IsNullOrEmpty(path)) return false;

        path = ResolveNtPath(path);
        path = Environment.ExpandEnvironmentVariables(path);

        // Shared hosts and anything under %SystemRoot% are never considered orphaned.
        var lower = path.ToLowerInvariant();
        if (lower.Contains("svchost.exe") ||
            lower.StartsWith(SystemRoot.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase))
            return false;

        // Only flag fully-qualified paths we can actually check.
        if (!Path.IsPathRooted(path)) return false;

        return !File.Exists(path);
    }

    private static string StripArguments(string imagePath)
    {
        var trimmed = imagePath.Trim();
        if (trimmed.StartsWith('"'))
        {
            var end = trimmed.IndexOf('"', 1);
            return end > 0 ? trimmed[1..end] : trimmed;
        }

        // Unquoted: truncate at first ".exe" occurrence so `cmd args` don't
        // confuse File.Exists. This is the common Windows pattern.
        var exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0) return trimmed[..(exeIdx + 4)];

        var space = trimmed.IndexOf(' ');
        return space > 0 ? trimmed[..space] : trimmed;
    }

    /// <summary>
    /// Resolve NT-style paths the Service Control Manager writes, e.g.
    /// "\SystemRoot\System32\foo.exe" or "system32\foo.exe".
    /// </summary>
    private static string ResolveNtPath(string path)
    {
        if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(SystemRoot, path[@"\SystemRoot\".Length..]);

        if (path.StartsWith(@"\??\", StringComparison.Ordinal))
            return path[4..];

        // SCM also accepts drivers as plain "system32\foo.sys" (relative to SystemRoot).
        if (!Path.IsPathRooted(path) &&
            (path.StartsWith("system32", StringComparison.OrdinalIgnoreCase) ||
             path.StartsWith("syswow64", StringComparison.OrdinalIgnoreCase)))
        {
            return Path.Combine(SystemRoot, path);
        }

        return path;
    }
}
