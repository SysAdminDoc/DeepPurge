using System.ComponentModel;
using System.Runtime.CompilerServices;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.Models;

public class LeftoverItem : INotifyPropertyChanged
{
    private bool _isSelected;
    private bool _isExpanded;

    public string Path { get; set; } = string.Empty;
    public string DisplayPath { get; set; } = string.Empty;

    /// <summary>
    /// For a registry value whose name holds backslashes (MuiCache rows are
    /// full paths), the key and value name. When set, deletion uses these
    /// instead of splitting <see cref="Path"/> at its last backslash.
    /// </summary>
    public string RegistryKeyPath { get; set; } = string.Empty;
    public string RegistryValueName { get; set; } = string.Empty;

    public LeftoverType Type { get; set; }
    public LeftoverConfidence Confidence { get; set; }
    public long SizeBytes { get; set; }
    public string Details { get; set; } = string.Empty;
    public List<LeftoverItem> Children { get; set; } = new();
    public List<LeftoverEvidence> Evidence { get; set; } = new();
    public List<OwnershipConflict> OwnershipConflicts { get; set; } = new();
    public bool IsAutoRemovalEligible { get; set; }

    public bool IsReviewOnly => !IsAutoRemovalEligible;

    public string EvidenceDisplay => Evidence.Count == 0
        ? ""
        : string.Join(", ", Evidence.Select(e => $"{e.Source} ({e.Strength})"));

    public string OwnershipDisplay => IsAutoRemovalEligible
        ? "Auto-removable"
        : OwnershipConflicts.Count > 0
            ? $"Review-only: {DeepPurge.Core.Diagnostics.Plural.Of(OwnershipConflicts.Count, "conflict")}"
            : "Review-only";

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set { _isExpanded = value; OnPropertyChanged(); }
    }

    public string SizeDisplay
    {
        get
        {
            if (SizeBytes <= 0) return "";
            if (SizeBytes < 1024) return $"{SizeBytes} B";
            double kb = SizeBytes / 1024.0;
            if (kb < 1024) return $"{kb:F1} KB";
            double mb = kb / 1024.0;
            if (mb < 1024) return $"{mb:F1} MB";
            return $"{mb / 1024.0:F2} GB";
        }
    }

    public string TypeIcon => Type switch
    {
        LeftoverType.RegistryKey => "\uE8F1",
        LeftoverType.RegistryValue => "\uE8F1",
        LeftoverType.File => "\uE8A5",
        LeftoverType.Folder => "\uE8B7",
        LeftoverType.Service => "\uE912",
        LeftoverType.ScheduledTask => "\uE823",
        _ => "\uE8A5"
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public enum LeftoverType
{
    RegistryKey,
    RegistryValue,
    File,
    Folder,
    Service,
    ScheduledTask
}

public enum LeftoverConfidence
{
    Safe,       // Bold - high confidence, safe to delete
    Moderate,   // Normal - probably safe but review recommended
    Risky,      // Red/excluded - could affect other programs or system
    Info        // Gray - shown for context only, not deletable
}

public enum EvidenceStrength
{
    Weak,
    Supporting,
    Strong,
}

public sealed record LeftoverEvidence(
    string Source,
    string Value,
    EvidenceStrength Strength);

public sealed record OwnershipConflict(
    string OwnerDisplayName,
    string OwnerIdentity,
    string CandidatePath,
    string Reason);

public sealed record LeftoverOwnershipDecision(
    IReadOnlyList<LeftoverEvidence> Evidence,
    IReadOnlyList<OwnershipConflict> Conflicts,
    bool ProtectedBySystem,
    bool AutoRemovalEligible,
    string ReviewReason);

/// <summary>
/// Final ownership gate for leftover candidates. Discovery scanners can offer
/// hints, but only this policy decides whether a candidate may be selected for
/// automatic removal.
/// </summary>
public static class LeftoverOwnershipGate
{
    private static readonly string WindowsDirectory =
        Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static readonly string SystemDirectory = Environment.SystemDirectory;
    private static readonly string ProgramDataWindows = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Microsoft",
        "Windows");

    private static readonly string[] ProtectedRegistryRoots =
    {
        @"HKLM\SOFTWARE\Microsoft\Windows",
        @"HKLM\SOFTWARE\Microsoft\Windows NT",
        @"HKLM\SOFTWARE\Classes",
        @"HKLM\SYSTEM\CurrentControlSet",
        @"HKLM\SOFTWARE\Policies",
        @"HKCU\SOFTWARE\Microsoft\Windows",
        @"HKCU\SOFTWARE\Policies",
    };

    public static LeftoverOwnershipDecision Evaluate(
        InstalledProgram targetProgram,
        string candidatePath,
        IEnumerable<InstalledProgram> installedPrograms,
        IEnumerable<LeftoverEvidence>? evidence = null,
        IEnumerable<RunningProcessInfo>? runningProcesses = null)
    {
        var signals = evidence?.ToList() ?? new List<LeftoverEvidence>();
        var conflicts = new List<OwnershipConflict>();
        var protectedBySystem = false;
        var isRegistryPath = LooksLikeRegistryPath(candidatePath);

        if (isRegistryPath)
        {
            protectedBySystem = ProtectedRegistryRoots.Any(root =>
                candidatePath.StartsWith(root, StringComparison.OrdinalIgnoreCase)) ||
                !SafetyGuard.IsRegistryPathSafeToDelete(candidatePath);
        }
        else if (TryNormalizePath(candidatePath, out var normalizedCandidate))
        {
            protectedBySystem = IsSystemPath(normalizedCandidate) ||
                                !SafetyGuard.IsPathSafeToDelete(normalizedCandidate);

            if (!string.IsNullOrWhiteSpace(targetProgram.InstallLocation) &&
                IsUnder(normalizedCandidate, targetProgram.InstallLocation))
            {
                signals.Add(new LeftoverEvidence(
                    "InstallLocation",
                    targetProgram.InstallLocation,
                    EvidenceStrength.Strong));
            }

            foreach (var other in installedPrograms)
            {
                if (ReferenceEquals(other, targetProgram) ||
                    SameIdentity(other, targetProgram))
                    continue;
                if (string.IsNullOrWhiteSpace(other.InstallLocation) ||
                    !TryNormalizePath(other.InstallLocation, out var otherInstall))
                    continue;
                if (IsUnder(normalizedCandidate, otherInstall))
                {
                    conflicts.Add(new OwnershipConflict(
                        other.DisplayName,
                        other.RegistryPath,
                        candidatePath,
                        $"Candidate is inside another installed product's install root: {otherInstall}"));
                }
                else if (IsUnder(otherInstall, normalizedCandidate))
                {
                    // Deleting a parent folder takes the other product with it
                    // (a Forced Uninstall pointed at D:\Apps when D:\Apps\Editor is installed).
                    conflicts.Add(new OwnershipConflict(
                        other.DisplayName,
                        other.RegistryPath,
                        candidatePath,
                        $"Candidate contains another installed product's install root: {otherInstall}"));
                }
            }

            foreach (var process in runningProcesses ?? Array.Empty<RunningProcessInfo>())
            {
                var reason = RunningProcessConflict(targetProgram, normalizedCandidate, process);
                if (reason.Length == 0) continue;
                conflicts.Add(new OwnershipConflict(
                    process.Label,
                    process.ImagePath,
                    candidatePath,
                    reason));
            }
        }
        else
        {
            protectedBySystem = true;
        }

        if (isRegistryPath)
        {
            foreach (var other in installedPrograms)
            {
                if (ReferenceEquals(other, targetProgram) ||
                    SameIdentity(other, targetProgram))
                    continue;
                if (!string.IsNullOrWhiteSpace(other.RegistryPath) &&
                    IsRegistryDescendant(candidatePath, other.RegistryPath))
                {
                    conflicts.Add(new OwnershipConflict(
                        other.DisplayName,
                        other.RegistryPath,
                        candidatePath,
                        "Candidate is owned by another installed product's registry branch."));
                }
            }
        }

        var strongSignals = signals.Count(s => s.Strength == EvidenceStrength.Strong);
        var supportingSignals = signals.Count(s => s.Strength == EvidenceStrength.Supporting);
        var hasWeakEvidence = strongSignals == 0 && supportingSignals < 2;
        var autoRemovalEligible = !protectedBySystem &&
                                  conflicts.Count == 0 &&
                                  !hasWeakEvidence;

        var reviewReason = protectedBySystem
            ? "Protected Windows/system path or policy scope."
            : conflicts.Count > 0
                ? "Ownership conflicts with another installed product."
                : hasWeakEvidence
                    ? "Only weak or single-source ownership evidence is available."
                    : string.Empty;

        return new LeftoverOwnershipDecision(
            signals,
            conflicts,
            protectedBySystem,
            autoRemovalEligible,
            reviewReason);
    }

    private static readonly string[] DataRoots =
    {
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
    };

    // Image folder names too generic to stand for a program in AppData.
    private static readonly HashSet<string> GenericFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "app", "apps", "application", "current", "x64", "x86", "amd64", "win64", "win32", "program", "programs",
    };

    /// <summary>
    /// Why a running program makes this candidate unsafe, or empty. A candidate
    /// is in use when it is, holds, or sits inside the program's image folder,
    /// or sits in an AppData or ProgramData folder named after it (an app run
    /// from C:\Tools\Foo keeps its credentials in %APPDATA%\Foo). The target's
    /// own processes don't count; the running-program warning covers them.
    /// </summary>
    internal static string RunningProcessConflict(
        InstalledProgram targetProgram,
        string normalizedCandidate,
        RunningProcessInfo process)
    {
        if (!TryNormalizePath(process.Folder, out var processFolder)) return string.Empty;
        if (IsTargetProcess(targetProgram, processFolder, process)) return string.Empty;

        if (IsUnder(normalizedCandidate, processFolder) || IsUnder(processFolder, normalizedCandidate))
            return $"Used by running {process.Label}, which runs from {processFolder}";

        var names = new[] { Path.GetFileName(processFolder), process.ExeName, process.ProductName.Trim() }
            .Where(n => n.Length >= 3 && !GenericFolderNames.Contains(n))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var root in DataRoots)
        {
            if (string.IsNullOrEmpty(root) || !TryNormalizePath(root, out var normalizedRoot)) continue;
            if (!normalizedCandidate.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;
            // First or second level covers both %APPDATA%\Foo and %LOCALAPPDATA%\Vendor\Foo.
            var segments = normalizedCandidate[(normalizedRoot.Length + 1)..]
                .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            var match = segments.Take(2).FirstOrDefault(names.Contains);
            if (match != null)
                return $"Used by running {process.Label}: its data folder {Path.Combine(normalizedRoot, match)} matches the running program";
        }
        return string.Empty;
    }

    private static bool IsTargetProcess(InstalledProgram target, string processFolder, RunningProcessInfo process)
    {
        if (!string.IsNullOrWhiteSpace(target.InstallLocation) &&
            TryNormalizePath(target.InstallLocation.Trim().Trim('"'), out var targetInstall) &&
            IsUnder(processFolder, targetInstall))
            return true;
        return !string.IsNullOrWhiteSpace(process.ProductName) &&
               !string.IsNullOrWhiteSpace(target.DisplayName) &&
               process.ProductName.Trim().Equals(target.DisplayName.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool SameIdentity(InstalledProgram left, InstalledProgram right)
    {
        if (!string.IsNullOrWhiteSpace(left.RegistryPath) &&
            !string.IsNullOrWhiteSpace(right.RegistryPath))
            return left.RegistryPath.Equals(right.RegistryPath, StringComparison.OrdinalIgnoreCase);
        return left.DisplayName.Equals(right.DisplayName, StringComparison.OrdinalIgnoreCase) &&
               left.Publisher.Equals(right.Publisher, StringComparison.OrdinalIgnoreCase) &&
               left.InstallLocation.Equals(right.InstallLocation, StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeRegistryPath(string path)
        => ProtectedRegistryRoots.Any(root =>
               path.StartsWith(root[..Math.Min(root.Length, 4)], StringComparison.OrdinalIgnoreCase)) ||
           path.StartsWith("HKLM\\", StringComparison.OrdinalIgnoreCase) ||
           path.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase) ||
           path.StartsWith("HKCR\\", StringComparison.OrdinalIgnoreCase) ||
           path.StartsWith("HKU\\", StringComparison.OrdinalIgnoreCase);

    private static bool IsRegistryDescendant(string candidate, string owner)
        => candidate.Equals(owner, StringComparison.OrdinalIgnoreCase) ||
           candidate.StartsWith(owner.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private static bool TryNormalizePath(string path, out string normalized)
    {
        normalized = string.Empty;
        try
        {
            if (!Path.IsPathFullyQualified(path)) return false;
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            return true;
        }
        catch { return false; }
    }

    private static bool IsUnder(string path, string root)
    {
        if (!TryNormalizePath(root, out var normalizedRoot)) return false;
        // A drive root keeps its separator ("C:\"), so don't add a second one.
        var prefix = Path.EndsInDirectorySeparator(normalizedRoot)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;
        return path.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSystemPath(string path)
        => IsUnder(path, WindowsDirectory) ||
           IsUnder(path, SystemDirectory) ||
           IsUnder(path, ProgramDataWindows) ||
           path.Equals(Path.GetPathRoot(path)?.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
}

public class ScanResult
{
    public InstalledProgram Program { get; set; } = new();
    public List<LeftoverItem> RegistryLeftovers { get; set; } = new();
    public List<LeftoverItem> FileLeftovers { get; set; } = new();
    public int TotalLeftovers => RegistryLeftovers.Count + FileLeftovers.Count;
    public long TotalSizeBytes => FileLeftovers.Sum(f => f.SizeBytes);
    public DateTime ScanTime { get; set; } = DateTime.Now;
    public ScanMode Mode { get; set; }
    public TimeSpan ScanDuration { get; set; }
}

public enum ScanMode
{
    Safe,
    Moderate,
    Advanced
}

public class UninstallResult
{
    public bool Success { get; set; }
    public UninstallOutcome Outcome { get; set; } = UninstallOutcome.Failed;
    public RemovalCapability Capability { get; set; } = RemovalCapability.Unsupported;
    public UninstallerTrustFacts TrustFacts { get; set; } = UninstallerTrustFacts.Empty;
    public string CapabilityReason { get; set; } = string.Empty;
    public int ExitCode { get; set; }
    /// <summary>The uninstaller finished but needs a restart (3010), or started one (1641).</summary>
    public bool RebootRequested => Success && ExitCode is 3010 or 1641;
    public string Output { get; set; } = string.Empty;
    public string ErrorOutput { get; set; } = string.Empty;
    /// <summary>Why a failed uninstall failed, in plain words, when the uninstaller said (Windows Installer only).</summary>
    public string FailureExplanation { get; set; } = string.Empty;
    public bool UninstallerSkipped { get; set; }
    public ScanResult? LeftoverScan { get; set; }
    /// <summary>Why removal couldn't be confirmed; empty when it was.</summary>
    public string RemovalUnconfirmedReason { get; set; } = string.Empty;
    public int RegistryItemsDeleted { get; set; }
    public int FileItemsDeleted { get; set; }
    public bool IsPreview => Outcome == UninstallOutcome.Preview;

    /// <summary>The restore point that covers this uninstall, or why none does; null when none was asked for.</summary>
    public RestorePointResult? RestorePoint { get; set; }
}

public enum UninstallOutcome
{
    Preview,
    Completed,
    Skipped,
    Failed,
    Unsupported,
    Cancelled,
}
