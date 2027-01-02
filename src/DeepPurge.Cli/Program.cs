// Local alias avoids the name collision between the in-project
// DeepPurge.Core.Diagnostics namespace and the global-usinged
// System.Diagnostics — the shorter "Diagnostics." prefix resolves
// ambiguously when both are in scope.
using DpDiag = DeepPurge.Core.Diagnostics;

using DeepPurge.Core.App;
using DeepPurge.Core.Cleaning;
using DeepPurge.Core.Data;
using DeepPurge.Core.Export;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Drivers;
using DeepPurge.Core.Firewall;
using DeepPurge.Core.FileSystem;
using DeepPurge.Core.InstallMonitor;
using DeepPurge.Core.Models;
using DeepPurge.Core.Privacy;
using DeepPurge.Core.Packages;
using DeepPurge.Core.Registry;
using DeepPurge.Core.Repair;
using DeepPurge.Core.Safety;
using DeepPurge.Core.Schedule;
using DeepPurge.Core.Shell;
using DeepPurge.Core.Shortcuts;
using DeepPurge.Core.Startup;
using DeepPurge.Core.Uninstall;
using DeepPurge.Core.Updates;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeepPurge.Cli;

/// <summary>
/// Headless entry point — exposes every long-running DeepPurge workflow
/// for scripting / SCCM / Intune / Task Scheduler use.
///
/// Exit codes follow BCU convention:
///   0    = success
///   1    = general failure
///   2    = bad argument
///   13   = access denied
///   1223 = user cancelled (CTRL_C / uninstaller returned 1223)
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] rawArgs)
    {
        NativeLibraryGuard.RestrictDllSearchPath();
        var natives = NativeLibraryGuard.VerifyAndPreload();
        if (natives.ManifestPresent && !natives.Verified)
        {
            Console.Error.WriteLine($"DeepPurgeCli stopped before loading its native DLLs: {natives.Message}");
            return 1;
        }

        // Scheduled jobs from a portable install start in its Data folder and
        // pass this flag, since the protected CLI copy has no marker beside it.
        if (rawArgs.Contains(ScheduleManager.PortableDataFlag, StringComparer.OrdinalIgnoreCase))
        {
            rawArgs = rawArgs
                .Where(a => !a.Equals(ScheduleManager.PortableDataFlag, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            try { DataPaths.UsePortableDataFolder(Environment.CurrentDirectory); }
            catch (Exception ex) { return Fail(ex.Message); }
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        try
        {
            if (rawArgs.Length == 0 || IsHelp(rawArgs[0])) { PrintHelp(); return 0; }
            var cmd = rawArgs[0].ToLowerInvariant();
            if (rawArgs.Skip(1).Any(a => a is "--help" or "-h" or "/?")) { PrintHelp(); return 0; }
            var args = ParsedArgs.From(rawArgs.Skip(1).ToArray());
            if (args.Errors.Count > 0)
            {
                foreach (var error in args.Errors) Console.Error.WriteLine(error);
                Console.Error.WriteLine("Run 'deeppurgecli --help' for the options each command takes.");
                return 2;
            }

            if (!SettingsIndependentCommands.Contains(cmd) && !args.HasFlag("dry-run") && AppSettings.IsUnreadable)
                return RefuseForUnreadableSettings();

            return cmd switch
            {
                "version"         => CmdVersion(),
                "portable"        => CmdPortable(args),
                "list"            => await CmdListAsync(args, cts.Token),
                "export"          => await CmdExportAsync(args, cts.Token),
                "clean"           => await CmdCleanAsync(args, cts.Token),
                "health"          => await CmdHealthAsync(args, cts.Token),
                "slim"            => await CmdSlimAsync(args, cts.Token),
                "uninstall"       => await CmdUninstallAsync(args, cts.Token),
                "repair"          => await CmdRepairAsync(args, cts.Token),
                "drivers"         => await CmdDriversAsync(args, cts.Token),
                "startup-impact"  => CmdStartupImpact(args),
                "shortcuts"       => CmdShortcuts(args),
                "duplicates"      => await CmdDuplicatesAsync(args, cts.Token),
                "snapshot"        => await CmdSnapshotAsync(args, cts.Token),
                "winapp2"         => await CmdWinapp2Async(args, cts.Token),
                "schedule"        => CmdSchedule(args),
                "orphans"         => CmdOrphans(args),
                "check-update"    => await CmdCheckUpdateAsync(cts.Token),
                "detection-script"=> CmdDetectionScript(args),
                "doctor"          => CmdDoctor(),
                "register-shell"  => CmdRegisterShell(),
                "unregister-shell"=> CmdUnregisterShell(),
                "teardown"        => CmdTeardown(args),
                "cleaners"        => CmdCleaners(args),
                "settings"        => CmdSettings(args),
                "update-winapp2"  => await CmdUpdateWinapp2Async(args, cts.Token),
                "restore"         => CmdRestore(args),
                "note"            => CmdNote(args),
                "support-bundle"  => CmdSupportBundle(args),
                "verify-checksum" => await CmdVerifyChecksumAsync(cts.Token),
                _ => Fail($"Unknown command: {cmd}. Run 'deeppurgecli --help' for usage."),
            };
        }
        catch (OperationCanceledException) { return 1223; }
        catch (UnauthorizedAccessException ex) { Console.Error.WriteLine($"access denied: {ex.Message}"); return 13; }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex.GetType().Name}: {ex.Message}");
            Log.Error("CLI unhandled", ex);
            return 1;
        }
    }

    // Commands that change nothing on the system, plus the ones that repair
    // or recover (settings, restore). Everything else needs readable settings,
    // because the user's exclusions and cookie whitelist live there.
    private static readonly HashSet<string> SettingsIndependentCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "version", "portable", "list", "export", "health", "startup-impact", "check-update",
        "detection-script", "doctor", "settings", "restore", "support-bundle", "verify-checksum", "teardown",
    };

    private static int RefuseForUnreadableSettings()
    {
        Console.Error.WriteLine($"refused: {AppSettings.UnreadableRefusal}");
        Console.Error.WriteLine($"  reason: {AppSettings.UnreadableReason}");
        if (!string.IsNullOrEmpty(AppSettings.UnreadableCopyPath))
            Console.Error.WriteLine($"  a copy of the file was kept at {AppSettings.UnreadableCopyPath}");
        Console.Error.WriteLine("  fix: deeppurgecli settings reset, or deeppurgecli settings import <backup.json>");
        return 1;
    }

    // ═══════════════════════════════════════════════════════
    //  COMMANDS
    // ═══════════════════════════════════════════════════════

    private static int CmdVersion()
    {
        var asm = typeof(Program).Assembly.GetName().Version ?? new Version(0, 9, 1);
        Console.WriteLine($"DeepPurge CLI v{asm.ToString(3)}");
        Console.WriteLine(DataPaths.IsPortable ? "[portable mode]" : "[installed mode]");
        Console.WriteLine($"Data:     {DataPaths.Root}");
        Console.WriteLine($"Backups:  {DataPaths.Backups}");
        return 0;
    }

    private static int CmdPortable(ParsedArgs a)
    {
        if (a.HasFlag("enable"))
        {
            if (!DataPaths.TryEnablePortable(out var err))
            {
                Console.Error.WriteLine($"Cannot create portable marker: {err}");
                return 13;
            }
            Console.WriteLine("Portable mode enabled. Restart DeepPurge to pick up the marker.");
            return 0;
        }
        Console.WriteLine(DataPaths.IsPortable ? "Portable: ON" : "Portable: OFF");
        return 0;
    }

    private static async Task<List<InstalledProgram>> LoadProgramsAsync(ParsedArgs a, CancellationToken ct)
    {
        var items = await Task.Run(() => InstalledProgramScanner.GetAllInstalledPrograms(), ct);
        if (!a.HasFlag("registry-only"))
            await PackageManagerScanner.EnrichAsync(items, ct);
        PrefetchScanner.EnrichWithLastUsed(items);
        return items.OrderBy(p => p.DisplayName).ToList();
    }

    private const string ExportUsage =
        "usage: deeppurgecli export [<path>] [--format csv|html|json|cyclonedx] [--registry-only]";

    private static async Task<int> CmdExportAsync(ParsedArgs a, CancellationToken ct)
    {
        var rawPath = a.Positional.ElementAtOrDefault(0);
        var formatName = a.GetOption("format");
        ProgramExportFormat format;
        if (formatName == null)
        {
            if (rawPath == null) return Fail(ExportUsage);
            format = ProgramExporter.FormatFromPath(rawPath);
        }
        else
        {
            switch (formatName.ToLowerInvariant())
            {
                case "csv": format = ProgramExportFormat.Csv; break;
                case "html": format = ProgramExportFormat.Html; break;
                case "json": format = ProgramExportFormat.Json; break;
                case "cyclonedx" or "cdx": format = ProgramExportFormat.CycloneDx; break;
                default: return Fail($"Unknown export format '{formatName}'. {ExportUsage}");
            }
        }

        string? path = null;
        if (rawPath != null)
        {
            path = ValidateExportPath(rawPath);
            if (path == null) return 2;
        }
        else if (format != ProgramExportFormat.CycloneDx)
        {
            return Fail($"Give a file path. Only --format cyclonedx can go to standard output. {ExportUsage}");
        }

        var programs = await LoadProgramsAsync(a, ct);
        if (path == null)
        {
            Console.WriteLine(ProgramExporter.BuildCycloneDx(programs, DateTimeOffset.UtcNow, Guid.NewGuid()));
            return 0;
        }
        ProgramExporter.Export(programs, path, format);
        Console.Error.WriteLine($"Exported {programs.Count} programs to {path}");
        return 0;
    }

    private static async Task<int> CmdListAsync(ParsedArgs a, CancellationToken ct)
    {
        var sorted = await LoadProgramsAsync(a, ct);

        if (a.HasFlag("json"))
        {
            var notes = AppSettings.Current.ProgramNotes;
            WriteJson(sorted.Select(p => new {
                p.DisplayName, p.DisplayVersion, p.Publisher,
                Source = p.SourceDisplay, p.PackageId, p.LastUsedDisplay,
                p.InstallDate, p.EstimatedSizeKB, p.InstallLocation,
                p.SignatureDisplay,
                Capability = p.CapabilityDisplay,
                p.RemovalSourceIdentity,
                p.UninstallerExecutablePath,
                p.UninstallerArguments,
                p.UninstallerOwner,
                p.UninstallerPublisher,
                p.UninstallerRisk,
                ActionTrust = p.ActionTrustDisplay,
                p.RemovalSupported,
                p.RemovalStatus,
                Flags = p.FlagsDisplay,
                p.IsSuspectedBundleware,
                p.OemBloatScore,
                p.OemBloatReason,
                Note = notes.TryGetValue(p.DisplayName ?? "", out var n) ? n : null,
            }));
            return 0;
        }

        foreach (var p in sorted)
        {
            var source = p.SourceDisplay;
            var pkgId = !string.IsNullOrEmpty(p.PackageId) ? $"\t{p.PackageId}" : "";
            var lastUsed = !string.IsNullOrEmpty(p.LastUsedDisplay) ? $"\t{p.LastUsedDisplay}" : "";
            var flags = !string.IsNullOrEmpty(p.FlagsDisplay) ? $"\t{p.FlagsDisplay}" : "";
            Console.WriteLine($"{p.DisplayName}\t{p.DisplayVersion}\t{p.Publisher}\t{source}\t{p.CapabilityDisplay}\t{p.RemovalStatus}{pkgId}{lastUsed}{flags}");
        }
        Console.WriteLine($"# {sorted.Count} programs");
        return 0;
    }

    private static async Task<int> CmdHealthAsync(ParsedArgs a, CancellationToken ct)
    {
        var report = await HealthScorer.AssessAsync(ct);
        if (a.HasFlag("json"))
        {
            WriteJson(new
            {
                report.OverallScore,
                report.Grade,
                Trend = report.Trend.ToString(),
                Status = report.StatusDisplay,
                report.IsDegraded,
                DurationMs = report.Duration.TotalMilliseconds,
                Categories = report.Categories,
                FailedSources = report.FailedSources,
                report.Warnings,
            });
            return 0;
        }

        Console.WriteLine($"Health: {report.Grade} ({report.OverallScore}/100) — {report.StatusDisplay}");
        if (report.Trend != HealthTrend.Unknown)
            Console.WriteLine($"Trend:  {report.Trend}");
        foreach (var category in report.Categories)
            Console.WriteLine($"{category.Category,-18} {category.Score,3}/100  {category.Summary}  [{category.Action}]");
        foreach (var issue in report.FailedSources ?? Array.Empty<ScanIssue>())
            Console.Error.WriteLine($"warning: {issue.Source}: {issue.Message}");
        return 0;
    }

    private static async Task<int> CmdSlimAsync(ParsedArgs a, CancellationToken ct)
    {
        var components = await Task.Run(() => SystemSlimmer.Scan(), ct);
        var delete = a.HasFlag("delete");

        if (!delete)
        {
            if (a.HasFlag("json"))
            {
                WriteJson(components.Select(component => new
                {
                    component.Name,
                    component.Description,
                    component.Category,
                    component.Path,
                    component.SizeBytes,
                    component.IsSelected,
                    component.IsReportOnly,
                }));
                return 0;
            }

            foreach (var component in components)
                Console.WriteLine($"[{(component.IsReportOnly ? "report  " : "review  ")}] {component.Category,-10} {FormatBytes(component.SizeBytes),10}  {component.Name}  {component.Path}");
            Console.WriteLine($"# {components.Count(c => c.CanRemove)} removable component(s), {FormatBytes(components.Where(c => c.CanRemove).Sum(c => c.SizeBytes))} in files older than {SystemSlimmer.MinAgeDays} days");
            Console.WriteLine("Scan only. Pass --delete --component \"Name\" (comma-separated for several) to remove; add --dry-run to preview.");
            return 0;
        }

        var dryRun = a.HasFlag("dry-run");
        if (!dryRun && !AppSettings.Current.ExpertMode)
            return Fail("slim --delete removes Windows files and needs Expert mode. Turn it on in the GUI's Settings, or preview with --dry-run.");

        var wanted = (a.GetOption("component") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0)
            return Fail("slim --delete needs --component \"Name\" (see 'slim' for the names). Nothing is removed by default.");
        var unknown = wanted.Where(w => !components.Any(c => c.Name.Equals(w, StringComparison.OrdinalIgnoreCase))).ToList();
        if (unknown.Count > 0)
            return Fail($"unknown or empty component: {string.Join(", ", unknown)}");
        foreach (var component in components)
            component.IsSelected = wanted.Contains(component.Name);
        var reportOnly = components.Where(c => c.IsReportOnly && wanted.Contains(c.Name)).Select(c => c.Name).ToList();
        if (reportOnly.Count > 0)
            return Fail($"report-only component can't be removed: {string.Join(", ", reportOnly)}");

        var options = new DeleteOptions(
            DryRun: dryRun,
            SecureDelete: false,
            UseRecycleBin: true);
        var summary = await Task.Run(
            () => SystemSlimmer.Delete(components, options, ProgressSink("slim"), ct),
            ct);

        if (a.HasFlag("json"))
        {
            WriteJson(summary);
        }
        else
        {
            Console.WriteLine($"{(options.DryRun ? "Would free" : "Freed")} {FormatBytes(summary.BytesFreed)} " +
                              $"({summary.ItemsDeleted} {(options.DryRun ? "planned" : "confirmed")}, " +
                              $"{summary.ItemsSkipped} skipped, {summary.ItemsFailed} failed)");
            foreach (var reason in summary.SkippedReasons.Distinct().Take(10))
                Console.Error.WriteLine($"  skipped: {reason}");
        }

        return summary.HasFailures || summary.ItemsSkipped > 0 ? 1 : 0;
    }

    private sealed record CleanCategoryResult(
        string Category,
        long BytesFreed,
        int ItemsDeleted,
        int ItemsSkipped,
        int ItemsConfirmed,
        int ItemsPreviewed,
        int ItemsFailed,
        IReadOnlyList<string> SkippedReasons,
        IReadOnlyList<DeletionResult> Results);

    private static async Task<int> CmdCleanAsync(ParsedArgs a, CancellationToken ct)
    {
        bool dryRun = a.HasFlag("dry-run");
        // With --json, stdout carries only the JSON document; progress text goes to stderr.
        var say = a.HasFlag("json") ? Console.Error : Console.Out;
        bool secure = a.HasFlag("secure");
        int? minAgeOverride = null;
        if (a.GetOption("min-age") is { } minAgeText)
        {
            if (!int.TryParse(minAgeText, out var parsedAge) || parsedAge < 0 || parsedAge > 36500)
            {
                Console.Error.WriteLine($"--min-age must be a whole number of days from 0 to 36500, not '{minAgeText}'.");
                return 2;
            }
            minAgeOverride = parsedAge;
        }
        var categories = a.Positional.Count > 0 ? a.Positional : new List<string> { "junk", "evidence" };

        var keepCookies = a.GetOption("keep-cookies");
        if (!string.IsNullOrEmpty(keepCookies))
        {
            var domains = keepCookies.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            AppSettings.Current.CookieWhitelist = domains.ToList();
        }

        var opt = new DeleteOptions(DryRun: dryRun, SecureDelete: secure, UseRecycleBin: !secure, MinAgeDays: minAgeOverride ?? 0);
        long total = 0;
        int skippedTotal = 0;
        var results = new List<CleanCategoryResult>();
        foreach (var cat in categories)
        {
            ct.ThrowIfCancellationRequested();
            say.WriteLine($"[{cat}] scanning...");
            // Without --min-age, junk and evidence keep the age limits saved in Settings.
            var catOpt = opt with { MinAgeDays = minAgeOverride ?? DeleteOptions.SettingsAgeFor(cat) };
            DeleteSummary summary;
            switch (cat.ToLowerInvariant())
            {
                case "junk":
                {
                    var scan = await Task.Run(() => JunkFilesCleaner.ScanForJunk(), ct);
                    foreach (var c in scan)
                    {
                        // Opt-in categories (cached installer packages) are only
                        // moved when someone ticks them in the Junk Cleaner.
                        c.IsSelected = !c.IsOptIn;
                        if (c.IsOptIn && c.CanSelect && c.Files.Count > 0)
                            say.WriteLine($"[junk] {c.Name}: {c.Files.Count} left alone. Tick them in the Junk Cleaner to move them to the backup.");
                    }
                    summary = await Task.Run(() => JunkFilesCleaner.DeleteJunkSafe(scan, catOpt, ProgressSink("junk"), ct), ct);
                    break;
                }
                case "evidence":
                {
                    var cats = await Task.Run(() => EvidenceRemover.ScanAllTraces(), ct);
                    foreach (var c in cats) c.IsSelected = true;
                    summary = await Task.Run(() => EvidenceRemover.CleanTracesSafe(cats, catOpt, ProgressSink("evidence"), ct), ct);
                    break;
                }
                case "dev":
                {
                    var root = a.GetOption("path") ?? UserIdentity.RealProfilePath;
                    var devDirs = await Task.Run(() => DeepPurge.Core.FileSystem.DevDirectoryScanner.Scan(root, ct), ct);
                    foreach (var d in devDirs) say.WriteLine($"  {d.Type,-16} {FormatBytes(d.SizeBytes),10}  {d.Path}");
                    if (!a.HasFlag("delete"))
                    {
                        // Project folders are never removed without an
                        // explicit opt-in, even outside --dry-run.
                        say.WriteLine($"[dev] listed {devDirs.Count} folder(s). Pass --delete to remove them (add --dry-run to preview).");
                        continue;
                    }
                    var chosen = devDirs.Select(d => d with { IsSelected = true }).ToList();
                    summary = await Task.Run(() => DeepPurge.Core.FileSystem.DevDirectoryScanner.Delete(chosen, opt, ProgressSink("dev"), ct), ct);
                    break;
                }
                default:
                    Console.Error.WriteLine($"unknown category: {cat} (expected junk | evidence | dev)");
                    return 2;
            }
            say.WriteLine();
            say.WriteLine($"[{cat}] {(dryRun ? "would free" : "freed")} {FormatBytes(summary.BytesFreed)} " +
                              $"({summary.ItemsDeleted} {(dryRun ? "planned" : "confirmed")}, " +
                              $"{summary.ItemsSkipped} skipped, {summary.ItemsFailed} failed)");
            foreach (var reason in summary.SkippedReasons.Take(10))
                Console.Error.WriteLine($"  skipped: {reason}");

            results.Add(new CleanCategoryResult(
                cat,
                summary.BytesFreed,
                summary.ItemsDeleted,
                summary.ItemsSkipped,
                summary.ItemsConfirmed,
                summary.ItemsPreviewed,
                summary.ItemsFailed,
                summary.SkippedReasons,
                summary.Results));
            total += summary.BytesFreed;
            skippedTotal += summary.ItemsSkipped;
        }
        if (a.HasFlag("json"))
        {
            WriteJson(new { total, categories = results, dryRun });
        }
        else
        {
            say.WriteLine($"Total: {FormatBytes(total)} {(dryRun ? "(dry-run)" : "")}" + (skippedTotal > 0 ? $" | {skippedTotal} skipped" : ""));
        }
        if (!dryRun && total > 0)
            DeepPurge.Core.Diagnostics.ActivityLog.Record(
                "CLI Clean",
                $"{categories.Count} categories" + (skippedTotal > 0 ? $"; {skippedTotal} skipped" : ""),
                total,
                categories.Count);
        // Scheduled jobs run this command, so retention keeps up without the GUI.
        if (!dryRun)
            DeepPurge.Core.Diagnostics.PrivacyMaintenance.ApplyAutomatic("after clean");
        return results.Any(r => r.ItemsFailed > 0) ? 1 : 0;
    }

    private static async Task<int> CmdUninstallAsync(ParsedArgs a, CancellationToken ct)
    {
        if (a.Positional.Count == 0) return Fail("usage: deeppurgecli uninstall <name-or-id> [--silent] [--dry-run] [--timeout <minutes>]");
        bool silent = a.HasFlag("silent");
        bool dryRun = a.HasFlag("dry-run");
        var nameArg = a.Positional[0];
        var timeoutStr = a.GetOption("timeout");
        if (timeoutStr != null)
        {
            if (!int.TryParse(timeoutStr, out var mins) || mins <= 0 || mins > 1440)
                return Fail($"--timeout must be a whole number of minutes from 1 to 1440, not '{timeoutStr}'.");
            UninstallEngine.UninstallerTimeout = TimeSpan.FromMinutes(mins);
        }

        var items = await Task.Run(() => InstalledProgramScanner.GetAllInstalledPrograms(), ct);
        await PackageManagerScanner.EnrichAsync(items, ct);
        // The most specific identity wins: registry path, then key name, then
        // package ID, then display name. Two programs on one tier is ambiguous.
        var tiers = new Func<InstalledProgram, string>[]
        {
            p => p.RegistryPath, p => p.RegistryKeyName, p => p.PackageId, p => p.DisplayName,
        };
        List<InstalledProgram> matches = new();
        foreach (var identity in tiers)
        {
            matches = items.Where(p => string.Equals(identity(p), nameArg, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count > 0) break;
        }
        if (matches.Count == 0) return Fail($"program not found: {nameArg}");
        if (matches.Count > 1)
        {
            Console.Error.WriteLine($"'{nameArg}' matches {matches.Count} programs. Pass one of these registry paths instead:");
            foreach (var m in matches)
                Console.Error.WriteLine($"  {m.RegistryPath}  ({m.DisplayName} {m.DisplayVersion}, {m.Publisher})");
            return 2;
        }
        var match = matches[0];

        var engine = new UninstallEngine();
        engine.StatusChanged += s => Console.Error.WriteLine($"[status] {s}");
        RemovalCapabilityInspector.Populate(match, silent);
        if (match.IsSecurityProduct)
        {
            Console.Error.WriteLine($"{match.DisplayName}: {UninstallEngine.SecurityProductSkipReason}");
            return 1;
        }
        var elevation = dryRun ? string.Empty : UninstallEngine.ElevationPreflight(match);
        if (elevation.Length > 0)
        {
            Console.Error.WriteLine(elevation);
            return 13;
        }
        Console.WriteLine($"[capability] {match.CapabilityDisplay} source={match.RemovalSourceIdentity} status={match.RemovalStatus}");
        Console.WriteLine($"[action] exe={match.UninstallerExecutablePath} args={match.UninstallerArguments}");
        Console.WriteLine($"[trust] signature={match.UninstallerTrust.SignatureDisplay} owner={match.UninstallerOwner} publisher={match.UninstallerPublisher} risk={match.UninstallerRisk}");
        Console.WriteLine(dryRun ? $"Previewing uninstall for {match.DisplayName}..." : $"Uninstalling {match.DisplayName}...");
        var result = await engine.UninstallAsync(
            match,
            DeepPurge.Core.Models.ScanMode.Moderate,
            silent: silent,
            dryRun: dryRun,
            ct: ct);
        Console.WriteLine($"[exit={result.ExitCode}] success={result.Success} outcome={result.Outcome} capability={result.Capability}");
        Console.WriteLine($"[trust] {result.TrustFacts.ReviewDisplay}");
        if (!string.IsNullOrWhiteSpace(result.CapabilityReason))
            Console.WriteLine($"[capability] {result.CapabilityReason}");
        if (!string.IsNullOrWhiteSpace(result.FailureExplanation))
            Console.WriteLine($"[why] {result.FailureExplanation}");
        if (!string.IsNullOrWhiteSpace(result.Output)) Console.WriteLine(result.Output);
        if (result.RestorePoint is { } point) Console.WriteLine($"[restore point] {point.Summary}");
        return result.Success ? 0 : 1;
    }

    private static async Task<int> CmdRepairAsync(ParsedArgs a, CancellationToken ct)
    {
        if (a.Positional.Count == 0) return Fail("usage: deeppurgecli repair <sfc|dism-scan|dism-restore|dism-cleanup|dism-resetbase|chkdsk|fontcache|iconcache>");
        var engine = new WindowsRepairEngine();
        RepairOperation? op = a.Positional[0].ToLowerInvariant() switch
        {
            "sfc"            => RepairOperation.SfcScan,
            "dism-scan"      => RepairOperation.DismScanHealth,
            "dism-restore"   => RepairOperation.DismRestoreHealth,
            "dism-cleanup"   => RepairOperation.DismComponentCleanup,
            "dism-resetbase" => RepairOperation.DismResetBase,
            "chkdsk"         => RepairOperation.ChkDsk,
            "fontcache"      => RepairOperation.RebuildFontCache,
            "iconcache"      => RepairOperation.RebuildIconCache,
            _ => null,
        };
        if (op == null) return Fail($"unknown repair op: {a.Positional[0]}");
        var log = new Progress<string>(Console.WriteLine);
        var r = await engine.RunAsync(op.Value, log, ct: ct);
        Console.WriteLine($"[exit={r.ExitCode}] elapsed {r.Elapsed}");
        return r.Success ? 0 : r.ExitCode;
    }

    private static async Task<int> CmdDriversAsync(ParsedArgs a, CancellationToken ct)
    {
        var scanner = new DriverStoreScanner();
        var rollbackId = a.GetOption("rollback");
        if (!string.IsNullOrWhiteSpace(rollbackId))
        {
            var restored = await scanner.RollbackAsync(rollbackId, ct);
            PrintDriverMutation(restored, a.HasFlag("json"));
            return restored.Outcome == DriverMutationOutcome.Restored ? 0 : 1;
        }

        var pkgs = await scanner.EnumerateAsync(ct);
        var removeName = a.GetOption("remove");
        if (!string.IsNullOrWhiteSpace(removeName))
        {
            var package = pkgs.FirstOrDefault(p =>
                string.Equals(p.PublishedName, removeName, StringComparison.OrdinalIgnoreCase));
            if (package is null)
            {
                Console.Error.WriteLine($"Driver package not found: {removeName}");
                return 1;
            }

            var removed = await scanner.DeleteAsync(
                package,
                force: a.HasFlag("force"),
                dryRun: a.HasFlag("dry-run"),
                uninstallFromDevices: a.HasFlag("uninstall"),
                ct: ct);
            PrintDriverMutation(removed, a.HasFlag("json"));
            return removed.Outcome is DriverMutationOutcome.Deleted or DriverMutationOutcome.Preview
                ? 0
                : 1;
        }

        var oldOnly = a.HasFlag("old");
        var filtered = pkgs.Where(p => !oldOnly || p.IsOldVersion).ToList();

        var exportPath = ValidateExportPath(a.GetOption("export"));
        if (a.GetOption("export") != null && exportPath == null) return 2;
        if (exportPath != null)
        {
            var fmt = ParseExportFormat(a);
            GridExporter.ExportDrivers(filtered, exportPath, fmt);
            Console.WriteLine($"Exported {filtered.Count} drivers to {exportPath}");
            return 0;
        }

        if (a.HasFlag("json"))
        {
            WriteJson(filtered.Select(p => new {
                p.PublishedName, p.DriverPackageId, p.OriginalName, p.ProviderName, p.DriverVersion,
                p.DriverDate, p.SizeBytes, p.IsOldVersion, p.IsProtected,
                p.IsExcluded, p.SafetyReason, Safety = p.SafetyStatus,
                p.LastOperationId, p.BackupDirectory, p.PackageSha256,
                Rollback = p.RollbackStatus
            }));
            return 0;
        }

        foreach (var p in filtered)
        {
            var tag = p.IsOldVersion ? "OLD" : "   ";
            Console.WriteLine($"[{tag}] {p.PublishedName,-12} {p.OriginalName,-28} {p.ProviderName,-22} {p.DriverVersion,-30} {p.SafetyStatus,-10} {FormatBytes(p.SizeBytes)}");
        }
        Console.WriteLine($"# {pkgs.Count(p => p.IsOldVersion)} old / {pkgs.Count} total");
        return 0;
    }

    private static void PrintDriverMutation(DriverMutationResult result, bool json)
    {
        if (json)
        {
            WriteJson(new
            {
                result.OperationId,
                result.PublishedName,
                Outcome = result.Outcome.ToString(),
                result.Reason,
                result.Output,
                result.RebootRequired,
                result.RollbackAvailable,
                result.BackupDirectory,
                result.PackageSha256,
                Artifact = result.Artifact is null ? null : new
                {
                    result.Artifact.InfPath,
                    result.Artifact.InfSha256,
                    result.Artifact.PackageSha256,
                    Files = result.Artifact.Files.Count,
                },
            });
            return;
        }

        Console.WriteLine($"[{result.Outcome}] {result.PublishedName} operation={result.OperationId}");
        if (!string.IsNullOrWhiteSpace(result.Reason))
            Console.WriteLine($"  {result.Reason}");
        if (result.RebootRequired)
            Console.WriteLine("  Restart Windows to finish this driver change.");
        if (!string.IsNullOrWhiteSpace(result.BackupDirectory))
            Console.WriteLine($"  Backup: {result.BackupDirectory}");
        if (!string.IsNullOrWhiteSpace(result.PackageSha256))
            Console.WriteLine($"  Package SHA256: {result.PackageSha256}");
        if (!string.IsNullOrWhiteSpace(result.Output))
            Console.WriteLine(result.Output.Trim());
    }

    private static int CmdStartupImpact(ParsedArgs a)
    {
        var impacts = new StartupImpactCalculator().CalculateForCurrentUser();
        if (impacts.Count == 0)
        {
            Console.Error.WriteLine("No WDI startup traces available.");
            Console.Error.WriteLine("Possible causes: ran without admin, or the system has not booted since WDI was enabled.");
            return 1;
        }
        var sorted = impacts.Values.OrderByDescending(e => (int)e.Impact).ThenByDescending(e => e.DiskBytes).ToList();

        var exportPath = ValidateExportPath(a.GetOption("export"));
        if (a.GetOption("export") != null && exportPath == null) return 2;
        if (exportPath != null)
        {
            GridExporter.ExportStartupImpact(sorted, exportPath, ParseExportFormat(a));
            Console.WriteLine($"Exported {sorted.Count} entries to {exportPath}");
            return 0;
        }

        if (a.HasFlag("json"))
        {
            WriteJson(sorted.Select(e => new {
                e.ProcessName, Impact = e.Impact.ToString(), e.DiskBytes, e.CpuMs
            }));
            return 0;
        }

        foreach (var e in sorted)
            Console.WriteLine($"{e.Impact,-6} {e.ProcessName,-32} disk={FormatBytes(e.DiskBytes)} cpu={e.CpuMs}ms");
        return 0;
    }

    private static int CmdShortcuts(ParsedArgs a)
    {
        var scanner = new ShortcutRepairScanner();
        var shortcuts = scanner.ScanAll();
        var broken = shortcuts.Where(s => s.Status == ShortcutStatus.Broken).ToList();

        var exportPath = ValidateExportPath(a.GetOption("export"));
        if (a.GetOption("export") != null && exportPath == null) return 2;
        if (exportPath != null)
        {
            var exportSet = a.HasFlag("all") ? shortcuts : broken;
            GridExporter.ExportShortcuts(exportSet, exportPath, ParseExportFormat(a));
            Console.WriteLine($"Exported {exportSet.Count} shortcuts to {exportPath}");
            return 0;
        }

        if (a.HasFlag("json"))
        {
            var exportSet = a.HasFlag("all") ? shortcuts : broken;
            WriteJson(exportSet.Select(s => new { s.Path, s.TargetPath, Status = s.Status.ToString(), s.Description }));
            return 0;
        }

        foreach (var s in broken) Console.WriteLine($"BROKEN  {s.Path}  ->  {s.TargetPath}");
        Console.WriteLine($"# {broken.Count} broken of {shortcuts.Count} total");
        if (a.HasFlag("delete") || a.HasFlag("recycle"))
        {
            var dryRun = a.HasFlag("dry-run");
            var removed = scanner.RecycleBroken(broken, dryRun);
            Console.WriteLine(dryRun
                ? $"Dry run: would move {removed} broken shortcut(s) to {RecycleBinRestorer.BinDescription}."
                : $"Moved {removed} broken shortcut(s) to {RecycleBinRestorer.BinDescription}.");
        }
        return 0;
    }

    private static async Task<int> CmdDuplicatesAsync(ParsedArgs a, CancellationToken ct)
    {
        var roots = a.Positional.Count > 0
            ? a.Positional.ToArray()
            : new[] { UserIdentity.RealProfilePath };
        foreach (var root in roots)
        {
            var hidden = DpDiag.MappedDrives.Explain(root);
            if (hidden.Length > 0) Console.Error.WriteLine($"warning: {hidden}");
        }
        var finder = new DuplicateFinder();

        if (a.HasFlag("dirs"))
        {
            var dirGroups = await finder.FindDuplicateDirectoriesAsync(roots, progress: new Progress<string>(Console.Error.WriteLine), ct: ct);
            foreach (var g in dirGroups)
            {
                Console.WriteLine($"[{FormatBytes(g.WastedBytes)} wasted, {g.Paths.Count} copies, {g.FileCount} files @ {FormatBytes(g.TotalSize)}]");
                foreach (var p in g.Paths) Console.WriteLine($"  {p}");
            }
            Console.WriteLine($"# {dirGroups.Count} duplicate directory groups, {FormatBytes(dirGroups.Sum(g => g.WastedBytes))} reclaimable");
            PrintCloudOnly(finder);
            return 0;
        }

        var groups = await finder.FindAsync(roots, progress: new Progress<string>(Console.Error.WriteLine), ct: ct);

        if (a.HasFlag("delete"))
        {
            var referenceFolder = a.GetOption("reference-folder");
            if (string.IsNullOrWhiteSpace(referenceFolder))
                return Fail("duplicates --delete requires --reference-folder <absolute-folder> or an explicit keeper policy in the GUI");
            if (!Path.IsPathFullyQualified(referenceFolder) || !Directory.Exists(referenceFolder))
                return Fail($"reference folder not found or not absolute: {referenceFolder}");
            if (SafetyGuard.IsReparsePoint(referenceFolder))
                return Fail("reference folder cannot be a reparse point");

            var policy = new DuplicateKeeperPolicy(referenceFolder);
            var options = new DeleteOptions(
                DryRun: a.HasFlag("dry-run"),
                SecureDelete: a.HasFlag("secure"),
                UseRecycleBin: !a.HasFlag("secure") && !a.HasFlag("permanent"));
            var summary = finder.DeleteDuplicatesDetailed(
                groups,
                options,
                policy,
                progress: new Progress<DeleteProgress>(p =>
                    Console.Error.WriteLine($"[{p.ItemsProcessed}/{p.ItemsTotal}] {p.CurrentItem}")),
                ct: ct);
            Console.WriteLine($"{(options.DryRun ? "Would delete" : "Deleted")} {summary.ItemsDeleted} duplicate file(s), {summary.ItemsSkipped} skipped, {summary.ItemsFailed} failed");
            foreach (var reason in summary.SkippedReasons.Distinct().Take(10))
                Console.Error.WriteLine($"  skipped: {reason}");
            return summary.ItemsSkipped > 0 || summary.ItemsFailed > 0 ? 1 : 0;
        }

        var exportPath = ValidateExportPath(a.GetOption("export"));
        if (a.GetOption("export") != null && exportPath == null) return 2;
        if (exportPath != null)
        {
            GridExporter.ExportDuplicates(groups, exportPath, ParseExportFormat(a));
            Console.WriteLine($"Exported {groups.Count} groups to {exportPath}");
            return 0;
        }

        foreach (var g in groups)
        {
            Console.WriteLine($"[{FormatBytes(g.WastedBytes)} wasted, {g.Paths.Count} copies @ {FormatBytes(g.FileSize)}]");
            foreach (var p in g.Paths) Console.WriteLine($"  {p}");
        }
        Console.WriteLine($"# {groups.Count} duplicate groups, {FormatBytes(groups.Sum(g => g.WastedBytes))} reclaimable");
        PrintCloudOnly(finder);
        return 0;
    }

    private static void PrintCloudOnly(DuplicateFinder finder)
    {
        var cloudOnly = finder.CloudOnlySkipped;
        if (cloudOnly.Count == 0) return;
        Console.WriteLine($"# {cloudOnly.Count} cloud-only file(s) not checked, so nothing was downloaded:");
        foreach (var path in cloudOnly) Console.WriteLine($"  not checked (cloud-only): {path}");
    }

    private static async Task<int> CmdSnapshotAsync(ParsedArgs a, CancellationToken ct)
    {
        if (a.Positional.Count == 0) return Fail("usage: deeppurgecli snapshot <trace> <name> <installer> [--args \"...\"]");
        if (!a.Positional[0].Equals("trace", StringComparison.OrdinalIgnoreCase))
            return Fail("snapshot: only 'trace' subcommand supported today");
        if (a.Positional.Count < 3) return Fail("snapshot trace: need <name> and <installer>");

        var name = a.Positional[1];
        var installer = a.Positional[2];
        var extraArgs = a.GetOption("args");

        var engine = new InstallSnapshotEngine();
        var useV2 = !a.HasFlag("legacy") && UsnJournalReader.IsSupported(Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)) ?? @"C:\");
        if (useV2) Console.WriteLine("[diagnostic mode: pre/post snapshot is authoritative; USN/Sysmon evidence is non-replayable]");
        var delta = useV2
            ? await engine.TraceInstallV2Async(name, installer, extraArgs, ct)
            : await engine.TraceInstallAsync(name, installer, extraArgs, ct);
        if (a.HasFlag("json"))
        {
            var manifest = engine.LoadInstallManifest(name);
            WriteJson(new {
                delta.IsUpgrade,
                TraceMode = manifest?.TraceMode.ToString() ?? "Unknown",
                ReplayEligible = manifest?.ReplayEligible ?? false,
                ReplayEligibilityReason = manifest?.ReplayEligibilityReason ?? "No manifest",
                Diagnostics = manifest?.Diagnostics,
                AddedFiles = delta.AddedFiles.Select(f => new { f.Path, f.SizeBytes }),
                delta.AddedRegistryKeys, delta.RemovedFiles, delta.RemovedRegistryKeys,
                delta.TotalAddedBytes,
            });
            return 0;
        }

        var savedManifest = engine.LoadInstallManifest(name);
        if (savedManifest?.Diagnostics.Warnings.Count > 0)
            Console.WriteLine($"Diagnostics: {string.Join(" | ", savedManifest.Diagnostics.Warnings)}");
        Console.WriteLine($"Replay eligible: {savedManifest?.ReplayEligible == true}");

        if (delta.IsUpgrade) Console.WriteLine("[upgrade detected — showing diff against prior version]");
        Console.WriteLine($"Added files:      {delta.AddedFiles.Count,5} ({FormatBytes(delta.TotalAddedBytes)})");
        Console.WriteLine($"Added regkeys:    {delta.AddedRegistryKeys.Count,5}");
        Console.WriteLine($"Removed files:    {delta.RemovedFiles.Count,5}");
        Console.WriteLine($"Removed regkeys:  {delta.RemovedRegistryKeys.Count,5}");
        return 0;
    }

    private static async Task<int> CmdWinapp2Async(ParsedArgs a, CancellationToken ct)
    {
        if (a.Positional.Count == 0) return Fail("usage: deeppurgecli winapp2 <path-to-winapp2.ini> [--dry-run]");
        var path = a.Positional[0];
        var dryRun = a.HasFlag("dry-run");
        if (!File.Exists(path)) return Fail($"not found: {path}");

        Winapp2LoadResult load;
        try { load = Winapp2Updater.LoadEntries(path); }
        catch (Exception ex) { return Fail($"could not read {path}: {ex.Message}"); }
        Console.WriteLine($"Loaded {load.Entries.Count} entries from {path} ({Winapp2Updater.Describe(load.Integrity)})");
        if (UserIdentity.IsProcessElevated && !load.MayRunElevated)
            return Fail(Winapp2Updater.ElevatedRefusal(path, load.Integrity));

        var runner = new Winapp2Runner();
        var summary = await runner.RunAsync(
            load.Entries,
            new DeleteOptions(DryRun: dryRun),
            new Progress<DeleteProgress>(p => Console.Error.Write($"\r{Truncate(p.CurrentItem, 60),-60} ({p.ItemsProcessed}/{p.ItemsTotal})")),
            ct);
        Console.WriteLine();
        Console.WriteLine($"{(dryRun ? "Would free" : "Freed")}: {FormatBytes(summary.BytesFreed)} " +
                          $"({summary.ItemsDeleted} {(dryRun ? "planned" : "confirmed")} entries, " +
                          $"{summary.ItemsSkipped} skipped, {summary.ItemsFailed} failed)");
        return 0;
    }

    private static int CmdSchedule(ParsedArgs a)
    {
        var mgr = new ScheduleManager();
        var sub = a.Positional.ElementAtOrDefault(0)?.ToLowerInvariant() ?? "list";

        switch (sub)
        {
            case "list":
                var jobs = mgr.ListJobs();
                if (a.HasFlag("json")) { WriteJson(jobs); return 0; }
                if (jobs.Count == 0)
                {
                    Console.WriteLine("No DeepPurge scheduled jobs found.");
                    return 0;
                }
                Console.WriteLine($"{"NAME",-28} {"SECURITY",-20} {"RUN LEVEL",-18} ACTION");
                foreach (var job in jobs)
                {
                    Console.WriteLine(
                        $"{Truncate(job.Name, 27),-28} " +
                        $"{job.SecurityStatus,-20} " +
                        $"{job.RunLevel,-18} " +
                        $"{job.ExecutablePath} {job.Arguments}");
                    Console.WriteLine(
                        $"  principal={job.Principal}; logon={job.LogonType}; " +
                        $"task={job.TaskPath}; diagnostic={job.Diagnostic}");
                }
                return 0;

            case "add":
            {
                // deeppurgecli schedule add --name X --freq weekly --time 03:00 --day Mon --args "clean junk evidence"
                var name = a.GetOption("name");
                var freqStr = a.GetOption("freq") ?? "weekly";
                var timeStr = a.GetOption("time");
                var dayStr  = a.GetOption("day");
                var cliArgs = a.GetOption("args") ?? "clean junk evidence";

                if (string.IsNullOrWhiteSpace(name))  return Fail("schedule add: --name is required");
                if (string.IsNullOrWhiteSpace(timeStr)) return Fail("schedule add: --time HH:MM is required");

                var freq = freqStr.Equals("daily",   StringComparison.OrdinalIgnoreCase) ? ScheduleFrequency.Daily :
                           freqStr.Equals("monthly", StringComparison.OrdinalIgnoreCase) ? ScheduleFrequency.Monthly :
                                                                                          ScheduleFrequency.Weekly;

                var tParts = timeStr!.Split(':');
                if (tParts.Length is < 1 or > 2 ||
                    !int.TryParse(tParts[0], out var hh) ||
                    !int.TryParse(tParts.ElementAtOrDefault(1) ?? "0", out var mm))
                    return Fail($"schedule add: bad time '{timeStr}' (expected HH:MM)");

                var dow = DayOfWeek.Monday;
                if (!string.IsNullOrEmpty(dayStr) && !Enum.TryParse(dayStr, true, out dow))
                    return Fail($"schedule add: unknown day '{dayStr}'");

                var cliPath = ResolveCurrentCliPath();
                var ok = mgr.CreateJob(new ScheduleJob(name!, freq, dow, hh, mm, cliArgs), cliPath);
                Console.WriteLine(ok
                    ? $"Scheduled protected task: {name}"
                    : $"Failed to schedule: {mgr.LastError}");
                return ok ? 0 : 1;
            }

            case "remove":
            {
                var name = a.GetOption("name") ?? a.Positional.ElementAtOrDefault(1);
                if (string.IsNullOrWhiteSpace(name)) return Fail("schedule remove: --name or positional name required");
                var ok = mgr.DeleteJob(name!);
                Console.WriteLine(ok ? $"Removed: {name}" : "Failed to remove.");
                return ok ? 0 : 1;
            }

            case "migrate":
            {
                var results = mgr.MigrateLegacyJobs(ResolveCurrentCliPath());
                if (a.HasFlag("json")) { WriteJson(results); }
                else if (results.Count == 0)
                {
                    Console.WriteLine("No legacy DeepPurge wrappers require migration.");
                }
                else
                {
                    foreach (var result in results)
                        Console.WriteLine(
                            $"{(result.Migrated ? "MIGRATED" : "FAILED"),-9} " +
                            $"{result.Name}: {result.Message}");
                }
                return results.All(result => result.Migrated) ? 0 : 1;
            }

            default:
                return Fail("usage: deeppurgecli schedule <list|add|remove|migrate> [--name ...] [--freq ...] [--time HH:MM] [--day Mon] [--args \"...\"]");
        }
    }

    private static string ResolveCurrentCliPath()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            Path.GetFileName(processPath).Equals(
                "DeepPurgeCli.exe",
                StringComparison.OrdinalIgnoreCase) &&
            File.Exists(processPath))
            return Path.GetFullPath(processPath);

        var appHost = Path.Combine(AppContext.BaseDirectory, "DeepPurgeCli.exe");
        if (File.Exists(appHost)) return Path.GetFullPath(appHost);

        throw new InvalidOperationException(
            "DeepPurgeCli.exe could not be resolved. Run the published CLI executable before creating or migrating a schedule.");
    }

    private static int CmdDetectionScript(ParsedArgs a)
    {
        if (a.Positional.Count == 0) return Fail("usage: deeppurgecli detection-script --program \"Program Name\" [--export file.ps1]");
        var nameArg = a.GetOption("program") ?? a.Positional[0];
        var items = InstalledProgramScanner.GetAllInstalledPrograms();
        var match = items.FirstOrDefault(p =>
            string.Equals(p.DisplayName, nameArg, StringComparison.OrdinalIgnoreCase) ||
            (p.DisplayName != null && p.DisplayName.Contains(nameArg, StringComparison.OrdinalIgnoreCase)));
        if (match == null) return Fail($"program not found: {nameArg}");

        var regPath = match.RegistryPath ?? $@"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{match.RegistryKeyName}";
        var version = match.DisplayVersion ?? "1.0";

        var script = $@"# Intune/SCCM detection script for: {match.DisplayName}
# Generated by DeepPurge CLI
# Exit 0 + stdout = detected. Exit 1 + no stdout = not detected.

$regPaths = @(
    'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*'
    'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
    'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*'
)

$app = Get-ItemProperty -Path $regPaths -ErrorAction SilentlyContinue |
       Where-Object {{ $_.DisplayName -eq '{match.DisplayName.Replace("'", "''")}' }}

if ($app) {{
    Write-Output ""Detected: $($app.DisplayName) v$($app.DisplayVersion)""
    exit 0
}} else {{
    exit 1
}}
";
        var exportPath = ValidateExportPath(a.GetOption("export"));
        if (a.GetOption("export") != null && exportPath == null) return 2;
        if (exportPath != null)
        {
            File.WriteAllText(exportPath, script, System.Text.Encoding.UTF8);
            Console.WriteLine($"Detection script written to {exportPath}");
        }
        else
        {
            Console.Write(script);
        }
        return 0;
    }

    private static int CmdDoctor()
    {
        Console.WriteLine("DeepPurge Doctor - environment self-test");
        Console.WriteLine("----------------------------------------");
        var results = DpDiag.SelfTest.RunAll();
        int fails = 0, warns = 0;
        foreach (var r in results)
        {
            var tag = r.Status switch
            {
                DpDiag.SelfTestStatus.Ok   => "[ OK ]",
                DpDiag.SelfTestStatus.Warn => "[WARN]",
                DpDiag.SelfTestStatus.Fail => "[FAIL]",
                _                          => "[skip]",
            };
            if      (r.Status == DpDiag.SelfTestStatus.Fail) fails++;
            else if (r.Status == DpDiag.SelfTestStatus.Warn) warns++;
            Console.WriteLine($"{tag} {r.Check,-20} {r.Detail}");
            if (!string.IsNullOrWhiteSpace(r.Hint) && r.Status != DpDiag.SelfTestStatus.Ok)
                Console.WriteLine($"       -> {r.Hint}");
        }
        Console.WriteLine("----------------------------------------");
        Console.WriteLine($"Summary: {results.Count - fails - warns} ok, {warns} warn, {fails} fail");
        return fails > 0 ? 1 : 0;
    }

    private static int CmdRegisterShell()
    {
        var exePath = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
        if (string.IsNullOrEmpty(exePath)) { Console.Error.WriteLine("Could not determine exe path"); return 1; }
        var guiPath = Path.Combine(Path.GetDirectoryName(exePath)!, "DeepPurge.exe");
        if (!File.Exists(guiPath)) guiPath = exePath;
        if (ShellExtensionRegistrar.Register(guiPath))
        {
            Console.WriteLine($"Shell extension registered: {guiPath}");
            Console.WriteLine("Right-click any .exe and choose 'Uninstall with DeepPurge'.");
            return 0;
        }
        Console.Error.WriteLine("Failed to register shell extension");
        return 1;
    }

    private static int CmdTeardown(ParsedArgs a)
    {
        var dryRun = a.HasFlag("dry-run");
        if (!dryRun && !UserIdentity.IsProcessElevated)
            return Fail("teardown changes scheduled tasks and ProgramData, so run it from an elevated prompt (or add --dry-run to see what it would do).");

        var steps = SelfTeardown.Production.Run(dryRun, a.HasFlag("include-rollback"));
        if (a.HasFlag("json")) { WriteJson(steps); return steps.Any(s => s.Outcome == TeardownOutcome.Failed) ? 1 : 0; }

        if (steps.Count == 0)
            Console.WriteLine("DeepPurge has nothing left on this PC outside its own folder.");
        foreach (var step in steps)
        {
            var label = step.Outcome switch
            {
                TeardownOutcome.WouldRemove => "would remove",
                TeardownOutcome.Removed => "removed",
                TeardownOutcome.Kept => "kept",
                _ => "FAILED",
            };
            Console.WriteLine($"  [{label}] {step.Item}: {step.Detail}");
        }
        Console.WriteLine($"Your settings and logs in {DataPaths.Root} are left alone; delete that folder yourself if you want them gone.");
        return steps.Any(s => s.Outcome == TeardownOutcome.Failed) ? 1 : 0;
    }

    private static int CmdUnregisterShell()
    {
        if (ShellExtensionRegistrar.Unregister())
        {
            Console.WriteLine("Shell extension removed.");
            return 0;
        }
        Console.Error.WriteLine("Failed to unregister shell extension");
        return 1;
    }

    private static int CmdCleaners(ParsedArgs a)
    {
        var sub = a.Positional.Count > 0 ? a.Positional[0].ToLowerInvariant() : "list";
        if (sub == "schema")
        {
            var schema = CleanerDefinitionRunner.GetSchemaJson();
            var exportPath = ValidateExportPath(a.GetOption("export"));
            if (a.GetOption("export") != null && exportPath == null) return 2;
            if (exportPath != null)
            {
                File.WriteAllText(exportPath, schema, System.Text.Encoding.UTF8);
                Console.WriteLine($"Cleaner schema written to {exportPath}");
            }
            else
            {
                Console.WriteLine(schema);
            }
            return 0;
        }

        if (sub == "validate")
        {
            var path = a.Positional.Count > 1 ? a.Positional[1] : null;
            if (string.IsNullOrWhiteSpace(path))
                return Fail("usage: deeppurgecli cleaners validate <file.cleaner.json> [--json]");

            var report = CleanerDefinitionRunner.ValidateFile(path);
            if (a.HasFlag("json")) WriteJson(report);
            else PrintCleanerValidationReport(report);
            return report.IsValid ? 0 : 1;
        }

        if (sub == "approve")
        {
            var path = a.Positional.Count > 1 ? a.Positional[1] : null;
            if (string.IsNullOrWhiteSpace(path))
                return Fail("usage: deeppurgecli cleaners approve <file.cleaner.json|file.signatures.json>");
            try
            {
                var sha = CleanerApprovals.Production.Approve(path);
                Console.WriteLine($"Approved {Path.GetFileName(path)} (sha256 {sha[..12]}) for elevated runs. Any edit needs approving again.");
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
        }

        var reports = CleanerDefinitionRunner.ValidateAll();
        var invalidReports = reports.Where(r => !r.IsValid).ToList();
        // Elevated, only bundled definitions and ones an administrator approved
        // (by exact content) may run; the Cleaners folder is the user's to edit.
        var elevated = UserIdentity.IsProcessElevated;
        var unapproved = elevated
            ? reports.Where(r => r.IsValid && !CleanerDefinitionRunner.MayRunElevated(r)).ToList()
            : new List<CleanerValidationReport>();
        var rules = reports
            .Where(r => r.IsValid && (!elevated || CleanerDefinitionRunner.MayRunElevated(r)))
            .SelectMany(r => r.Rules)
            .ToList();
        var applicable = CleanerDefinitionRunner.FilterApplicable(rules);

        if (invalidReports.Count > 0)
            Console.Error.WriteLine($"{invalidReports.Count} invalid cleaner definition file(s) skipped. Run 'deeppurgecli cleaners validate <file>' for details.");
        foreach (var report in unapproved)
            Console.Error.WriteLine($"{report.FileName} skipped: it isn't approved to run as administrator ({report.TrustDisplay}). Review it, then run 'deeppurgecli cleaners approve \"{report.FilePath}\"'.");

        switch (sub)
        {
            case "list":
                if (applicable.Count == 0) { Console.WriteLine("No applicable custom cleaners found."); return 0; }
                Console.WriteLine($"{"Name",-30} {"Risk",-8} {"Estimate",-14} {"Description",-40} Rules");
                foreach (var r in applicable)
                {
                    var report = FindCleanerReport(reports, r);
                    // Per rule: the report's estimate covers every rule in its file.
                    var (ruleBytes, ruleItems) = CleanerDefinitionRunner.Preview(r);
                    var estimate = $"{ruleItems} / {FormatBytes(ruleBytes)}";
                    Console.WriteLine($"{r.Name,-30} {report?.RiskLabel ?? "Low",-8} {estimate,-14} {r.Description,-40} {r.Files.Count}F/{r.Registry.Count}R");
                }
                Console.WriteLine($"\n# {applicable.Count} applicable cleaners (from {rules.Count} loaded)");
                return 0;

            case "preview":
                foreach (var r in applicable)
                {
                    var (size, count) = CleanerDefinitionRunner.Preview(r);
                    if (count > 0) Console.WriteLine($"{r.Name,-30} {count,6} items  {size / 1024,8} KB");
                }
                return 0;

            case "run":
                if (applicable.Count == 0) { Console.WriteLine("No applicable cleaners."); return 0; }
                bool dryRun = a.HasFlag("dry-run");
                var opt = new DeleteOptions(DryRun: dryRun, SecureDelete: false, UseRecycleBin: !dryRun);
                foreach (var r in applicable)
                {
                    var result = CleanerDefinitionRunner.Execute(r, opt);
                    var verb = dryRun ? "Would clean" : "Cleaned";
                    Console.WriteLine($"{verb} {r.Name}: {result.ItemsDeleted} items, " +
                                      $"{result.BytesFreed / 1024} KB, " +
                                      $"{result.ItemsSkipped} skipped/{result.ItemsFailed} failed");
                }
                return 0;

            default:
                return Fail("usage: deeppurgecli cleaners [list|preview|run [--dry-run]|validate <file.cleaner.json>|approve <file.cleaner.json|file.signatures.json>|schema [--export file.json]]");
        }
    }

    private static CleanerValidationReport? FindCleanerReport(IEnumerable<CleanerValidationReport> reports, CleanerRule rule)
        => reports.FirstOrDefault(r => r.Rules.Contains(rule));

    private static void PrintCleanerValidationReport(CleanerValidationReport report)
    {
        Console.WriteLine($"File:            {report.FilePath}");
        Console.WriteLine($"Schema:          {report.SchemaDisplay} ({report.SchemaId})");
        Console.WriteLine($"Provenance:      {report.ProvenanceDisplay}");
        Console.WriteLine($"Origin:          {report.OriginDisplay}");
        Console.WriteLine($"Trust:           {report.TrustDisplay}");
        Console.WriteLine($"Content SHA256:  {report.HashDisplay}");
        Console.WriteLine($"Last known good: {(string.IsNullOrWhiteSpace(report.LastKnownGoodPath) ? "(none)" : report.LastKnownGoodPath)}");
        Console.WriteLine($"Quarantine:      {(string.IsNullOrWhiteSpace(report.QuarantinePath) ? "(none)" : report.QuarantinePath)}");
        Console.WriteLine($"Status:          {report.Status}");
        Console.WriteLine($"Risk:            {report.RiskLabel}");
        Console.WriteLine($"Rules:           {report.Rules.Count}");
        Console.WriteLine($"Estimate:        {report.EstimatedItems} item(s), {FormatBytes(report.EstimatedBytes)}");
        Console.WriteLine($"Registry scopes: {report.RegistryScopesDisplay}");
        Console.WriteLine($"Targets:         {report.ExpandedTargetsDisplay}");

        if (report.Issues.Count == 0)
        {
            Console.WriteLine("Issues:          none");
            return;
        }

        Console.WriteLine("Issues:");
        foreach (var issue in report.Issues)
            Console.WriteLine($"  [{issue.Severity}] {issue.RuleName}.{issue.Field}: {issue.Message}");
    }

    private static int CmdSettings(ParsedArgs a)
    {
        var sub = a.Positional.Count > 0 ? a.Positional[0].ToLowerInvariant() : "";
        if (AppSettings.IsUnreadable && sub is "export" or "prune" && !a.HasFlag("dry-run"))
            return RefuseForUnreadableSettings();

        switch (sub)
        {
            case "reset":
            {
                if (!AppSettings.IsUnreadable)
                    return Fail("settings are readable; nothing to reset. Use 'settings import <file>' to replace them.");
                var copy = AppSettings.UnreadableCopyPath;
                AppSettings.ResetUnreadable();
                Console.WriteLine("Settings reset to defaults.");
                if (!string.IsNullOrEmpty(copy)) Console.WriteLine($"The unreadable file is kept at {copy}");
                return 0;
            }
            case "export":
            {
                var path = a.Positional.Count > 1 ? a.Positional[1] : null;
                var validated = ValidateExportPath(path);
                if (path != null && validated == null) return 2;
                if (validated == null) return Fail("usage: deeppurgecli settings export <path.json>");
                var preview = AppSettings.Current.ExportTo(validated);
                Console.WriteLine($"Settings exported to {validated}");
                Console.WriteLine($"Preview: {preview.ToRedactedSummary()}");
                return 0;
            }
            case "import":
            {
                var path = a.Positional.Count > 1 ? a.Positional[1] : null;
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                    return Fail("usage: deeppurgecli settings import <path.json> [--preview]");

                var plan = AppSettings.PreviewImportFromFile(path);
                PrintSettingsImportPlan(plan);
                if (!plan.IsValid) return 2;
                if (a.HasFlag("preview")) return 0;

                var outcome = AppSettings.IsUnreadable
                    ? AppSettings.RestoreUnreadable(path)
                    : AppSettings.ImportAndApply(path);
                Console.WriteLine($"Settings imported from {path}");
                Console.WriteLine(string.IsNullOrWhiteSpace(outcome.BackupPath)
                    ? "Rollback: no previous settings file existed"
                    : $"Rollback: previous settings saved to {outcome.BackupPath}");
                return 0;
            }
            case "show":
            {
                var s = AppSettings.Current;
                if (AppSettings.IsUnreadable)
                    Console.WriteLine($"UNREADABLE: {AppSettings.UnreadableReason} (showing defaults)");
                Console.WriteLine($"ExpertMode:         {s.ExpertMode}");
                Console.WriteLine($"MinAgeDaysJunk:     {s.MinAgeDaysJunk}");
                Console.WriteLine($"MinAgeDaysEvidence: {s.MinAgeDaysEvidence}");
                Console.WriteLine($"RetentionDaysLogs:  {s.RetentionDaysLogs}");
                Console.WriteLine($"RetentionDaysActivity: {s.RetentionDaysActivity}");
                Console.WriteLine($"RetentionDaysDeletionManifests: {s.RetentionDaysDeletionManifests}");
                Console.WriteLine($"ScrubSensitivePathsInReports: {s.ScrubSensitivePathsInReports}");
                Console.WriteLine($"ExcludedPaths:      {(s.ExcludedPaths.Count > 0 ? string.Join("; ", s.ExcludedPaths) : "(none)")}");
                Console.WriteLine($"CookieWhitelist:    {(s.CookieWhitelist.Count > 0 ? string.Join(", ", s.CookieWhitelist) : "(none — cookies will be cleaned)")}");
                Console.WriteLine($"ProgramNotes:       {(s.ProgramNotes.Count > 0 ? $"{s.ProgramNotes.Count} program(s)" : "(none)")}");
                return 0;
            }
            case "prune":
            {
                var dryRun = a.HasFlag("dry-run");
                var result = PrivacyMaintenance.Apply(AppSettings.Current, dryRun);
                if (a.HasFlag("json"))
                {
                    WriteJson(result);
                    return 0;
                }

                Console.WriteLine(dryRun ? "Privacy retention preview:" : "Privacy retention complete:");
                Console.WriteLine($"  Files deleted:       {result.FilesDeleted}");
                Console.WriteLine($"  Bytes deleted:       {FormatBytes(result.BytesDeleted)}");
                Console.WriteLine($"  Activity removed:    {result.ActivityEntriesDeleted}");
                Console.WriteLine($"  Files scrubbed:      {result.FilesScrubbed}");
                foreach (var detail in result.Details)
                    Console.WriteLine($"  - {detail}");
                return 0;
            }
            default:
                return Fail("usage: deeppurgecli settings [show|export <path>|import <path> [--preview]|reset|prune [--dry-run]]");
        }
    }

    private static void PrintSettingsImportPlan(SettingsImportPlan plan)
    {
        Console.WriteLine($"Preview: {plan.Preview.ToRedactedSummary()}");
        if (plan.Issues.Count == 0)
        {
            Console.WriteLine("Validation: OK");
            return;
        }

        Console.WriteLine("Validation:");
        foreach (var issue in plan.Issues)
            Console.WriteLine($"  [{issue.Severity}] {issue.Field}: {issue.Message}");
    }

    private static int CmdOrphans(ParsedArgs a)
    {
        Console.Error.WriteLine("Scanning for orphaned artifacts...");

        var serviceScan = DeepPurge.Core.Services.ServiceScanner.GetAllServicesDetailed(orphanedOnly: true);
        var taskScan = DeepPurge.Core.Tasks.ScheduledTaskScanner.GetAllTasksDetailed();
        var firewallScan = FirewallRuleScanner.GetAllRulesDetailed(orphanedOnly: true);
        var pathScan = DeepPurge.Core.Shell.PathCleaner.ScanPathEntriesDetailed(orphanedOnly: true);
        var services = serviceScan.Items.ToList();
        var tasks = taskScan.Items.Where(t => t.IsOrphaned).ToList();
        var firewall = firewallScan.Items.ToList();
        var paths = pathScan.Items.ToList();

        if (a.HasFlag("json"))
        {
            WriteJson(new {
                services = services.Select(s => new { s.Name, s.DisplayName, s.ImagePath }),
                tasks = tasks.Select(t => new { t.Name, t.Action }),
                firewall = firewall.Select(r => new { r.DisplayName, r.Program }),
                paths = paths.Select(p => new { p.Source, p.Directory }),
                diagnostics = new
                {
                    services = ScanMetadata(serviceScan),
                    tasks = ScanMetadata(taskScan),
                    firewall = ScanMetadata(firewallScan),
                    paths = ScanMetadata(pathScan),
                },
            });
            return 0;
        }

        Console.WriteLine();
        Console.WriteLine($"=== Orphaned Services ({services.Count}) ===");
        foreach (var s in services)
            Console.WriteLine($"  {s.Name,-30} {s.DisplayName,-40} {s.ImagePath}");

        Console.WriteLine();
        Console.WriteLine($"=== Orphaned Scheduled Tasks ({tasks.Count}) ===");
        foreach (var t in tasks)
            Console.WriteLine($"  {t.Name,-40} {t.Action}");

        Console.WriteLine();
        Console.WriteLine($"=== Orphaned Firewall Rules ({firewall.Count}) ===");
        foreach (var r in firewall)
            Console.WriteLine($"  {r.DisplayName,-50} {r.Program}");

        Console.WriteLine();
        Console.WriteLine($"=== Orphaned PATH Entries ({paths.Count}) ===");
        foreach (var p in paths)
            Console.WriteLine($"  [{p.Source}] {p.Directory}");

        var total = services.Count + tasks.Count + firewall.Count + paths.Count;
        Console.WriteLine();
        Console.WriteLine($"# Total: {total} orphaned artifacts ({services.Count} services, " +
                         $"{tasks.Count} tasks, {firewall.Count} firewall, {paths.Count} PATH)");

        var degraded = new List<string>();
        AddScanStatus(degraded, serviceScan);
        AddScanStatus(degraded, taskScan);
        AddScanStatus(degraded, firewallScan);
        AddScanStatus(degraded, pathScan);
        Console.WriteLine(degraded.Count == 0
            ? "Scan status: Clean"
            : $"Scan status: Partial — {string.Join(", ", degraded)}");
        PrintScanIssues(serviceScan);
        PrintScanIssues(taskScan);
        PrintScanIssues(firewallScan);
        PrintScanIssues(pathScan);

        if (a.HasFlag("remnants"))
        {
            Console.WriteLine();
            Console.WriteLine("Scanning for remnants of uninstalled programs (signature DB)...");
            var installed = new HashSet<string>(
                InstalledProgramScanner.GetAllInstalledPrograms().Select(p => p.DisplayName),
                StringComparer.OrdinalIgnoreCase);
            var orphanResults = LeftoverSignatureDb.ScanForOrphans(installed);

            Console.WriteLine($"\n=== Program Remnants ({orphanResults.Count}) ===");
            foreach (var r in orphanResults)
            {
                Console.Write($"  {r.ProgramName,-35}");
                if (r.Match.FilePaths.Count > 0) Console.Write($" files:{r.Match.FilePaths.Count}");
                if (r.Match.RegistryPaths.Count > 0) Console.Write($" reg:{r.Match.RegistryPaths.Count}");
                Console.WriteLine();
                foreach (var f in r.Match.FilePaths) Console.WriteLine($"    F  {f}");
                foreach (var reg in r.Match.RegistryPaths) Console.WriteLine($"    R  {reg}");
            }
            total += orphanResults.Count;

            var bamRemnants = AmcacheParser.FindRemnants(installed);
            if (bamRemnants.Count > 0)
            {
                Console.WriteLine($"\n=== BAM Execution Remnants ({bamRemnants.Count}) ===");
                foreach (var b in bamRemnants)
                    Console.WriteLine($"  {b.Name,-35} {b.InstallPath}");
                total += bamRemnants.Count;
            }
        }

        return 0;
    }

    private static async Task<int> CmdCheckUpdateAsync(CancellationToken ct)
    {
        var cur = (typeof(Program).Assembly.GetName().Version ?? new Version(0, 9, 1)).ToString(3);
        var info = await new UpdateChecker().CheckAsync(cur, ct);
        if (info == null) { Console.WriteLine("(update check failed)"); return 1; }
        Console.WriteLine($"Current: v{info.CurrentVersion}");
        Console.WriteLine($"Latest:  v{info.LatestVersion}");
        Console.WriteLine(info.HasUpdate ? $"Update available: {info.ReleaseUrl}" : "Up to date.");
        return 0;
    }

    private static async Task<int> CmdUpdateWinapp2Async(ParsedArgs a, CancellationToken ct)
    {
        var provenance = await Winapp2Updater.GetProvenanceAsync(ct);
        PrintWinapp2Provenance(provenance);

        if (a.HasFlag("check-only"))
        {
            if (provenance.Remote is null)
            {
                Console.WriteLine("Remote check failed.");
                return 1;
            }
            Console.WriteLine(provenance.IsStale ? "Update available." : "Up to date.");
            return provenance.IsStale ? 1 : 0;
        }

        if (provenance.Remote is null && provenance.LocalExists)
        {
            Console.WriteLine("Remote provenance unavailable; keeping the current local database.");
            return 1;
        }

        // An elevated update also re-downloads a current file whose hash
        // isn't in the administrator-owned record, so elevated runs accept it.
        var needsRecord = UserIdentity.IsProcessElevated &&
                          provenance.LocalExists &&
                          provenance.Integrity != Winapp2Integrity.Verified;
        if (!provenance.IsStale && !needsRecord)
        {
            Console.WriteLine("Already up to date.");
            return 0;
        }

        Console.Write("Downloading latest winapp2.ini... ");
        var result = await Winapp2Updater.UpdateDetailedAsync(ct);
        if (result.Success)
        {
            Console.WriteLine("done.");
            Console.WriteLine($"Downloaded: {result.Metadata!.ShortCommit} ({result.Metadata.CommitDateUtc:yyyy-MM-dd HH:mm UTC}), {FormatBytes(result.Metadata.ByteCount)}, sha256 {result.Metadata.ShortSha256}");
            Console.WriteLine($"Backup:     {(string.IsNullOrWhiteSpace(result.BackupPath) ? "(none)" : result.BackupPath)}");
            Console.WriteLine(result.RecordedForElevatedRuns
                ? "Recorded:   hash saved for elevated runs"
                : "Recorded:   no; run this from an elevated prompt so elevated runs accept the file");
            Console.WriteLine($"Target diff: {result.Diff?.Summary ?? "(unavailable)"}");
            if (result.Diff is { HasChanges: true } diff)
            {
                foreach (var target in diff.AddedTargets.Take(8)) Console.WriteLine($"  + {target}");
                foreach (var target in diff.AddedRegistryTargets.Take(8)) Console.WriteLine($"  + [registry] {target}");
            }
            return 0;
        }
        Console.WriteLine($"failed: {result.ErrorMessage}");
        return 1;
    }

    private static void PrintWinapp2Provenance(Winapp2Provenance provenance)
    {
        if (!provenance.LocalExists)
        {
            Console.WriteLine("Local:  (not downloaded)");
        }
        else if (provenance.LocalMetadata is { } metadata)
        {
            Console.WriteLine($"Local:  {metadata.ShortCommit} ({metadata.CommitDateUtc:yyyy-MM-dd HH:mm UTC}), {FormatBytes(metadata.ByteCount)}, sha256 {metadata.ShortSha256}");
            Console.WriteLine($"Trust:  {provenance.IntegrityDisplay}; schema v{metadata.SchemaVersion}; origin {metadata.Origin}");
            Console.WriteLine($"Diff:   {metadata.TargetDiff?.Summary ?? "(none recorded)"}");
            Console.WriteLine($"File:   {provenance.LocalPath}");
            Console.WriteLine($"Backup: {(string.IsNullOrWhiteSpace(metadata.BackupPath) ? "(none)" : metadata.BackupPath)}");
        }
        else
        {
            var date = provenance.LocalWriteTimeUtc.HasValue
                ? provenance.LocalWriteTimeUtc.Value.ToString("yyyy-MM-dd HH:mm UTC")
                : "date unknown";
            Console.WriteLine($"Local:  file {date}, {FormatBytes(provenance.LocalByteCount ?? 0)}, sha256 {ShortHash(provenance.LocalSha256)} (metadata missing)");
            Console.WriteLine($"File:   {provenance.LocalPath}");
        }

        if (provenance.Remote is { } remote)
            Console.WriteLine($"Remote: {remote.ShortCommit} ({remote.CommitDateUtc:yyyy-MM-dd HH:mm UTC})");
        else
            Console.WriteLine($"Remote: (check failed{(string.IsNullOrWhiteSpace(provenance.RemoteError) ? "" : $": {provenance.RemoteError}")})");
    }

    private static int CmdRestore(ParsedArgs a)
    {
        var dateStr = a.GetOption("date");
        bool dryRun = a.HasFlag("dry-run");

        if (string.IsNullOrEmpty(dateStr))
        {
            var manifests = DpDiag.DeletionManifest.ListManifests();
            if (manifests.Count == 0) { Console.WriteLine("No deletion manifests found."); return 0; }
            Console.WriteLine($"{"Date",-12} {"Entries",8} {"Size",10}");
            foreach (var m in manifests)
                Console.WriteLine($"{m.Date:yyyy-MM-dd}  {m.EntryCount,8}  {FormatBytes(m.TotalBytes),10}");
            Console.WriteLine($"\n# {manifests.Count} manifests. Use --date YYYY-MM-DD to inspect or restore.");
            return 0;
        }

        if (!DateTime.TryParse(dateStr, out var date)) return Fail($"Bad date: {dateStr}");

        // A blank --operation= must not fall through to restoring the whole day.
        var operationId = a.GetOption("operation");
        if (operationId != null && string.IsNullOrWhiteSpace(operationId))
            return Fail("--operation needs an operation ID (see restore --date <date> --list).");

        var entries = DpDiag.DeletionManifest.LoadManifest(date);
        if (entries.Count == 0) return Fail($"No manifest found for {date:yyyy-MM-dd}");

        Console.WriteLine($"Manifest for {date:yyyy-MM-dd}: {entries.Count} entries");

        // --list only reads, even when --operation is given too.
        if (a.HasFlag("list"))
        {
            var redact = AppSettings.Current.ScrubSensitivePathsInReports;
            foreach (var e in entries)
            {
                var path = redact ? PrivacyRedactor.RedactPaths(e.Path) : e.Path;
                var note = DpDiag.DeletionManifest.IsUncertainRegistryRecord(e)
                    ? $"  [{DpDiag.DeletionManifest.DescribeUncertain(e)}; restore with --operation {e.OperationId}]"
                    : "";
                Console.WriteLine(
                    $"  [{e.Type,-9}] {e.Outcome,-10} {e.Operation,-15} " +
                    $"{FormatBytes(e.SizeBytes),10}  {path}{note}");
            }
            return 0;
        }

        if (operationId != null)
        {
            var single = DpDiag.DeletionManifest.RestoreOperation(date, operationId, dryRun);
            foreach (var d in single.Details)
                Console.WriteLine($"  {(AppSettings.Current.ScrubSensitivePathsInReports ? PrivacyRedactor.RedactPaths(d) : d)}");
            return single.Unrecoverable > 0 ? 1 : 0;
        }

        var result = DpDiag.DeletionManifest.RestoreFromManifest(date, dryRun);
        foreach (var d in result.Details)
        {
            Console.WriteLine($"  {(AppSettings.Current.ScrubSensitivePathsInReports ? PrivacyRedactor.RedactPaths(d) : d)}");
        }
        Console.WriteLine();
        Console.WriteLine($"Registry restored: {result.RegistryRestored}");
        if (dryRun) Console.WriteLine($"Files in the Recycle Bin to restore: {result.FilesRecoverable}");
        else
        {
            Console.WriteLine($"Files restored from the Recycle Bin: {result.FilesRestored}");
            Console.WriteLine($"Files still in the Recycle Bin: {result.FilesRecoverable}");
        }
        Console.WriteLine($"Unrecoverable (secure-deleted or no backup): {result.Unrecoverable}");
        if (dryRun) Console.WriteLine("(dry-run — no changes made)");
        return 0;
    }

    private static int CmdNote(ParsedArgs a)
    {
        if (a.Positional.Count == 0) return Fail("usage: deeppurgecli note <program-name> [note text]\n       deeppurgecli note --clear <program-name>");
        var programName = a.Positional[0];

        if (a.HasFlag("clear"))
        {
            AppSettings.Current.ProgramNotes.Remove(programName);
            AppSettings.Current.Save();
            Console.WriteLine($"Note cleared for: {programName}");
            return 0;
        }

        if (a.Positional.Count < 2)
        {
            if (AppSettings.Current.ProgramNotes.TryGetValue(programName, out var existing))
                Console.WriteLine($"{programName}: {existing}");
            else
                Console.WriteLine($"No note for: {programName}");
            return 0;
        }

        var noteText = string.Join(" ", a.Positional.Skip(1));
        AppSettings.Current.ProgramNotes[programName] = noteText;
        AppSettings.Current.Save();
        Console.WriteLine($"Note saved for: {programName}");
        return 0;
    }

    private static async Task<int> CmdVerifyChecksumAsync(CancellationToken ct)
    {
        Console.Write("Verifying executable checksum against latest release... ");
        var result = await new ReleaseChecksumVerifier().VerifyAsync(ct: ct);
        Console.WriteLine();

        if (result.Status == ChecksumVerifyStatus.Match)
        {
            Console.WriteLine($"[MATCH] Release {result.ReleaseTag}");
            Console.WriteLine($"  Local:  {result.LocalHash}");
            Console.WriteLine($"  Remote: {result.RemoteHash}");
            Console.WriteLine($"  Asset:  {result.AssetName}");
            return 0;
        }

        if (result.Status == ChecksumVerifyStatus.Mismatch)
        {
            Console.Error.WriteLine($"[MISMATCH] Release {result.ReleaseTag}");
            Console.Error.WriteLine($"  Local:  {result.LocalHash}");
            Console.Error.WriteLine($"  Remote: {result.RemoteHash}");
            Console.Error.WriteLine($"  Asset:  {result.AssetName}");
            Console.Error.WriteLine("  The running executable does not match the published release checksum.");
            return 1;
        }

        Console.Error.WriteLine($"[{result.StatusDisplay}]");
        if (!string.IsNullOrEmpty(result.ErrorDetail))
            Console.Error.WriteLine($"  {result.ErrorDetail}");
        return 1;
    }

    private static int CmdSupportBundle(ParsedArgs a)
    {
        var output = a.GetOption("output") ?? a.Positional.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(output))
            return Fail("usage: deeppurgecli support-bundle --output <path.zip>");

        if (!output.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            output += ".zip";

        var validated = ValidateExportPath(output);
        if (validated == null) return 2;

        Console.Write("Collecting diagnostic data... ");
        var result = DpDiag.SupportBundleExporter.Export(validated);
        if (!result.Success)
        {
            Console.WriteLine("failed.");
            Console.Error.WriteLine($"error: {result.ErrorMessage}");
            return 1;
        }

        Console.WriteLine("done.");
        Console.WriteLine($"Bundle: {result.OutputPath}");
        Console.WriteLine($"Sections: {result.SectionCount}, Size: {FormatBytes(result.ByteCount)}");
        Console.WriteLine("Redacted: user profile, AppData, temp and DeepPurge data paths; local drive paths; " +
                          "your account and user-folder names; the machine name; account SIDs (S-1-5-21-, S-1-12-1-).");
        return 0;
    }

    // ═══════════════════════════════════════════════════════
    //  HELPERS
    // ═══════════════════════════════════════════════════════

    private static object ScanMetadata<T>(ScanResult<T> result) => new
    {
        result.ScanName,
        Status = result.StatusDisplay,
        result.IsDegraded,
        result.IsCancelled,
        DurationMilliseconds = result.Duration.TotalMilliseconds,
        failedSources = result.FailedSources,
        result.Warnings,
    };

    private static void AddScanStatus<T>(List<string> degraded, ScanResult<T> result)
    {
        if (result.IsDegraded)
            degraded.Add($"{result.ScanName}: {result.StatusDisplay}");
    }

    private static void PrintScanIssues<T>(ScanResult<T> result)
    {
        foreach (var issue in result.FailedSources.Take(3))
            Console.WriteLine($"  warning [{issue.Source}]: {issue.Message}");
        foreach (var warning in result.Warnings.Take(3))
            Console.WriteLine($"  note [{result.ScanName}]: {warning}");
    }

    private static IProgress<DeleteProgress> ProgressSink(string label) =>
        new Progress<DeleteProgress>(p =>
            Console.Error.Write($"\r[{label}] {Truncate(p.CurrentItem, 50),-50} ({p.ItemsProcessed}/{p.ItemsTotal})"));

    private static string Truncate(string s, int max)
        => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..(max - 1)] + "…");

    private static string ShortHash(string? hash)
        => string.IsNullOrWhiteSpace(hash) ? "unknown" : hash.Length <= 12 ? hash : hash[..12];

    private static string FormatBytes(long bytes) => DeepPurge.Core.Diagnostics.SizeFormatter.Format(bytes);

    private static ExportFormat ParseExportFormat(ParsedArgs a)
    {
        var fmt = a.GetOption("format")?.ToLowerInvariant();
        return fmt == "json" ? ExportFormat.Json : ExportFormat.Csv;
    }

    private static int Fail(string msg) { Console.Error.WriteLine(msg); return 2; }

    private static string? ValidateExportPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var full = Path.GetFullPath(raw);
        var cwd = Path.GetFullPath(Environment.CurrentDirectory);
        var profile = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (full.StartsWith(cwd, StringComparison.OrdinalIgnoreCase) ||
            full.StartsWith(profile, StringComparison.OrdinalIgnoreCase))
            return full;
        Console.Error.WriteLine($"Export path must be under the current directory or user profile: {raw}");
        return null;
    }

    private static readonly JsonSerializerOptions _jsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static void WriteJson<T>(T value) =>
        Console.WriteLine(JsonSerializer.Serialize(value, _jsonOpts));

    private static bool IsHelp(string a) => a is "--help" or "-h" or "help" or "/?";

    private static void PrintHelp()
    {
        Console.WriteLine("DeepPurge CLI — headless system cleaner / uninstaller");
        Console.WriteLine();
        Console.WriteLine("Commands:");
        Console.WriteLine("  version                                  Show build + data paths");
        Console.WriteLine("  portable [--enable]                      Query or toggle portable mode");
        Console.WriteLine("  list [--registry-only]                    List installed programs (TSV)");
        Console.WriteLine("  export [<path>] [--format csv|html|json|cyclonedx] [--registry-only]  Export installed programs; cyclonedx alone prints a CycloneDX 1.6 inventory");
        Console.WriteLine("  uninstall <name> [--silent] [--dry-run]  Uninstall a program or preview the native command");
        Console.WriteLine("  clean [junk|evidence ...] [--dry-run] [--secure] [--keep-cookies domain1,domain2]");
        Console.WriteLine("  clean dev [--path <root>] [--delete]       List project build folders; --delete removes them");
        Console.WriteLine("  health [--json]                           Score junk, privacy, startup, and disk hygiene");
        Console.WriteLine("  slim [--delete --component \"Name\"] [--dry-run] [--json]  Scan Windows components, or move their files older than 7 days to the Recycle Bin (Expert mode)");
        Console.WriteLine("  repair <sfc|dism-scan|dism-restore|dism-cleanup|dism-resetbase|chkdsk|fontcache|iconcache>");
        Console.WriteLine("  drivers [--old] [--export file --format csv|json]");
        Console.WriteLine("  drivers --remove <oem#.inf> [--uninstall] [--force] [--dry-run] [--json]");
        Console.WriteLine("  drivers --rollback <operation-id> [--json]");
        Console.WriteLine("  startup-impact [--export file --format csv|json]");
        Console.WriteLine("  shortcuts [--recycle [--dry-run]] [--all] [--export file --format csv|json]");
        Console.WriteLine("  duplicates [roots...] [--delete --reference-folder <dir>] [--dry-run] [--secure] [--export file --format csv|json]");
        Console.WriteLine("  snapshot trace <name> <installer> [--args \"...\"]");
        Console.WriteLine("  winapp2 <path.ini> [--dry-run]           Run community cleaner definitions");
        Console.WriteLine("  schedule list");
        Console.WriteLine("  schedule add --name N --time HH:MM [--freq daily|weekly|monthly] [--day Mon] [--args \"...\"]");
        Console.WriteLine("  schedule remove --name N");
        Console.WriteLine("  schedule migrate                         Move older jobs to a verified CLI copy (wrapper and other-account jobs become disabled dry runs)");
        Console.WriteLine("  orphans                                  Scan for orphaned services, tasks, firewall rules, PATH entries");
        Console.WriteLine("  orphans --remnants                       Include BAM execution evidence in orphan scan");
        Console.WriteLine("  cleaners list|preview|run [--dry-run]    Manage validated custom JSON cleaner definitions");
        Console.WriteLine("  cleaners validate <file.cleaner.json>     Lint schema, risk, targets, and estimates");
        Console.WriteLine("  cleaners approve <file.cleaner.json>      Let this exact file run as administrator (elevated)");
        Console.WriteLine("  cleaners schema [--export file.json]      Print or export the cleaner JSON schema");
        Console.WriteLine("  register-shell                           Add 'Uninstall with DeepPurge' to .exe right-click menu");
        Console.WriteLine("  unregister-shell                         Remove the shell context menu entry");
        Console.WriteLine("  teardown [--dry-run] [--include-rollback] [--json]  Remove DeepPurge's scheduled jobs, Explorer menu entry and ProgramData stores");
        Console.WriteLine("  settings [show|export <path>|import <path> [--preview]|reset|prune [--dry-run]]  View, move, validate, reset, or prune settings");
        Console.WriteLine("  detection-script --program \"Name\" [--export file.ps1]   Generate Intune/SCCM detection script");
        Console.WriteLine("  update-winapp2 [--check-only]            Download latest winapp2.ini from GitHub");
        Console.WriteLine("  restore [--date YYYY-MM-DD] [--list] [--dry-run] [--operation ID]  List or restore from deletion manifests (--operation restores one unconfirmed registry record)");
        Console.WriteLine("  note <program> [text]                    Set/view per-program notes (--clear to remove)");
        Console.WriteLine("  verify-checksum                          Verify running exe hash against latest GitHub release SHA256SUMS.txt");
        Console.WriteLine("  support-bundle --output <path.zip>       Export redacted diagnostic bundle for bug reports");
        Console.WriteLine("  check-update                             Check GitHub for a newer release");
        Console.WriteLine("  doctor                                   Run environment self-test + report");
        Console.WriteLine();
        Console.WriteLine("Global flags:");
        Console.WriteLine("  --json                                   Output as JSON (list, drivers, startup-impact, orphans, shortcuts, snapshot, schedule, clean)");
        Console.WriteLine();
        Console.WriteLine("Exit codes: 0 ok | 1 fail | 2 bad args | 13 access denied | 1223 cancelled");
    }
}
