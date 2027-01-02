using DeepPurge.Core.App;
using System.Diagnostics;
using System.Text;
using DeepPurge.Core.Execution;
using DeepPurge.Core.FileSystem;
using DeepPurge.Core.Models;
using DeepPurge.Core.Packages;
using DeepPurge.Core.Registry;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.Uninstall;

/// <summary>
/// Orchestrates the full uninstall flow: pre-op backup → vendor uninstaller →
/// registry leftover scan → file leftover scan → selective deletion.
/// </summary>
public class UninstallEngine
{
    public event Action<string>? StatusChanged;
    public event Action<int>? ProgressChanged;

    private readonly RegistryLeftoverScanner _registryScanner = new();
    private readonly FileLeftoverScanner _fileScanner = new();

    private static readonly HashSet<int> UninstallerSuccessCodes = new() { 0, 1641, 3010 };

    // One inventory read per batch for the install-folder guard, not one per program.
    private List<InstalledProgram>? _batchInventory;

    public const string SecurityProductSkipReason =
        Security.SecurityProductCatalog.Reason +
        ". DeepPurge doesn't remove it silently, in a batch, from the command line or by force; start its own uninstaller from the Programs list.";

    /// <summary>
    /// Why an uninstall can't start from a non-elevated command line, or empty.
    /// A machine-wide entry's uninstaller fails without administrator rights
    /// (Windows Installer says 1730), so the CLI stops before launching it.
    /// </summary>
    public static string ElevationPreflight(InstalledProgram program)
        => ElevationPreflight(program, UserIdentity.IsProcessElevated || UserIdentity.IsSmaaElevated);

    internal static string ElevationPreflight(InstalledProgram program, bool elevated)
    {
        if (elevated) return string.Empty;
        var machineWide = program.Source is RegistrySource.HKLM_Uninstall or RegistrySource.HKLM_WOW64_Uninstall ||
                          program.RegistryPath.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase);
        return machineWide
            ? $"{program.DisplayName} is installed for all users, so removing it needs administrator rights. Run deeppurgecli from an elevated prompt."
            : string.Empty;
    }

    /// <summary>
    /// Why a forced uninstall of this name or folder is refused, or empty.
    /// Force-deleting a security product's files can leave a broken filter driver.
    /// </summary>
    public static string ForcedUninstallRefusal(string programName, string? installFolder)
    {
        var product = Security.SecurityProductCatalog.Match(
            programName, installFolder, Security.SecurityProductCatalog.Registered());
        return product == null
            ? string.Empty
            : $"{product.DisplayName} is a security product. Use the vendor's removal tool; forced removal can leave a broken filter driver.";
    }

    /// <summary>
    /// The install folder Forced Uninstall may start from for a program, or
    /// empty when there's none or it's a drive root, a Windows or profile
    /// folder, or a folder holding another installed program. In that case
    /// <paramref name="reason"/> says why, and the forced scan runs by name.
    /// </summary>
    public static string ForcedScanFolder(InstalledProgram program, IEnumerable<InstalledProgram> inventory, out string reason)
    {
        var list = inventory as IReadOnlyCollection<InstalledProgram> ?? inventory.ToList();
        reason = UninstallLaunchPolicy.ForcedFolderProblem(program, list);
        if (reason.Length > 0) return string.Empty;
        return UninstallLaunchPolicy.TryNormalizeFolder(program.InstallLocation, out var folder) ? folder : string.Empty;
    }

    public static TimeSpan UninstallerTimeout { get; set; } = TimeSpan.FromMinutes(30);

    public async Task<UninstallResult> UninstallAsync(InstalledProgram program, ScanMode scanMode,
        bool createRestorePoint = true, bool runBuiltInUninstaller = true, bool silent = false,
        bool dryRun = false, CancellationToken ct = default)
    {
        var result = new UninstallResult();
        var sw = Stopwatch.StartNew();
        RestorePointResult? pendingPoint = null;

        try
        {
            // Registry/package-manager data can change after the inventory
            // scan. Re-evaluate the capability and trust facts immediately
            // before any restore point, backup, or elevated process launch.
            RemovalCapabilityInspector.Populate(program, silent);
            if (program.RemovalCapability == RemovalCapability.NativeUninstaller &&
                program.UninstallerTrust.IsActionAvailable &&
                !program.IsWindowsInstaller &&
                !string.IsNullOrWhiteSpace(program.InstallLocation))
            {
                RemovalCapabilityInspector.ApplyInstallFolderGuard(
                    program,
                    _batchInventory ?? InstalledProgramScanner.GetAllInstalledPrograms());
            }
            program.IsSecurityProduct = Security.SecurityProductCatalog.Match(program) != null;
            result.Capability = program.RemovalCapability;
            result.TrustFacts = program.UninstallerTrust;
            result.CapabilityReason = program.UninstallerTrust.Reason;

            if (program.IsSecurityProduct && silent)
            {
                result.Outcome = UninstallOutcome.Skipped;
                result.Success = false;
                result.UninstallerSkipped = true;
                result.ErrorOutput = SecurityProductSkipReason;
                StatusChanged?.Invoke($"Skipping {program.DisplayName}: {result.ErrorOutput}");
                return result;
            }

            if (dryRun)
            {
                result.Outcome = program.RemovalSupported
                    ? UninstallOutcome.Preview
                    : UninstallOutcome.Unsupported;
                result.Success = program.RemovalSupported;
                result.UninstallerSkipped = true;
                result.Output = DescribeUninstallPreview(program, silent);
                if (!program.RemovalSupported)
                {
                    result.ErrorOutput = program.UninstallerTrust.Reason;
                    StatusChanged?.Invoke($"Uninstall preview blocked for {program.DisplayName}: {result.ErrorOutput}");
                }
                StatusChanged?.Invoke(result.Output);
                return result;
            }

            if (!program.RemovalSupported)
            {
                result.Outcome = UninstallOutcome.Unsupported;
                result.Success = false;
                result.UninstallerSkipped = true;
                result.ErrorOutput = program.UninstallerTrust.Reason;
                StatusChanged?.Invoke(
                    $"Uninstall unsupported for {program.DisplayName}: {result.ErrorOutput}");
                return result;
            }

            if (App.AppSettings.IsUnreadable)
            {
                result.Outcome = UninstallOutcome.Skipped;
                result.Success = false;
                result.UninstallerSkipped = true;
                result.ErrorOutput = App.AppSettings.UnreadableRefusal;
                StatusChanged?.Invoke(result.ErrorOutput);
                return result;
            }

            if (!runBuiltInUninstaller)
            {
                result.Outcome = UninstallOutcome.Skipped;
                result.Success = false;
                result.UninstallerSkipped = true;
                result.ErrorOutput = "The removal action was disabled by the caller.";
                StatusChanged?.Invoke(result.ErrorOutput);
                return result;
            }

            if (program.RemovalCapability == RemovalCapability.PortableFolder)
                return await RemovePortableFolderAsync(program, result, ct)
                    .ConfigureAwait(false);

            StatusChanged?.Invoke("Creating safety backups...");
            ProgressChanged?.Invoke(5);

            if (createRestorePoint)
            {
                pendingPoint = RestorePointManager.BeginForUninstall($"Before uninstalling {program.DisplayName}");
                result.RestorePoint = pendingPoint;
                StatusChanged?.Invoke(pendingPoint.Summary);
            }

            // The admin-owned store keeps the Uninstall key from before the
            // uninstaller ran; the per-user data folder never holds it.
            // An unregistered uninstaller found in a folder has no entry to keep.
            if (!string.IsNullOrWhiteSpace(program.RegistryPath))
            {
                var snapshot = RegistryDeletion.SnapshotKeyTree(program.RegistryPath, "uninstall-entry-snapshot");
                if (snapshot.Status != RegistryDeletionStatus.Snapshotted)
                    StatusChanged?.Invoke($"Couldn't save the Uninstall entry first ({snapshot.Status}{(snapshot.ErrorMessage is { } why ? $": {why}" : "")}).");
            }
            ProgressChanged?.Invoke(15);

            var nativePackageUninstaller = TryBuildNativePackageUninstaller(
                program,
                silent,
                out var nativeCommand,
                out var nativeError);

            if (nativePackageUninstaller != null)
            {
                var managerName = program.WinGetProductCode.Length > 0 ? "winget" : program.PackageManager;
                StatusChanged?.Invoke($"Running {managerName} uninstall for {program.DisplayName}...");
                ProgressChanged?.Invoke(20);

                var (exitCode, output, error) = await RunProcessAsync(nativePackageUninstaller, ct)
                    .ConfigureAwait(false);
                result.ExitCode = exitCode;
                result.Output = output;
                result.ErrorOutput = error;
                result.Success = UninstallerSuccessCodes.Contains(exitCode);
                result.Outcome = result.Success
                    ? UninstallOutcome.Completed
                    : UninstallOutcome.Failed;

                DeepPurge.Core.Diagnostics.Log.Info(
                    $"Package uninstall {managerName}/{(program.WinGetProductCode.Length > 0 ? program.WinGetProductCode : program.PackageId)} exit={exitCode} command={nativeCommand}");
            }
            else if (program.HasUninstaller)
            {
                StatusChanged?.Invoke($"Running {program.DisplayName} uninstaller...");
                ProgressChanged?.Invoke(20);

                var (uninstallCmd, runSilent) = ChooseUninstallCommand(program, silent);
                if (silent && !runSilent && !string.IsNullOrWhiteSpace(uninstallCmd))
                    StatusChanged?.Invoke(
                        $"No silent switch is known for {program.DisplayName}; its uninstaller will open for you to finish.");

                if (string.IsNullOrWhiteSpace(uninstallCmd))
                {
                    // Nothing to run — the registry had HasUninstaller=true but
                    // no actual command. Report rather than silently launching
                    // an empty process.
                    StatusChanged?.Invoke($"No uninstall command registered for {program.DisplayName}");
                    result.ExitCode = -1;
                    result.ErrorOutput = "No uninstall command registered.";
                    result.UninstallerSkipped = true;
                    result.Success = false;
                    result.Outcome = UninstallOutcome.Failed;
                }
                else if (UninstallLaunchPolicy.Choose(program) is { Route: UninstallLaunchRoute.Refused } refusal)
                {
                    // A per-user entry we have no token for is never run
                    // with the admin token.
                    StatusChanged?.Invoke(refusal.Reason);
                    result.ExitCode = -1;
                    result.ErrorOutput = refusal.Reason;
                    result.UninstallerSkipped = true;
                    result.Success = false;
                    result.Outcome = UninstallOutcome.Skipped;
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(nativeError))
                        StatusChanged?.Invoke($"Package-manager uninstall skipped: {nativeError}");

                    var (exitCode, output, error, explanation) = await RunUninstallerAsync(program, uninstallCmd, runSilent, ct);
                    result.ExitCode = exitCode;
                    result.Output = output;
                    result.ErrorOutput = error;
                    result.FailureExplanation = explanation;
                    if (explanation.Length > 0) StatusChanged?.Invoke(explanation);
                    result.Success = UninstallerSuccessCodes.Contains(exitCode);
                    result.Outcome = result.Success
                        ? UninstallOutcome.Completed
                        : UninstallOutcome.Failed;
                    if (result.Success) await WaitForUninstallEntryGoneAsync(program, ct);
                }
            }
            else
            {
                result.UninstallerSkipped = true;
                result.ExitCode = -1;
                result.ErrorOutput = string.IsNullOrWhiteSpace(nativeError)
                    ? "No supported uninstall action was available."
                    : nativeError;
                result.Success = false;
                result.Outcome = UninstallOutcome.Unsupported;
                StatusChanged?.Invoke(result.ErrorOutput);
            }
            ProgressChanged?.Invoke(50);

            if (pendingPoint is not null)
            {
                result.RestorePoint = RestorePointManager.Complete(pendingPoint, systemChanged: !result.UninstallerSkipped);
                pendingPoint = null;
                RecordRestorePoint(program, result.RestorePoint);
            }

            // Saved before the leftover scan: after 1641 Windows is already
            // restarting and may end DeepPurge partway through it.
            if (result.Success && !result.UninstallerSkipped)
            {
                History.RemovalHistoryStore.Default.RecordRemoval(
                    program, result.ExitCode, scanMode, DateTime.UtcNow, History.BootIdentity.Current());
                if (result.RebootRequested)
                    StatusChanged?.Invoke(
                        "The uninstaller needs a restart to finish. Choose Restart (Shut down can leave it unfinished); DeepPurge offers to finish the cleanup the next time it opens.");
            }

            StatusChanged?.Invoke("Scanning for leftover registry entries...");
            var registryLeftovers = await Task.Run(() => _registryScanner.ScanForLeftovers(program, scanMode), ct);
            ProgressChanged?.Invoke(70);

            StatusChanged?.Invoke("Scanning for leftover files and folders...");
            var fileLeftovers = await Task.Run(() => _fileScanner.ScanForLeftovers(program, scanMode), ct);
            ProgressChanged?.Invoke(90);

            result.LeftoverScan = new ScanResult
            {
                Program = program,
                RegistryLeftovers = registryLeftovers,
                FileLeftovers = fileLeftovers,
                ScanTime = DateTime.Now,
                Mode = scanMode,
                ScanDuration = sw.Elapsed,
            };

            result.RemovalUnconfirmedReason = GetUnconfirmedRemovalReason(result, program) ?? string.Empty;
            if (result.RemovalUnconfirmedReason.Length > 0)
            {
                MarkLeftoversReviewOnly(result.LeftoverScan, result.RemovalUnconfirmedReason);
                StatusChanged?.Invoke(
                    $"Removal not confirmed ({result.RemovalUnconfirmedReason}); leftovers are listed for review only.");
            }

            StatusChanged?.Invoke(
                $"Scan complete: {registryLeftovers.Count} registry + {fileLeftovers.Count} file leftovers found");
            ProgressChanged?.Invoke(100);
        }
        catch (OperationCanceledException)
        {
            StatusChanged?.Invoke("Operation cancelled");
            result.Success = false;
            result.Outcome = UninstallOutcome.Cancelled;
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke($"Error: {ex.Message}");
            result.Success = false;
            result.Outcome = UninstallOutcome.Failed;
            result.ErrorOutput = ex.ToString();
        }
        finally
        {
            // Stopped partway: the uninstaller may already have changed
            // things, so keep the point rather than cancel it.
            if (pendingPoint is not null)
            {
                result.RestorePoint = RestorePointManager.Complete(pendingPoint, systemChanged: true);
                RecordRestorePoint(program, result.RestorePoint);
            }
        }

        return result;
    }

    private static void RecordRestorePoint(InstalledProgram program, RestorePointResult point)
        => Diagnostics.DeletionManifest.Record(
            point.Covered ? $"System Restore point #{point.SequenceNumber}" : "No System Restore point",
            "restore-point",
            0,
            $"Before uninstalling {program.DisplayName}",
            outcome: point.Summary);

    /// <summary>
    /// Returns why the program can't be treated as removed, or null when the
    /// uninstaller reported success and neither its Uninstall entry nor its
    /// main executable is left behind.
    /// </summary>
    public static string? GetUnconfirmedRemovalReason(UninstallResult result, InstalledProgram program)
        => GetUnconfirmedRemovalReason(result, program, RegistryPathExists, File.Exists);

    internal static string? GetUnconfirmedRemovalReason(
        UninstallResult result,
        InstalledProgram program,
        Func<string, bool> registryKeyExists,
        Func<string, bool> fileExists)
    {
        if (!result.Success || result.Outcome != UninstallOutcome.Completed)
            return $"the uninstall ended as {result.Outcome}";
        return GetStillInstalledReason(program, registryKeyExists, fileExists);
    }

    /// <summary>
    /// Returns why the program still looks installed (its Uninstall entry or
    /// main executable exists), or null when neither is found.
    /// </summary>
    public static string? GetStillInstalledReason(InstalledProgram program)
        => GetStillInstalledReason(program, RegistryPathExists, File.Exists);

    internal static string? GetStillInstalledReason(
        InstalledProgram program,
        Func<string, bool> registryKeyExists,
        Func<string, bool> fileExists)
    {
        if (!string.IsNullOrWhiteSpace(program.RegistryPath) && registryKeyExists(program.RegistryPath))
            return "its Uninstall entry is still registered";

        var mainExecutable = ResolveMainExecutable(program);
        if (mainExecutable != null && fileExists(mainExecutable))
            return "its main executable still exists";

        return null;
    }

    /// <summary>
    /// Leaves every leftover unselected and review-only, and caps Safe
    /// confidence at Moderate, so nothing that may belong to a program that is
    /// still installed can be deleted with one click.
    /// </summary>
    public static void MarkLeftoversReviewOnly(ScanResult scan, string reason)
    {
        foreach (var item in scan.RegistryLeftovers.Concat(scan.FileLeftovers))
            MarkReviewOnly(item, reason);
    }

    private static void MarkReviewOnly(LeftoverItem item, string reason)
    {
        item.IsSelected = false;
        item.IsAutoRemovalEligible = false;
        if (item.Confidence == LeftoverConfidence.Safe)
            item.Confidence = LeftoverConfidence.Moderate;
        item.Details = string.IsNullOrWhiteSpace(item.Details)
            ? $"review-only: {reason}"
            : $"{item.Details}; review-only: {reason}";
        foreach (var child in item.Children)
            MarkReviewOnly(child, reason);
    }

    private static string? ResolveMainExecutable(InstalledProgram program)
    {
        var icon = program.DisplayIconPath?.Trim() ?? string.Empty;
        if (icon.Length == 0) return null;
        if (icon.StartsWith('"'))
        {
            var end = icon.IndexOf('"', 1);
            icon = end > 0 ? icon[1..end] : icon.Trim('"');
        }
        else
        {
            var comma = icon.LastIndexOf(',');
            if (comma > 0 && int.TryParse(icon[(comma + 1)..].Trim(), out _))
                icon = icon[..comma];
        }

        icon = Environment.ExpandEnvironmentVariables(icon.Trim());
        if (!icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !Path.IsPathFullyQualified(icon))
            return null;

        // An icon that points at the uninstaller says nothing about whether
        // the program itself is still there.
        var fileName = Path.GetFileName(icon);
        if (fileName.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(icon, program.UninstallerExecutablePath, StringComparison.OrdinalIgnoreCase))
            return null;

        return icon;
    }

    private static bool RegistryPathExists(string path)
    {
        try
        {
            var split = path.IndexOf('\\');
            if (split <= 0) return false;
            var hive = path[..split].ToUpperInvariant();
            var sub = path[(split + 1)..];
            var baseKey = hive switch
            {
                "HKLM" or "HKEY_LOCAL_MACHINE" => global::Microsoft.Win32.Registry.LocalMachine,
                "HKCU" or "HKEY_CURRENT_USER" => UserContext.Current.Hive,
                "HKU" or "HKEY_USERS" => global::Microsoft.Win32.Registry.Users,
                _ => null,
            };
            if (baseKey == null) return false;
            using var key = baseKey.OpenSubKey(sub);
            return key != null;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // Unreadable means we can't prove it's gone.
            return true;
        }
    }

    private static async Task<UninstallResult> RemovePortableFolderAsync(
        InstalledProgram program,
        UninstallResult result,
        CancellationToken ct)
    {
        if (program.PortableExeOnly)
            return await RemovePortableExecutableAsync(program, result, ct).ConfigureAwait(false);

        var request = new DeletionRequest(
            program.InstallLocation,
            IsDirectory: true,
            Operation: "portable-folder-uninstall");
        var deletion = await Task.Run(
            () => new DeletionExecutor().Execute(
                request,
                new DeleteOptions(UseRecycleBin: true),
                ct),
            ct).ConfigureAwait(false);

        result.Output = deletion.Outcome switch
        {
            DeletionOutcomeKind.Recycled =>
                $"Moved portable folder to the Recycle Bin: {program.InstallLocation}",
            DeletionOutcomeKind.Preview =>
                $"Dry-run: would move portable folder to the Recycle Bin: {program.InstallLocation}",
            _ => deletion.Reason ?? "Portable folder removal was not completed.",
        };
        result.ErrorOutput = deletion.Reason ?? string.Empty;
        result.FileItemsDeleted = deletion.IsConfirmed ? 1 : 0;
        result.Success = deletion.IsConfirmed || deletion.IsPreview;
        result.Outcome = deletion.IsPreview
            ? UninstallOutcome.Preview
            : deletion.IsConfirmed
                ? UninstallOutcome.Completed
                : deletion.Outcome is DeletionOutcomeKind.Skipped
                    ? UninstallOutcome.Skipped
                    : deletion.Outcome is DeletionOutcomeKind.Cancelled
                        ? UninstallOutcome.Cancelled
                        : UninstallOutcome.Failed;
        return result;
    }

    /// <summary>
    /// The files a portable exe sitting in a shared folder (Downloads,
    /// Desktop, a drive root) owns: the exe itself and the files beside it
    /// named after it (<c>tool.ini</c>, <c>tool.exe.config</c>, <c>tool.log</c>).
    /// Only settings, log and debug file types count, so <c>tool.pdf</c> or
    /// <c>tool.old.exe</c> in the same folder stays.
    /// </summary>
    internal static IReadOnlyList<string> GetPortableExecutableFiles(string exePath)
    {
        var folder = Path.GetDirectoryName(exePath);
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return Array.Empty<string>();
        var exeName = Path.GetFileName(exePath);
        var baseName = Path.GetFileNameWithoutExtension(exePath);
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { exeName };
        foreach (var suffix in PortableExeSuffixes) owned.Add(exeName + suffix);
        foreach (var extension in PortableCompanionExtensions) owned.Add(baseName + extension);

        var files = new List<string>();
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly))
        {
            if (owned.Contains(Path.GetFileName(file)))
                files.Add(file);
        }
        return files;
    }

    private static readonly string[] PortableExeSuffixes = [".config", ".manifest", ".log"];
    private static readonly string[] PortableCompanionExtensions = [".ini", ".cfg", ".config", ".log", ".pdb"];

    private static async Task<UninstallResult> RemovePortableExecutableAsync(
        InstalledProgram program,
        UninstallResult result,
        CancellationToken ct)
    {
        var exe = program.PortableExePath;
        var deletions = await Task.Run(() =>
        {
            var executor = new DeletionExecutor();
            var options = new DeleteOptions(UseRecycleBin: true);
            return GetPortableExecutableFiles(exe)
                .Select(file => executor.Execute(
                    new DeletionRequest(file, IsDirectory: false, Operation: "portable-exe-uninstall"),
                    options,
                    ct))
                .ToList();
        }, ct).ConfigureAwait(false);

        var exeResult = deletions.FirstOrDefault(d => d.Path.Equals(exe, StringComparison.OrdinalIgnoreCase));
        var removed = deletions.Count(d => d.IsConfirmed);
        result.FileItemsDeleted = removed;
        if (exeResult is null)
        {
            result.Outcome = UninstallOutcome.Skipped;
            result.Success = false;
            result.ErrorOutput = $"The portable executable is missing: {exe}";
            result.Output = result.ErrorOutput;
            return result;
        }

        result.Success = exeResult.IsConfirmed || exeResult.IsPreview;
        result.ErrorOutput = exeResult.IsConfirmed || exeResult.IsPreview ? string.Empty : exeResult.Reason ?? string.Empty;
        result.Output = exeResult.IsConfirmed
            ? $"Moved {DeepPurge.Core.Diagnostics.Plural.Of(removed, "file")} named after {Path.GetFileName(exe)} to the Recycle Bin. The folder was kept."
            : exeResult.Reason ?? "Portable executable removal was not completed.";
        result.Outcome = exeResult.IsPreview
            ? UninstallOutcome.Preview
            : exeResult.IsConfirmed
                ? UninstallOutcome.Completed
                : exeResult.Outcome is DeletionOutcomeKind.Skipped
                    ? UninstallOutcome.Skipped
                    : exeResult.Outcome is DeletionOutcomeKind.Cancelled
                        ? UninstallOutcome.Cancelled
                        : UninstallOutcome.Failed;
        return result;
    }

    public async Task<ScanResult> ForcedScanAsync(string programName, string? installFolder, ScanMode scanMode,
        CancellationToken ct = default)
    {
        var refusal = ForcedUninstallRefusal(programName, installFolder);
        if (refusal.Length > 0) throw new InvalidOperationException(refusal);

        var fakeProgram = new InstalledProgram
        {
            DisplayName = programName,
            InstallLocation = installFolder ?? "",
        };

        StatusChanged?.Invoke($"Forced scan for: {programName}");

        var registryLeftovers = await Task.Run(() => _registryScanner.ScanForLeftovers(fakeProgram, scanMode), ct);
        var fileLeftovers = await Task.Run(() => _fileScanner.ScanForLeftovers(fakeProgram, scanMode), ct);

        return new ScanResult
        {
            Program = fakeProgram,
            RegistryLeftovers = registryLeftovers,
            FileLeftovers = fileLeftovers,
            ScanTime = DateTime.Now,
            Mode = scanMode,
        };
    }

    /// <summary>
    /// Backwards-compatible overload with the simple tuple return.
    /// New callers should prefer the richer
    /// <see cref="DeleteLeftoversAsync(IEnumerable{LeftoverItem}, IEnumerable{LeftoverItem}, DeleteOptions, IProgress{DeleteProgress}?, CancellationToken)"/>.
    /// </summary>
    public async Task<(int regDeleted, int fileDeleted)> DeleteLeftoversAsync(
        IEnumerable<LeftoverItem> registryItems, IEnumerable<LeftoverItem> fileItems,
        bool moveFilesToRecycleBin = true, CancellationToken ct = default)
    {
        var options = new DeleteOptions(
            DryRun: false,
            SecureDelete: false,
            UseRecycleBin: moveFilesToRecycleBin);
        var (_, reg, file) = await DeleteLeftoversAsync(registryItems, fileItems, options, progress: null, ct)
            .ConfigureAwait(false);
        return (reg, file);
    }

    /// <summary>
    /// Full-featured leftover deletion with dry-run, secure-delete, and
    /// progress reporting. Returns a summary plus the (reg, file) counts
    /// for compatibility with existing VM code.
    /// </summary>
    public async Task<(DeleteSummary summary, int regDeleted, int fileDeleted)> DeleteLeftoversAsync(
        IEnumerable<LeftoverItem> registryItems,
        IEnumerable<LeftoverItem> fileItems,
        DeleteOptions options,
        IProgress<DeleteProgress>? progress = null,
        CancellationToken ct = default)
    {
        var regList = registryItems.Where(IsDeletable).ToList();
        var fileList = fileItems.Where(IsDeletable).ToList();
        var total = regList.Count + fileList.Count;

        return await Task.Run(() =>
        {
            var executor = new DeletionExecutor();
            var results = new List<DeletionResult>(total);
            int regDeleted = 0, fileDeleted = 0;
            int index = 0;

            foreach (var item in regList)
            {
                index++;
                var result = DeleteRegistryItem(item, options.DryRun);
                var deletionResult = ToDeletionResult(item, result);
                results.Add(deletionResult);
                if (deletionResult.IsConfirmed || deletionResult.IsPreview)
                {
                    regDeleted++;
                }
                else
                {
                    StatusChanged?.Invoke(
                        $"Skipped registry: {item.Path} - {result.Status} {result.ErrorMessage}");
                }

                progress?.Report(new DeleteProgress(
                    index,
                    total,
                    CurrentBytes(results, options.DryRun),
                    item.Path,
                    !deletionResult.IsConfirmed && !deletionResult.IsPreview));
            }

            foreach (var item in fileList)
            {
                index++;
                var request = new DeletionRequest(
                    item.Path,
                    item.Type == LeftoverType.Folder,
                    item.SizeBytes,
                    "uninstall-leftover");
                var deletionResult = executor.Execute(request, options, ct);
                results.Add(deletionResult);
                if (deletionResult.IsConfirmed || deletionResult.IsPreview)
                {
                    fileDeleted++;
                }
                else
                {
                    StatusChanged?.Invoke(
                        $"Failed to delete: {item.Path} - {deletionResult.Reason}");
                }

                progress?.Report(new DeleteProgress(
                    index,
                    total,
                    CurrentBytes(results, options.DryRun),
                    item.Path,
                    !deletionResult.IsConfirmed && !deletionResult.IsPreview));
            }

            var summary = DeleteSummary.FromResults(results, options.DryRun);
            var verb = options.DryRun ? "Would delete" : "Deleted";
            StatusChanged?.Invoke($"{verb} {regDeleted} registry entries and {fileDeleted} files/folders");

            return (
                summary,
                regDeleted,
                fileDeleted);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Sequentially uninstalls a batch of programs — the BCUninstaller bulk
    /// queue pattern, simplified. Emits a <paramref name="progress"/> event
    /// after each item and returns one UninstallResult per input.
    /// Uses the silent-switch database so unattended bulk runs don't block
    /// on GUI prompts.
    /// </summary>
    public async Task<List<UninstallResult>> UninstallBatchAsync(
        IReadOnlyList<InstalledProgram> programs,
        ScanMode scanMode,
        bool createRestorePoint = true,
        IProgress<DeleteProgress>? progress = null,
        bool dryRun = false,
        CancellationToken ct = default)
    {
        var results = new List<UninstallResult>(programs.Count);
        var batchPoint = new BatchRestorePoint(createRestorePoint);
        _batchInventory = InstalledProgramScanner.GetAllInstalledPrograms();
        var running = RunningProcessSnapshot.Capture();
        try
        {
            for (int i = 0; i < programs.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var program = programs[i];

                if (program.IsProtected || App.ProtectedPrograms.IsProtected(program.DisplayName))
                {
                    RemovalCapabilityInspector.Populate(program, silent: true);
                    var protectedResult = new UninstallResult
                    {
                        Success = false,
                        Outcome = UninstallOutcome.Unsupported,
                        Capability = program.RemovalCapability,
                        TrustFacts = program.UninstallerTrust,
                        CapabilityReason = "The program is protected by the application safety policy.",
                        ErrorOutput = "The program is protected by the application safety policy.",
                        UninstallerSkipped = true,
                    };
                    StatusChanged?.Invoke($"[{i + 1}/{programs.Count}] Skipping protected: {program.DisplayName}");
                    results.Add(protectedResult);
                    progress?.Report(new DeleteProgress(
                        i + 1,
                        programs.Count,
                        0,
                        program.DisplayName,
                        Skipped: true));
                    continue;
                }

                // A batch never closes programs for the user; a running one is
                // listed in the summary and left for an uninstall on its own.
                var busy = RunningProgramGuard.ProcessesOf(program, running);
                if (busy.Count > 0)
                {
                    RemovalCapabilityInspector.Populate(program, silent: true);
                    var reason = RunningProgramGuard.BatchSkipReason(busy);
                    results.Add(new UninstallResult
                    {
                        Success = false,
                        Outcome = UninstallOutcome.Skipped,
                        Capability = program.RemovalCapability,
                        TrustFacts = program.UninstallerTrust,
                        CapabilityReason = program.UninstallerTrust.Reason,
                        ErrorOutput = reason,
                        UninstallerSkipped = true,
                    });
                    StatusChanged?.Invoke($"[{i + 1}/{programs.Count}] Skipping {program.DisplayName}: {reason}");
                    progress?.Report(new DeleteProgress(i + 1, programs.Count, 0, program.DisplayName, Skipped: true));
                    continue;
                }

                StatusChanged?.Invoke($"[{i + 1}/{programs.Count}] {(dryRun ? "Previewing" : "Uninstalling")} {program.DisplayName}...");

                // Always run silent in a batch; otherwise the user has to click
                // through every installer.
                var result = await UninstallAsync(
                    program,
                    scanMode,
                    createRestorePoint: batchPoint.Needed,
                    runBuiltInUninstaller: true,
                    silent: true,
                    dryRun: dryRun,
                    ct: ct).ConfigureAwait(false);

                batchPoint.Observe(result);
                results.Add(result);
                progress?.Report(new DeleteProgress(
                    i + 1,
                    programs.Count,
                    0,
                    program.DisplayName,
                    Skipped: !result.Success));
            }
        }
        finally { _batchInventory = null; }

        return results;
    }

    private static bool IsDeletable(LeftoverItem item)
        => item.IsSelected && item.Confidence != LeftoverConfidence.Risky;

    // ═══════════════════════════════════════════════════════
    //  Uninstaller process orchestration
    // ═══════════════════════════════════════════════════════

    /// <summary>
    /// Runs the registered uninstaller. For Windows Installer it also returns
    /// the plain-language reason a failed run gave, read from its exit code
    /// and, when DeepPurge could keep one, its verbose log.
    /// </summary>
    private async Task<(int exitCode, string output, string error, string explanation)> RunUninstallerAsync(
        InstalledProgram program, string uninstallCommand, bool silent, CancellationToken ct)
    {
        var psi = BuildUninstallerStartInfo(uninstallCommand, silent);
        var (route, reason) = UninstallLaunchPolicy.Choose(program);
        if (route == UninstallLaunchRoute.Refused) return (-1, string.Empty, reason, string.Empty);

        // Only a msiexec DeepPurge itself runs elevated can write into the
        // protected log folder; one run as the desktop user would fail to
        // open the log (error 1622) and never start.
        var isMsi = MsiUninstallLog.IsMsiexec(psi);
        string? msiLog = null;
        if (isMsi &&
            route != UninstallLaunchRoute.OriginalUser &&
            MsiUninstallLog.TryCreateLogPath() is { } logPath &&
            MsiUninstallLog.TryAddLog(psi, logPath))
            msiLog = logPath;

        // Every process the uninstaller starts joins this job, so the wait
        // covers an NSIS uninstaller's %TEMP% copy and not just its stub.
        using var job = ProcessJob.TryCreate();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var run = route == UninstallLaunchRoute.OriginalUser
            // Per-user uninstallers run as their owner, so their writes land
            // in that user's profile and the admin token is never lent out.
            ? await RunProcessAsync(UninstallLaunchPolicy.ToOriginalUserCommand(psi) with { Job = job }, ct).ConfigureAwait(false)
            : await RunProcessAsync(psi, ct, forceRedirect: false, job).ConfigureAwait(false);

        if (job is not null)
            run = await WaitForJobAsync(job, run, UninstallerTimeout - clock.Elapsed, ct).ConfigureAwait(false);

        var explanation = isMsi && !UninstallerSuccessCodes.Contains(run.exitCode)
            ? MsiUninstallLog.Explain(run.exitCode, MsiUninstallLog.ReadTail(msiLog)) ?? string.Empty
            : string.Empty;
        return (run.exitCode, run.output, run.error, explanation);
    }

    /// <summary>
    /// After the launched process exits, waits for everything else in its job.
    /// Runs out of time or cancelled: ends what's left, like the launched process.
    /// </summary>
    internal async Task<(int exitCode, string output, string error)> WaitForJobAsync(
        ProcessJob job,
        (int exitCode, string output, string error) run,
        TimeSpan remaining,
        CancellationToken ct)
    {
        int active;
        try { active = job.ActiveProcessCount; }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Diagnostics.Log.Warn($"Couldn't read the uninstaller's job: {ex.Message}");
            return run;
        }
        if (active == 0) return run;

        StatusChanged?.Invoke($"Waiting for {active} process(es) the uninstaller started...");
        bool emptied;
        try
        {
            emptied = await job.WaitUntilEmptyAsync(remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            job.Terminate();
            return (-1, run.output, "Uninstaller was cancelled");
        }
        if (emptied) return run;

        job.Terminate();
        return (-1, run.output, "Uninstaller timed out while a process it started was still running");
    }

    /// <summary>How long to wait for a finished uninstaller's Uninstall entry to disappear.</summary>
    internal static TimeSpan UninstallEntryGrace { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Some uninstallers remove their Uninstall key a moment after the last
    /// process exits. Waits (bounded) for it so the leftover scan doesn't
    /// treat the program as still installed.
    /// </summary>
    private async Task WaitForUninstallEntryGoneAsync(InstalledProgram program, CancellationToken ct)
    {
        if (!Registry.RegistryDeletion.TryParseKeyPath(program.RegistryPath, out var parts)) return;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var announced = false;
        while (UninstallEntryExists(parts) && clock.Elapsed < UninstallEntryGrace)
        {
            if (!announced)
            {
                StatusChanged?.Invoke("Waiting for the uninstaller to remove its Uninstall entry...");
                announced = true;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
        }
    }

    private static bool UninstallEntryExists(Registry.RegistryPathParts parts)
    {
        try
        {
            using var hive = global::Microsoft.Win32.RegistryKey.OpenBaseKey(parts.Hive, global::Microsoft.Win32.RegistryView.Registry64);
            using var key = hive.OpenSubKey(parts.SubKey);
            return key is not null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private async Task<(int exitCode, string output, string error)> RunProcessAsync(
        ExternalProcessCommand command, CancellationToken ct)
    {
        var result = await ExternalProcessRunner.RunAsync(command with
        {
            Timeout = UninstallerTimeout,
            OutputLimitChars = 256 * 1024,
            ErrorLimitChars = 128 * 1024,
        }, ct: ct).ConfigureAwait(false);

        if (result.TimedOut) return (-1, result.Output, "Uninstaller timed out");
        if (result.Canceled) return (-1, result.Output, "Uninstaller was cancelled");
        if (!result.Started) return (-1, result.Output, $"Failed to launch uninstaller: {result.StartError}");
        return (result.ExitCode, result.Output, result.Error);
    }

    private async Task<(int exitCode, string output, string error)> RunProcessAsync(
        ProcessStartInfo psi, CancellationToken ct, bool forceRedirect, ProcessJob? job = null)
    {
        if (forceRedirect)
        {
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
        }

        using var process = new Process { StartInfo = psi };
        var output = new StringBuilder();
        var error = new StringBuilder();

        // Only subscribe to stdout/stderr when we actually redirected.
        // Interactive uninstallers left unredirected (silent=false) don't
        // surface through these streams; subscribing would be a no-op, but
        // BeginOutputReadLine throws InvalidOperationException against a
        // non-redirected stream.
        if (psi.RedirectStandardOutput)
            process.OutputDataReceived += (_, e) => { if (e.Data != null) output.AppendLine(e.Data); };
        if (psi.RedirectStandardError)
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) error.AppendLine(e.Data); };

        // Armed before Start so the limit covers the whole run.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(UninstallerTimeout);

        try
        {
            process.Start();
            // Joins straight after Start; an uninstaller that hands off to a
            // copy needs tens of milliseconds to write it first.
            if (job is not null && !job.TryAssign(process, out var jobReason))
                Diagnostics.Log.Warn($"The uninstaller didn't join its job: {jobReason}");
            if (psi.RedirectStandardOutput) process.BeginOutputReadLine();
            if (psi.RedirectStandardError)  process.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            return (-1, output.ToString(), $"Failed to launch uninstaller: {ex.Message}");
        }

        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* process may have already exited */ }
            return (-1, output.ToString(), "Uninstaller timed out or was cancelled");
        }

        return (process.ExitCode, output.ToString(), error.ToString());
    }

    private static ExternalProcessCommand? TryBuildNativePackageUninstaller(
        InstalledProgram program,
        bool silent,
        out string command,
        out string? error)
    {
        command = "";
        error = null;

        if (program.RemovalCapability == RemovalCapability.PackageManager &&
            !string.IsNullOrEmpty(program.WinGetProductCode))
        {
            var machineScope = !UninstallLaunchPolicy.IsPerUser(program);
            try
            {
                command = PackageManagerCommandBuilder.DescribeWingetProductCodeUninstallCommand(
                    program.WinGetProductCode, machineScope, silent);
                return PackageManagerCommandBuilder.CreateWingetProductCodeUninstallCommand(
                    program.WinGetProductCode, machineScope, silent);
            }
            catch (ArgumentException ex)
            {
                error = $"winget uninstall blocked for {program.DisplayName}: {ex.Message}";
                return null;
            }
        }

        if (string.IsNullOrWhiteSpace(program.PackageManager) ||
            string.IsNullOrWhiteSpace(program.PackageId))
            return null;

        if (!PackageManagerCommandBuilder.IsSupportedNativeUninstallManager(program.PackageManager))
            return null;

        try
        {
            command = PackageManagerCommandBuilder.DescribeNativeUninstallCommand(
                program.PackageManager,
                program.PackageId,
                silent);
            return PackageManagerCommandBuilder.CreateNativeUninstallCommand(
                program.PackageManager,
                program.PackageId,
                silent);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            error = $"Package-manager uninstall blocked for {program.DisplayName}: {ex.Message}";
            return null;
        }
    }

    private static string DescribeUninstallPreview(InstalledProgram program, bool silent)
    {
        var native = TryBuildNativePackageUninstaller(program, silent, out var command, out var nativeError);
        if (native != null) return $"Dry-run: would run {command}";
        if (!string.IsNullOrWhiteSpace(nativeError)) return $"Dry-run: {nativeError}";

        if (program.HasUninstaller)
        {
            var (uninstallCmd, runsSilent) = ChooseUninstallCommand(program, silent);
            if (string.IsNullOrWhiteSpace(uninstallCmd)) return "Dry-run: no uninstall command registered.";
            return silent && !runsSilent
                ? $"Dry-run: no silent switch is known, so the registered uninstaller would open for you to finish: {uninstallCmd}"
                : $"Dry-run: would run registered uninstaller: {uninstallCmd}";
        }

        return "Dry-run: no uninstall command registered.";
    }

    /// <summary>
    /// The command to run and whether it runs silently. When silent was asked
    /// for but no silent form is known, the registered uninstaller runs once,
    /// visibly, rather than with a guessed switch.
    /// </summary>
    internal static (string Command, bool Silent) ChooseUninstallCommand(InstalledProgram program, bool silent)
    {
        if (silent &&
            SilentSwitchDatabase.TryResolveSilentCommand(program, out var quiet) &&
            !string.IsNullOrWhiteSpace(quiet))
            return (quiet, true);
        return (program.UninstallString ?? "", false);
    }

    /// <summary>
    /// Turn an arbitrary uninstall string into a concrete ProcessStartInfo.
    ///
    /// Silent-mode behaviour:
    ///   silent=true  → hide the console window, redirect stdout/stderr so
    ///                  we can capture exit output cleanly for bulk runs
    ///   silent=false → leave the window visible and DO NOT redirect stdout,
    ///                  because GUI uninstallers (NSIS, InnoSetup) that don't
    ///                  use stdout will hang indefinitely when we pipe them.
    ///
    /// Handles:
    ///   - Quoted paths: `"C:\foo\unins.exe" /S`
    ///   - MsiExec, bare or by full path (/I→/X rewrite happens in SilentSwitchDatabase)
    ///   - Unquoted absolute paths with spaces: split at an existing executable
    ///
    /// Relative paths and shell command lines are rejected. The elevated
    /// process must never ask cmd.exe or the Windows search order to decide
    /// which registered uninstaller executable was intended.
    /// </summary>
    internal static ProcessStartInfo BuildUninstallerStartInfo(string uninstallCommand, bool silent = false)
    {
        if (string.IsNullOrWhiteSpace(uninstallCommand))
            throw new ArgumentException("Uninstall command is empty.", nameof(uninstallCommand));

        var trimmed = uninstallCommand.Trim();

        ProcessStartInfo Tune(ProcessStartInfo psi)
        {
            psi.UseShellExecute        = false;
            psi.CreateNoWindow         = silent;
            psi.RedirectStandardOutput = silent;
            psi.RedirectStandardError  = silent;
            return psi;
        }

        // MSI special case — always route through msiexec.exe so we can trust the path.
        if (MsiCommandLine.TryParse(trimmed, out var msi))
        {
            return Tune(new ProcessStartInfo
            {
                FileName = WindowsExecutableResolver.ResolveSystemHelper("msiexec.exe"),
                Arguments = msi.Arguments,
            });
        }

        // Quoted path: `"C:\foo\unins.exe" /S`
        if (trimmed.StartsWith('"'))
        {
            var end = trimmed.IndexOf('"', 1);
            if (end > 0)
            {
                var exe = trimmed[1..end];
                if (!Path.IsPathFullyQualified(exe))
                    throw new InvalidOperationException(
                        "Registered uninstaller paths must be absolute.");
                var args = trimmed[(end + 1)..].Trim();
                return Tune(new ProcessStartInfo
                {
                    FileName = Path.GetFullPath(exe),
                    Arguments = args,
                });
            }
        }

        // Unquoted, no spaces — run directly.
        if (!trimmed.Contains(' '))
        {
            if (!Path.IsPathFullyQualified(trimmed))
                throw new InvalidOperationException(
                    "Registered uninstaller paths must be absolute.");
            return Tune(new ProcessStartInfo { FileName = Path.GetFullPath(trimmed) });
        }

        // Some legacy registry entries omit quotes around an absolute Program
        // Files path. Resolve the longest existing executable prefix without
        // invoking a command interpreter.
        if (TrySplitUnquotedExecutable(trimmed, out var executable, out var arguments))
        {
            return Tune(new ProcessStartInfo
            {
                FileName = executable,
                Arguments = arguments,
            });
        }

        throw new InvalidOperationException(
            "Registered uninstaller command is ambiguous or does not name an absolute executable.");
    }

    private static bool TrySplitUnquotedExecutable(
        string command,
        out string executable,
        out string arguments)
    {
        executable = "";
        arguments = "";
        var searchFrom = 0;
        while (searchFrom < command.Length)
        {
            var extensionIndex = command.IndexOf(
                ".exe",
                searchFrom,
                StringComparison.OrdinalIgnoreCase);
            if (extensionIndex < 0) return false;

            var end = extensionIndex + 4;
            var candidate = command[..end].Trim();
            if (Path.IsPathFullyQualified(candidate))
            {
                candidate = Path.GetFullPath(candidate);
                if (File.Exists(candidate))
                {
                    executable = candidate;
                    arguments = command[end..].Trim();
                    return true;
                }
            }

            searchFrom = end;
        }

        return false;
    }

    // ═══════════════════════════════════════════════════════
    //  Deletion primitives
    // ═══════════════════════════════════════════════════════

    private static RegistryDeletionResult DeleteRegistryItem(
        LeftoverItem item,
        bool dryRun)
        => item.Type == LeftoverType.RegistryValue
            ? item.RegistryValueName.Length > 0
                ? RegistryDeletion.DeleteNamedValue(item.RegistryKeyPath, item.RegistryValueName, "uninstall-leftover", dryRun)
                : RegistryDeletion.DeleteValue(item.Path, "uninstall-leftover", dryRun)
            : RegistryDeletion.DeleteKeyTree(item.Path, "uninstall-leftover", dryRun);

    private static DeletionResult ToDeletionResult(
        LeftoverItem item,
        RegistryDeletionResult result)
    {
        var outcome = result.Status switch
        {
            RegistryDeletionStatus.DryRun => DeletionOutcomeKind.Preview,
            RegistryDeletionStatus.Deleted => DeletionOutcomeKind.PermanentlyDeleted,
            RegistryDeletionStatus.SkippedMissing or
            RegistryDeletionStatus.SkippedMalformedPath or
            RegistryDeletionStatus.SkippedUnsafePath or
            RegistryDeletionStatus.SkippedSymlink or
            RegistryDeletionStatus.SkippedDrift => DeletionOutcomeKind.Skipped,
            _ => DeletionOutcomeKind.Failed,
        };
        return new DeletionResult(
            item.Path,
            outcome,
            item.SizeBytes,
            "uninstall-leftover",
            result.ErrorMessage ?? result.Status.ToString(),
            Recoverable: result.Deleted);
    }

    private static long CurrentBytes(
        IReadOnlyList<DeletionResult> results,
        bool dryRun)
        => dryRun
            ? results.Where(r => r.IsPreview).Sum(r => r.SizeBytes)
            : results.Where(r => r.IsConfirmed).Sum(r => r.SizeBytes);
}

/// <summary>
/// One restore point per batch, since Windows makes at most one a day. It's
/// taken by the first program that actually reaches its uninstaller, so a
/// program that's refused or not found first doesn't use it up, and later
/// programs report the batch's point as theirs.
/// </summary>
internal sealed class BatchRestorePoint(bool wanted)
{
    private RestorePointResult? _point;

    public bool Needed { get; private set; } = wanted;

    public void Observe(UninstallResult result)
    {
        if (result.RestorePoint is { } point)
        {
            if (point.Covered) _point = point;
            // A cancelled point (nothing ran) leaves the next program to try;
            // any other outcome, failure included, settles it for the batch.
            if (!point.WasCancelled) Needed = false;
        }
        else if (!Needed && _point is not null)
        {
            result.RestorePoint = _point;
        }
    }
}
