using System.ComponentModel;
using System.Runtime.CompilerServices;
using DeepPurge.Core.Security;

namespace DeepPurge.Core.Models;

public class InstalledProgram : INotifyPropertyChanged
{
    private bool _isSelected;
    private object? _icon;
    private string _displayVersion = string.Empty;
    private long _actualSizeBytes = -1;
    private DateTime? _lastUsedDate;
    private string _packageManager = string.Empty;
    private string _packageId = string.Empty;
    private string _upgradeAvailable = string.Empty;
    private bool _isSuspectedBundleware;
    private int _oemBloatScore;
    private string _oemBloatReason = string.Empty;
    private bool _isSecurityProduct;

    public string RegistryKeyName { get; set; } = string.Empty;
    public string RegistryPath { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string DisplayVersion
    {
        get => _displayVersion;
        set { _displayVersion = value ?? string.Empty; OnPropertyChanged(); }
    }
    public string Publisher { get; set; } = string.Empty;
    public string InstallLocation { get; set; } = string.Empty;
    public string InstallDate { get; set; } = string.Empty;
    public string UninstallString { get; set; } = string.Empty;
    public string QuietUninstallString { get; set; } = string.Empty;
    public string DisplayIconPath { get; set; } = string.Empty;
    public long EstimatedSizeKB { get; set; }
    public long ActualSizeBytes
    {
        get => _actualSizeBytes;
        set { _actualSizeBytes = value; OnPropertyChanged(); OnPropertyChanged(nameof(EstimatedSizeDisplay)); }
    }
    public DateTime? LastUsedDate
    {
        get => _lastUsedDate;
        set { _lastUsedDate = value; OnPropertyChanged(); OnPropertyChanged(nameof(LastUsedDisplay)); }
    }
    public bool IsSystemComponent { get; set; }
    public bool IsWindowsInstaller { get; set; }
    public string ParentKeyName { get; set; } = string.Empty;
    public RegistrySource Source { get; set; }

    /// <summary>
    /// The SID of the user whose hive holds a per-user (HKCU or HKU\&lt;SID&gt;)
    /// Uninstall entry; empty for machine-wide entries. Its uninstaller runs
    /// with that user's token, never the admin one.
    /// </summary>
    public string OwnerSid { get; set; } = string.Empty;

    /// <summary>winget's package id from the entry's own WinGetPackageIdentifier value; empty when winget didn't write one.</summary>
    public string WinGetPackageIdentifier { get; set; } = string.Empty;

    /// <summary>
    /// The Uninstall key name, set only when winget provably registered the
    /// entry (it wrote WinGetPackageIdentifier, or the uninstall string is
    /// exactly <c>winget uninstall --product-code</c> with this key's name).
    /// Every entry has a key name, so the name alone proves nothing.
    /// </summary>
    public string WinGetProductCode { get; set; } = string.Empty;

    /// <summary>The executable a portable app was found by.</summary>
    public string PortableExePath { get; set; } = string.Empty;

    /// <summary>
    /// True when the portable executable sits directly in a scan root such as
    /// Downloads or Desktop. Its folder isn't the app's own, so removal takes
    /// only the executable and the files named after it, and
    /// <see cref="InstallLocation"/> stays empty.
    /// </summary>
    public bool PortableExeOnly { get; set; }

    /// <summary>
    /// Non-empty when a package manager (winget, scoop, chocolatey) also
    /// tracks this program. Populated by <c>PackageManagerScanner.EnrichAsync</c>.
    /// </summary>
    public string PackageManager
    {
        get => _packageManager;
        set { _packageManager = value ?? string.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(SourceDisplay)); }
    }
    public string PackageId
    {
        get => _packageId;
        set { _packageId = value ?? string.Empty; OnPropertyChanged(); }
    }
    public string UpgradeAvailable
    {
        get => _upgradeAvailable;
        set { _upgradeAvailable = value ?? string.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(SourceDisplay)); }
    }

    /// <summary>
    /// True when enrichment gave this registry program its package identity
    /// by name. The next enrichment clears it first, so an identity never
    /// outlives the scan that found it.
    /// </summary>
    internal bool PackageMatchedByName { get; set; }

    /// <summary>
    /// Why a package manager's record wasn't used for this program (a name
    /// several programs share, or a version that doesn't match); empty when
    /// nothing was refused.
    /// </summary>
    public string PackageMatchNote
    {
        get => _packageMatchNote;
        set { _packageMatchNote = value ?? string.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(RemovalFactsDisplay)); }
    }
    private string _packageMatchNote = string.Empty;

    private RemovalCapability _removalCapability = RemovalCapability.Unsupported;
    private string _removalSourceIdentity = string.Empty;
    private UninstallerTrustFacts _uninstallerTrust = UninstallerTrustFacts.Empty;
    private string _uninstallerExecutablePath = string.Empty;
    private string _uninstallerArguments = string.Empty;
    private string _uninstallerOwner = string.Empty;
    private string _uninstallerPublisher = string.Empty;
    private string _uninstallerRisk = global::DeepPurge.Core.Models.UninstallerRisk.Unknown.ToString();

    public RemovalCapability RemovalCapability
    {
        get => _removalCapability;
        set { _removalCapability = value; OnPropertyChanged(); OnPropertyChanged(nameof(CapabilityDisplay)); OnPropertyChanged(nameof(RemovalFactsDisplay)); OnPropertyChanged(nameof(RemovalSupported)); OnPropertyChanged(nameof(CanUninstall)); OnPropertyChanged(nameof(RemovalStatus)); }
    }

    public string RemovalSourceIdentity
    {
        get => _removalSourceIdentity;
        set { _removalSourceIdentity = value ?? string.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(RemovalFactsDisplay)); }
    }

    public UninstallerTrustFacts UninstallerTrust
    {
        get => _uninstallerTrust;
        set { _uninstallerTrust = value ?? UninstallerTrustFacts.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(ActionTrustDisplay)); OnPropertyChanged(nameof(SignatureDisplay)); OnPropertyChanged(nameof(SignatureStatus)); OnPropertyChanged(nameof(RemovalFactsDisplay)); OnPropertyChanged(nameof(RemovalSupported)); OnPropertyChanged(nameof(CanUninstall)); OnPropertyChanged(nameof(RemovalStatus)); }
    }

    public string UninstallerExecutablePath
    {
        get => _uninstallerExecutablePath;
        set { _uninstallerExecutablePath = value ?? string.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(RemovalFactsDisplay)); }
    }

    public string UninstallerArguments
    {
        get => _uninstallerArguments;
        set { _uninstallerArguments = value ?? string.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(RemovalFactsDisplay)); }
    }

    public string UninstallerOwner
    {
        get => _uninstallerOwner;
        set { _uninstallerOwner = value ?? string.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(RemovalFactsDisplay)); }
    }

    public string UninstallerPublisher
    {
        get => _uninstallerPublisher;
        set { _uninstallerPublisher = value ?? string.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(RemovalFactsDisplay)); }
    }

    public string UninstallerRisk
    {
        get => _uninstallerRisk;
        set { _uninstallerRisk = value ?? string.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(RemovalFactsDisplay)); }
    }

    public string CapabilityDisplay => RemovalCapability switch
    {
        RemovalCapability.NativeUninstaller => "Native uninstaller",
        RemovalCapability.PackageManager => "Package manager",
        RemovalCapability.PortableFolder => "Portable folder",
        RemovalCapability.GameLauncher => "Game launcher",
        _ => "Unsupported",
    };
    public string ActionTrustDisplay => UninstallerTrust.ReviewDisplay;
    public string RemovalFactsDisplay =>
        $"{CapabilityDisplay} | source={RemovalSourceIdentity} | " +
        $"action={UninstallerExecutablePath} {UninstallerArguments}".TrimEnd() +
        $" | signature={UninstallerTrust.SignatureDisplay} | " +
        $"publisher={DisplayOrUnknown(UninstallerPublisher)} | " +
        $"owner={DisplayOrUnknown(UninstallerOwner)} | " +
        $"risk={UninstallerRisk} | {UninstallerTrust.Reason}" +
        (PackageMatchNote.Length > 0 ? $" | {PackageMatchNote}" : "");
    public bool RemovalSupported => !IsProtected &&
        RemovalCapability != RemovalCapability.Unsupported &&
        UninstallerTrust.IsActionAvailable;
    public bool CanUninstall => RemovalSupported;
    public string RemovalStatus => RemovalSupported
        ? IsSecurityProduct
            ? Security.SecurityProductCatalog.Reason
            : UninstallerTrust.Risk is global::DeepPurge.Core.Models.UninstallerRisk.Low
                ? "Ready"
                : $"Review: {UninstallerTrust.RiskDisplay}"
        : $"Unsupported: {UninstallerTrust.Reason}";

    /// <summary>
    /// True when the program is an antivirus product registered with Windows
    /// Security Center. Its own uninstaller still runs when started on its
    /// own, interactively; batch, silent, CLI and forced removal skip it.
    /// </summary>
    public bool IsSecurityProduct
    {
        get => _isSecurityProduct;
        set
        {
            if (_isSecurityProduct == value) return;
            _isSecurityProduct = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RemovalStatus));
        }
    }

    /// <summary>
    /// The registered uninstaller executable isn't on disk, so the entry can
    /// only be cleaned up through Forced Uninstall. The Programs view's Broken
    /// filter lists these.
    /// </summary>
    public bool UninstallerMissing { get; set; }

    private string _changeNote = string.Empty;
    /// <summary>
    /// "Came back after removal on ...", "New since ..." or "Updated from ...",
    /// from the removal history and the last inventory snapshot; empty when
    /// nothing changed. The Programs view's Changed filter lists these.
    /// </summary>
    public string ChangeNote
    {
        get => _changeNote;
        set { _changeNote = value ?? string.Empty; OnPropertyChanged(); }
    }

    internal void OnRemovalFactsChanged()
    {
        OnPropertyChanged(nameof(CapabilityDisplay));
        OnPropertyChanged(nameof(ActionTrustDisplay));
        OnPropertyChanged(nameof(SignatureDisplay));
        OnPropertyChanged(nameof(SignatureStatus));
        OnPropertyChanged(nameof(RemovalFactsDisplay));
        OnPropertyChanged(nameof(RemovalSupported));
        OnPropertyChanged(nameof(CanUninstall));
        OnPropertyChanged(nameof(RemovalStatus));
    }

    public object? Icon
    {
        get => _icon;
        set { _icon = value; OnPropertyChanged(); }
    }

    private bool _isProtected;

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    public bool IsProtected
    {
        get => _isProtected;
        set { _isProtected = value; OnPropertyChanged(); OnPropertyChanged(nameof(RemovalSupported)); OnPropertyChanged(nameof(CanUninstall)); OnPropertyChanged(nameof(RemovalStatus)); OnPropertyChanged(nameof(RemovalFactsDisplay)); }
    }

    public bool IsSuspectedBundleware
    {
        get => _isSuspectedBundleware;
        set { _isSuspectedBundleware = value; OnPropertyChanged(); OnPropertyChanged(nameof(FlagsDisplay)); }
    }
    public int OemBloatScore
    {
        get => _oemBloatScore;
        set { _oemBloatScore = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsOemBloatCandidate)); OnPropertyChanged(nameof(FlagsDisplay)); }
    }
    public string OemBloatReason
    {
        get => _oemBloatReason;
        set { _oemBloatReason = value ?? string.Empty; OnPropertyChanged(); }
    }
    public string Note { get; set; } = string.Empty;
    /// <summary>
    /// The trust column: the signature of the command DeepPurge would run to
    /// remove this program, and nothing else, so the column can't say one
    /// thing while the action runs another file.
    /// </summary>
    public string SignatureDisplay => UninstallerTrust.SignatureDisplay;
    public SignatureStatus SignatureStatus => UninstallerTrust.Signature;

    public bool IsOemBloatCandidate => OemBloatScore >= 60;

    public string FlagsDisplay
    {
        get
        {
            var flags = new List<string>();
            if (IsSuspectedBundleware) flags.Add("Bundleware");
            if (IsOemBloatCandidate) flags.Add($"OEM {OemBloatScore}");
            return string.Join(", ", flags);
        }
    }

    public string EstimatedSizeDisplay
    {
        get
        {
            if (ActualSizeBytes > 0) return FormatBytes(ActualSizeBytes);
            if (EstimatedSizeKB <= 0) return "";
            if (EstimatedSizeKB < 1024) return $"{EstimatedSizeKB} KB";
            double mb = EstimatedSizeKB / 1024.0;
            if (mb < 1024) return $"{mb:F1} MB";
            return $"{mb / 1024.0:F2} GB";
        }
    }

    private static string FormatBytes(long bytes) => Diagnostics.SizeFormatter.Format(bytes);

    public string InstallDateDisplay
    {
        get
        {
            if (string.IsNullOrEmpty(InstallDate) || InstallDate.Length != 8) return InstallDate;
            try
            {
                var dt = DateTime.ParseExact(InstallDate, "yyyyMMdd", null);
                return dt.ToString("yyyy-MM-dd");
            }
            catch { return InstallDate; }
        }
    }

    public bool IsRecentlyInstalled
    {
        get
        {
            if (string.IsNullOrEmpty(InstallDate) || InstallDate.Length != 8) return false;
            try
            {
                var dt = DateTime.ParseExact(InstallDate, "yyyyMMdd", null);
                return (DateTime.Now - dt).TotalDays <= 7;
            }
            catch { return false; }
        }
    }

    public string LastUsedDisplay => LastUsedDate.HasValue ? LastUsedDate.Value.ToString("yyyy-MM-dd") : "";

    public bool HasUninstaller => !string.IsNullOrEmpty(UninstallString);
    public bool HasQuietUninstaller => !string.IsNullOrEmpty(QuietUninstallString);

    public string SourceDisplay
    {
        get
        {
            if (!string.IsNullOrEmpty(PackageManager))
                return !string.IsNullOrEmpty(UpgradeAvailable)
                    ? $"{PackageManager} ↑"
                    : PackageManager;

            return Source switch
            {
                RegistrySource.HKLM_Uninstall => "System",
                RegistrySource.HKLM_WOW64_Uninstall => "32-bit",
                RegistrySource.HKCU_Uninstall => "User",
                RegistrySource.Portable => "Portable",
                _ => "",
            };
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static string DisplayOrUnknown(string value)
        => string.IsNullOrWhiteSpace(value) ? "unknown" : value;
}

public enum RegistrySource
{
    HKLM_Uninstall,
    HKLM_WOW64_Uninstall,
    HKCU_Uninstall,
    Portable,
}
