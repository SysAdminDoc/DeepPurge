using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using DeepPurge.Core.App;
using DeepPurge.Core.Browsers;
using DeepPurge.Core.Export;
using DeepPurge.Core.Execution;
using DeepPurge.Core.FileSystem;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.History;
using DeepPurge.App.Icons;
using DeepPurge.Core.Models;
using DeepPurge.Core.Packages;
using DeepPurge.Core.Privacy;
using DeepPurge.Core.Registry;
using DeepPurge.Core.Safety;
using DeepPurge.Core.Services;
using DeepPurge.Core.Shell;
using DeepPurge.Core.Startup;
using DeepPurge.Core.Tasks;
using DeepPurge.Core.Uninstall;

namespace DeepPurge.App.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly UninstallEngine _engine = new();
    private readonly Dispatcher _dispatcher;

    /// <summary>Cancellation for long-running operations (initial scan, uninstall).</summary>
    private CancellationTokenSource? _cts;

    /// <summary>Separate cancellation for the fire-and-forget icon backfill.</summary>
    private CancellationTokenSource? _iconCts;

    // ═══════════════════════════════════════════════════════
    //  OBSERVABLE STATE
    // ═══════════════════════════════════════════════════════

    [ObservableProperty] public partial bool IsInitialScanRunning { get; set; } = true;
    [ObservableProperty] public partial string ScanOverlayText { get; set; } = "DeepPurge is analyzing your system...";
    [ObservableProperty] public partial double OverlayScanProgress { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string StatusText { get; set; } = "Ready";
    [ObservableProperty] public partial string ProgramCountText { get; set; } = "0 programs";
    [ObservableProperty] public partial string CurrentPanel { get; set; } = "Programs";

    // Status bar metrics
    [ObservableProperty] public partial string TotalJunkDisplay { get; set; } = "Junk: --";
    /// <summary>The Programs cleanup card, which already says "cleanup" and needs no "Junk:" prefix.</summary>
    [ObservableProperty] public partial string JunkCardText { get; set; } = "Not scanned yet";
    [ObservableProperty] public partial string SelectedCountBadge { get; set; } = "";

    // Per-nav scan badges
    [ObservableProperty] public partial string ProgramsBadge { get; set; } = "";
    [ObservableProperty] public partial string JunkBadge { get; set; } = "";
    [ObservableProperty] public partial string TasksBadge { get; set; } = "";
    [ObservableProperty] public partial string AutorunBadge { get; set; } = "";
    [ObservableProperty] public partial string BrowserExtBadge { get; set; } = "";
    [ObservableProperty] public partial string WindowsAppsBadge { get; set; } = "";
    [ObservableProperty] public partial string ContextMenuBadge { get; set; } = "";
    [ObservableProperty] public partial string ServicesBadge { get; set; } = "";
    [ObservableProperty] public partial string EvidenceBadge { get; set; } = "";
    [ObservableProperty] public partial string EmptyFoldersBadge { get; set; } = "";

    // Scan progress per category (0-100)
    [ObservableProperty] public partial double ProgramsScanProgress { get; set; }
    [ObservableProperty] public partial double JunkScanProgress { get; set; }
    [ObservableProperty] public partial double TasksScanProgress { get; set; }

    // Destructive-action options. Bound to status-bar toggles so the user
    // can flip dry-run or secure-delete before any cleanup call.
    [ObservableProperty] public partial bool DryRunEnabled { get; set; }
    [ObservableProperty] public partial bool SecureDeleteEnabled { get; set; }
    [ObservableProperty] public partial bool ExpertMode { get; set; } = AppSettings.Current.ExpertMode;

    // Settings / Privacy editor
    [ObservableProperty] public partial string SettingsExcludedPathsText { get; set; } = "";
    [ObservableProperty] public partial string SettingsCookieWhitelistText { get; set; } = "";
    [ObservableProperty] public partial string SettingsMinAgeJunkText { get; set; } = "0";
    [ObservableProperty] public partial string SettingsMinAgeEvidenceText { get; set; } = "0";
    [ObservableProperty] public partial string SettingsRetentionLogsText { get; set; } = "30";
    [ObservableProperty] public partial string SettingsRetentionActivityText { get; set; } = "90";
    [ObservableProperty] public partial string SettingsRetentionDeletionManifestsText { get; set; } = "90";
    [ObservableProperty] public partial bool SettingsScrubSensitivePaths { get; set; }

    // Live progress bar for the current long-running delete.
    [ObservableProperty] public partial double OperationProgress { get; set; }
    [ObservableProperty] public partial string OperationProgressText { get; set; } = "";
    [ObservableProperty] public partial bool OperationProgressVisible { get; set; }

    // ═══════════════════════════════════════════════════════
    //  DATA COLLECTIONS
    // ═══════════════════════════════════════════════════════

    public ObservableCollection<InstalledProgram> Programs { get; } = new();
    public ObservableCollection<InstalledProgram> FilteredPrograms { get; } = new();
    public ObservableCollection<JunkCategory> JunkCategories { get; } = new();
    public ObservableCollection<ScheduledTaskInfo> ScheduledTasks { get; } = new();
    public ObservableCollection<AutorunEntry> Autoruns { get; } = new();
    public ObservableCollection<BrowserExtension> BrowserExtensions { get; } = new();
    public ObservableCollection<WindowsApp> WindowsApps { get; } = new();
    public ObservableCollection<TraceCategory> TraceCategories { get; } = new();
    public ObservableCollection<EmptyFolderInfo> EmptyFolders { get; } = new();
    public ObservableCollection<ContextMenuEntry> ContextMenuEntries { get; } = new();
    public ObservableCollection<ServiceEntry> Services { get; } = new();
    public ObservableCollection<RestorePointInfo> RestorePoints { get; } = new();
    public ObservableCollection<DiskFolderInfo> DiskFolders { get; } = new();
    public ObservableCollection<LargeFileInfo> LargeFiles { get; } = new();

    // Leftover overlay
    public ObservableCollection<LeftoverItem> RegistryLeftovers { get; } = new();
    public ObservableCollection<LeftoverItem> FileLeftovers { get; } = new();

    [ObservableProperty] public partial ScanResult? CurrentScanResult { get; set; }
    [ObservableProperty] public partial string LeftoverTitle { get; set; } = "";
    [ObservableProperty] public partial string LeftoverInfo { get; set; } = "";
    [ObservableProperty] public partial string LeftoverStats { get; set; } = "";
    [ObservableProperty] public partial bool ShowLeftovers { get; set; }

    private readonly HashSet<string> _loadedPanels = new();
    private string _searchFilter = "";
    private long _totalJunkBytes;

    /// <summary>Exposed for the view to reuse the same engine instance.</summary>
    public UninstallEngine Engine => _engine;

    partial void OnExpertModeChanged(bool value)
    {
        if (!value)
            SecureDeleteEnabled = false;

        AppSettings.Current.ExpertMode = value;
        AppSettings.Current.Save();
    }

    // ═══════════════════════════════════════════════════════
    //  CONSTRUCTOR
    // ═══════════════════════════════════════════════════════

    public MainViewModel()
    {
        // Use Application.Current.Dispatcher so this VM works even if constructed
        // off the UI thread (e.g. in a designer/test harness). Falls back to the
        // current dispatcher as a last resort.
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

        _engine.StatusChanged += s => _dispatcher.BeginInvoke(() => StatusText = s);
        _engine.ProgressChanged += p => _dispatcher.BeginInvoke(() => OverlayScanProgress = p);
        ReloadSettingsEditor(showStatus: false);
    }

    public void ReloadSettingsEditor(bool showStatus = true)
    {
        var s = AppSettings.Current;
        ExpertMode = s.ExpertMode;
        SettingsExcludedPathsText = string.Join(Environment.NewLine, s.ExcludedPaths);
        SettingsCookieWhitelistText = string.Join(Environment.NewLine, s.CookieWhitelist);
        SettingsMinAgeJunkText = s.MinAgeDaysJunk.ToString();
        SettingsMinAgeEvidenceText = s.MinAgeDaysEvidence.ToString();
        SettingsRetentionLogsText = s.RetentionDaysLogs.ToString();
        SettingsRetentionActivityText = s.RetentionDaysActivity.ToString();
        SettingsRetentionDeletionManifestsText = s.RetentionDaysDeletionManifests.ToString();
        SettingsScrubSensitivePaths = s.ScrubSensitivePathsInReports;
        if (showStatus) StatusText = "Settings loaded.";
    }

    public bool SaveSettingsEditor()
    {
        if (!TryParseNonNegativeDays(SettingsMinAgeJunkText, "Junk minimum age", out var junkDays) ||
            !TryParseNonNegativeDays(SettingsMinAgeEvidenceText, "Evidence minimum age", out var evidenceDays) ||
            !TryParseNonNegativeDays(SettingsRetentionLogsText, "Log retention", out var logRetentionDays) ||
            !TryParseNonNegativeDays(SettingsRetentionActivityText, "Activity retention", out var activityRetentionDays) ||
            !TryParseNonNegativeDays(SettingsRetentionDeletionManifestsText, "Deletion manifest retention", out var manifestRetentionDays))
        {
            return false;
        }

        var s = AppSettings.Current;
        s.ExpertMode = ExpertMode;
        s.MinAgeDaysJunk = junkDays;
        s.MinAgeDaysEvidence = evidenceDays;
        s.RetentionDaysLogs = logRetentionDays;
        s.RetentionDaysActivity = activityRetentionDays;
        s.RetentionDaysDeletionManifests = manifestRetentionDays;
        s.ScrubSensitivePathsInReports = SettingsScrubSensitivePaths;
        s.ExcludedPaths = ParseSettingList(SettingsExcludedPathsText, splitOnComma: false);
        s.CookieWhitelist = ParseSettingList(SettingsCookieWhitelistText, splitOnComma: true);
        s.Save();

        SettingsExcludedPathsText = string.Join(Environment.NewLine, s.ExcludedPaths);
        SettingsCookieWhitelistText = string.Join(Environment.NewLine, s.CookieWhitelist);
        SettingsMinAgeJunkText = s.MinAgeDaysJunk.ToString();
        SettingsMinAgeEvidenceText = s.MinAgeDaysEvidence.ToString();
        SettingsRetentionLogsText = s.RetentionDaysLogs.ToString();
        SettingsRetentionActivityText = s.RetentionDaysActivity.ToString();
        SettingsRetentionDeletionManifestsText = s.RetentionDaysDeletionManifests.ToString();
        SettingsScrubSensitivePaths = s.ScrubSensitivePathsInReports;
        StatusText = "Settings saved.";
        return true;
    }

    public bool ExportSettingsTo(string path)
    {
        try
        {
            if (!SaveSettingsEditor()) return false;
            var preview = AppSettings.Current.ExportTo(path);
            StatusText = $"Settings exported to {path} ({preview.ToRedactedSummary()})";
            return true;
        }
        catch (Exception ex)
        {
            StatusText = $"Settings export failed: {ex.Message}";
            return false;
        }
    }

    public bool ImportSettingsFrom(string path)
    {
        try
        {
            var plan = AppSettings.PreviewImportFromFile(path);
            if (!plan.IsValid)
            {
                StatusText = $"Settings import failed: {plan.ErrorSummary}";
                return false;
            }

            var outcome = AppSettings.ImportAndApply(path);
            ReloadSettingsEditor(showStatus: false);
            var backup = string.IsNullOrWhiteSpace(outcome.BackupPath)
                ? "no previous settings file"
                : $"rollback backup {Path.GetFileName(outcome.BackupPath)}";
            StatusText = $"Settings imported from {path} ({outcome.Preview.ToRedactedSummary()}; {backup})";
            return true;
        }
        catch (Exception ex)
        {
            StatusText = $"Settings import failed: {ex.Message}";
            return false;
        }
    }

    public bool PrunePrivacyData(bool dryRun = false)
    {
        if (!SaveSettingsEditor()) return false;

        try
        {
            var result = PrivacyMaintenance.Apply(AppSettings.Current, dryRun);
            var action = dryRun ? "would remove" : "removed";
            var summary = $"{(dryRun ? "Privacy retention preview" : "Privacy retention complete")}: " +
                          $"{action} {Plural.Of(result.FilesDeleted, "file")}, {FormatBytes(result.BytesDeleted)}, " +
                          $"{result.ActivityEntriesDeleted} activity entr{(result.ActivityEntriesDeleted == 1 ? "y" : "ies")}; " +
                          $"{Plural.Of(result.FilesScrubbed, "file")} scrubbed.";
            StatusText = summary;
            LoadHistoryCommand.Execute(null);
            LoadDeletionManifestsCommand.Execute(null);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("PrunePrivacyData", ex);
            StatusText = $"Privacy retention failed: {ex.Message}";
            return false;
        }
    }

    private bool TryParseNonNegativeDays(string text, string label, out int value)
    {
        if (int.TryParse((text ?? "").Trim(), out value) && value >= 0) return true;
        StatusText = $"{label} must be a whole number of days, 0 or higher.";
        value = 0;
        return false;
    }

    private static List<string> ParseSettingList(string text, bool splitOnComma)
    {
        var separators = splitOnComma
            ? new[] { '\r', '\n', ';', ',' }
            : new[] { '\r', '\n', ';' };

        return (text ?? "")
            .Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // ═══════════════════════════════════════════════════════
    //  INITIAL SCAN
    // ═══════════════════════════════════════════════════════

    /// <summary>
    /// Allocate a fresh cancellation source for a new long-running operation,
    /// disposing any previous one first. Prevents leaking CTS instances when
    /// the user rapidly starts new operations, and prevents accidentally
    /// re-using a cancelled CTS (which would immediately abort the new op).
    /// </summary>
    private CancellationToken RenewCts()
    {
        var old = Interlocked.Exchange(ref _cts, new CancellationTokenSource());
        try { old?.Cancel(); old?.Dispose(); } catch { /* disposing a cancelled CTS can't throw but guard anyway */ }
        return _cts!.Token;
    }

    public async Task RunInitialScanAsync()
    {
        var ct = RenewCts();

        IsInitialScanRunning = true;
        ScanOverlayText = "DeepPurge is analyzing your system...";
        OverlayScanProgress = 0;

        // 11 phases: programs + 10 parallel scanners. Each tick moves the
        // overlay progress a fixed fraction so the user sees real movement
        // instead of a perpetually-spinning circle.
        const int totalSteps = 11;
        int completedSteps = 0;
        void Tick(string? stepLabel = null)
        {
            var done = Interlocked.Increment(ref completedSteps);
            _dispatcher.BeginInvoke(() =>
            {
                OverlayScanProgress = 100.0 * done / totalSteps;
                if (!string.IsNullOrEmpty(stepLabel)) ScanOverlayText = stepLabel;
            });
        }

        try
        {
            ScanOverlayText = "Scanning installed programs...";
            ProgramsScanProgress = 0;
            var programScan = await Task.Run(
                () => ScanExecution.RunItems(
                    "installed-programs",
                    () => InstalledProgramScanner.GetAllInstalledPrograms(),
                    ct),
                CancellationToken.None);
            var programs = programScan.Items.ToList();

            _dispatcher.Invoke(() =>
            {
                Programs.Clear(); FilteredPrograms.Clear();
                foreach (var p in programs) { Programs.Add(p); if (PassesProgramFilters(p)) FilteredPrograms.Add(p); }
                ProgramCountText = $"{programs.Count} programs";
                ProgramsBadge = programs.Count.ToString();
                ProgramsScanProgress = 100;
                _loadedPanels.Add("Programs");
                RefreshOwners();
            });
            Tick($"Loaded {programs.Count} programs — scanning the rest...");

            StartIconBackfill(programs);
            StartPackageEnrichment(programs);
            ApplyRemovalHistory(programs, programScan.Status == ScanCompletionStatus.Clean);
            _ = _dispatcher.BeginInvoke(async () => await CheckRemovalsToFinishAsync());

            // Each parallel task calls Tick() on completion so the progress
            // bar advances as individual scanners finish, not just at the end.
            var junkTask = Task.Run(() =>
            {
                _dispatcher.BeginInvoke(() => JunkScanProgress = 10);
                var result = ScanExecution.RunItems(
                    "junk-files",
                    () => JunkFilesCleaner.ScanForJunk(),
                    ct);
                _dispatcher.BeginInvoke(() => JunkScanProgress = 100);
                Tick("Junk categories discovered...");
                return result;
            }, CancellationToken.None);

            var tasksTask = Task.Run(() =>
            {
                _dispatcher.BeginInvoke(() => TasksScanProgress = 10);
                var result = ScheduledTaskScanner.GetAllTasksDetailed(ct);
                _dispatcher.BeginInvoke(() => TasksScanProgress = 100);
                Tick("Scheduled tasks enumerated...");
                return result;
            }, CancellationToken.None);

            var autorunTask = Task.Run(() => { var r = AutorunScanner.GetAllAutorunsDetailed(ct); Tick("Autoruns + signatures checked..."); return r; }, CancellationToken.None);
            var extTask     = Task.Run(() => { var r = ScanExecution.RunItems("browser-extensions", () => BrowserExtensionScanner.GetAllExtensions(), ct); Tick("Browser extensions scanned..."); return r; }, CancellationToken.None);
            var appsTask    = ScanExecution.RunItemsAsync<WindowsApp>(
                "windows-apps",
                async () => await WindowsAppManager.GetInstalledAppsAsync().ConfigureAwait(false),
                ct).ContinueWith(t => { Tick("Windows Apps enumerated..."); return t.Result; }, CancellationToken.None);
            var evidenceTask= Task.Run(() => { var r = ScanExecution.RunItems("privacy-traces", () => EvidenceRemover.ScanAllTraces(), ct); Tick("Privacy traces scanned..."); return r; }, CancellationToken.None);
            var emptyTask   = Task.Run(() => { var r = ScanExecution.RunItems("empty-folders", () => EmptyFolderScanner.ScanCommonLocations(), ct); Tick("Empty folders scanned..."); return r; }, CancellationToken.None);
            var ctxTask     = Task.Run(() => { var r = ContextMenuCleaner.ScanContextMenuEntriesDetailed(ct); Tick("Shell context menu scanned..."); return r; }, CancellationToken.None);
            var svcTask     = Task.Run(() => { var r = ServiceScanner.GetAllServicesDetailed(ct: ct); Tick("Services + signatures checked..."); return r; }, CancellationToken.None);
            var restoreTask = Task.Run(() => { var r = ScanExecution.RunItems("restore-points", () => SystemRestoreManager.QueryRestorePoints(), ct); Tick("Restore points loaded..."); return r; }, CancellationToken.None);

            await Task.WhenAll(junkTask, tasksTask, autorunTask, extTask, appsTask,
                               evidenceTask, emptyTask, ctxTask, svcTask, restoreTask);

            _dispatcher.Invoke(() =>
            {
                ApplyJunkResults(junkTask.Result.Items.ToList());
                ApplyTaskResults(tasksTask.Result.Items.ToList());
                ApplyAutorunResults(autorunTask.Result.Items.ToList());
                ApplyExtensionResults(extTask.Result.Items.ToList());
                ApplyWindowsAppResults(appsTask.Result.Items.ToList());
                ApplyEvidenceResults(evidenceTask.Result.Items.ToList());
                ApplyEmptyFolderResults(emptyTask.Result.Items.ToList());
                ApplyContextMenuResults(ctxTask.Result.Items.ToList());
                ApplyServiceResults(svcTask.Result.Items.ToList());
                ApplyRestoreResults(restoreTask.Result.Items.ToList());
                OverlayScanProgress = 100;
            });

            var confidence = new[]
            {
                ScanConfidenceSuffix(programScan),
                ScanConfidenceSuffix(junkTask.Result),
                ScanConfidenceSuffix(tasksTask.Result),
                ScanConfidenceSuffix(autorunTask.Result),
                ScanConfidenceSuffix(extTask.Result),
                ScanConfidenceSuffix(appsTask.Result),
                ScanConfidenceSuffix(evidenceTask.Result),
                ScanConfidenceSuffix(emptyTask.Result),
                ScanConfidenceSuffix(ctxTask.Result),
                ScanConfidenceSuffix(svcTask.Result),
                ScanConfidenceSuffix(restoreTask.Result),
            }.FirstOrDefault(suffix => !string.IsNullOrEmpty(suffix)) ?? "";
            ScanOverlayText = string.IsNullOrEmpty(confidence)
                ? "Scan complete!"
                : $"Scan complete with degraded sources{confidence}";
            StatusText = $"Loaded {programs.Count} programs | {FormatSize(_totalJunkBytes)} junk | " +
                         (string.IsNullOrEmpty(confidence)
                             ? "All panels ready"
                             : $"Initial scan partial{confidence}");
        }
        catch (OperationCanceledException)
        {
            StatusText = "Initial scan cancelled";
        }
        catch (Exception ex)
        {
            DeepPurge.Core.Diagnostics.Log.Error("RunInitialScanAsync", ex);
            StatusText = $"Scan error: {ex.Message}";
        }
        finally
        {
            await Task.Delay(400);
            IsInitialScanRunning = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    // ═══════════════════════════════════════════════════════
    //  LAZY PANEL LOADING (fallback when initial scan skipped)
    // ═══════════════════════════════════════════════════════

    public async Task EnsurePanelLoadedAsync(string panel)
    {
        if (_loadedPanels.Contains(panel)) return;
        _loadedPanels.Add(panel);

        switch (panel)
        {
            case "Autorun":
                IsBusy = true; StatusText = "Loading autorun entries...";
                var autorunScan = await Task.Run(() => AutorunScanner.GetAllAutorunsDetailed());
                _dispatcher.Invoke(() => ApplyAutorunResults(autorunScan.Items.ToList()));
                StatusText = $"Loaded {autorunScan.Items.Count} autorun entries{ScanConfidenceSuffix(autorunScan)}";
                IsBusy = false;
                break;

            case "BrowserExt":
                IsBusy = true; StatusText = "Scanning browser extensions...";
                var exts = await Task.Run(() => BrowserExtensionScanner.GetAllExtensions());
                _dispatcher.Invoke(() => ApplyExtensionResults(exts));
                StatusText = $"Found {exts.Count} browser extensions";
                IsBusy = false;
                break;

            case "WindowsApps":
                IsBusy = true; StatusText = "Loading Windows apps...";
                var apps = await WindowsAppManager.GetInstalledAppsAsync();
                _dispatcher.Invoke(() => ApplyWindowsAppResults(apps));
                StatusText = $"Found {apps.Count} Windows apps";
                IsBusy = false;
                break;

            case "Restore":
                IsBusy = true; StatusText = "Loading restore points...";
                try
                {
                    var pts = await Task.Run(() => SystemRestoreManager.QueryRestorePoints());
                    _dispatcher.Invoke(() => ApplyRestoreResults(pts));
                    StatusText = $"Found {pts.Count} restore points";
                }
                catch (Exception ex)
                {
                    Log.Warn($"Restore point query failed: {ex.Message}");
                    StatusText = $"Couldn't read restore points: {ex.Message}";
                }
                finally { IsBusy = false; }
                break;
        }
    }

    // ═══════════════════════════════════════════════════════
    //  SEARCH / FILTER
    // ═══════════════════════════════════════════════════════

    public void ApplyFilter(string filter)
    {
        _searchFilter = filter ?? "";
        FilteredPrograms.Clear();
        foreach (var p in Programs)
            if (PassesProgramFilters(p)) FilteredPrograms.Add(p);
    }

    private bool PassesProgramFilters(InstalledProgram p)
        => (!_showOnlyBroken || p.UninstallerMissing) &&
           (!_showOnlyChanged || p.ChangeNote.Length > 0) &&
           (string.IsNullOrWhiteSpace(_searchFilter) ||
            p.DisplayName.Contains(_searchFilter, StringComparison.OrdinalIgnoreCase) ||
            p.Publisher.Contains(_searchFilter, StringComparison.OrdinalIgnoreCase));

    private bool _showOnlyBroken;
    /// <summary>Lists only programs whose registered uninstaller is missing.</summary>
    public bool ShowOnlyBroken
    {
        get => _showOnlyBroken;
        set
        {
            if (!SetProperty(ref _showOnlyBroken, value)) return;
            ApplyFilter(_searchFilter);
        }
    }

    public string SearchFilter
    {
        get => _searchFilter;
        set { _searchFilter = value ?? ""; ApplyFilter(_searchFilter); }
    }

    // ═══════════════════════════════════════════════════════
    //  REMOVAL HISTORY: came back, changed, finish after restart
    // ═══════════════════════════════════════════════════════

    private bool _showOnlyChanged;
    /// <summary>Lists only programs added, updated or back since the earlier inventory snapshot.</summary>
    public bool ShowOnlyChanged
    {
        get => _showOnlyChanged;
        set
        {
            if (!SetProperty(ref _showOnlyChanged, value)) return;
            ApplyFilter(_searchFilter);
        }
    }

    /// <summary>What the Changed filter compares, in one line; empty until there are two snapshots.</summary>
    public string ChangedSummary { get; private set; } = "";

    /// <summary>
    /// The Programs "needs a look" card: how many programs the Show broken and
    /// Show changed filters would list, or that neither has anything.
    /// </summary>
    public string AttentionDisplay
    {
        get
        {
            if (Programs.Count == 0) return "--";
            var broken = Programs.Count(p => p.UninstallerMissing);
            var changed = Programs.Count(p => p.ChangeNote.Length > 0);
            if (broken == 0 && changed == 0) return "Nothing flagged";
            var parts = new List<string>(2);
            if (broken > 0) parts.Add($"{broken} broken");
            if (changed > 0) parts.Add($"{changed} changed");
            return string.Join(", ", parts);
        }
    }

    // Every inventory load and removal resets the count text, so the card follows it.
    partial void OnProgramCountTextChanged(string value) => OnPropertyChanged(nameof(AttentionDisplay));

    /// <summary>
    /// Matches a full inventory against the removal history off the UI
    /// thread, then puts each program's note on its row.
    /// </summary>
    private void ApplyRemovalHistory(IReadOnlyList<InstalledProgram> programs, bool complete)
    {
        var snapshot = programs.ToList();
        _ = Task.Run(() => RemovalHistoryStore.Default.Reconcile(snapshot, complete, DateTime.UtcNow))
            .ContinueWith(t =>
            {
                if (!t.IsCompletedSuccessfully) return;
                _dispatcher.BeginInvoke(() => ShowRemovalHistory(t.Result, snapshot));
            }, TaskScheduler.Default);
    }

    private void ShowRemovalHistory(ReconcileResult result, IReadOnlyList<InstalledProgram> programs)
    {
        foreach (var p in programs) p.ChangeNote = "";
        foreach (var note in result.Notes) note.Program.ChangeNote = note.Note;

        var added = result.Notes.Count(n => n.Note.StartsWith("New since", StringComparison.Ordinal));
        var updated = result.Notes.Count(n => !n.CameBack) - added;
        var removed = result.RemovedSinceSnapshot;
        ChangedSummary = result.ComparedWithUtc is { } since
            ? $"Since {since.ToLocalTime():g}: {added} new, {updated} updated, {removed.Count} removed" +
              (removed.Count > 0
                  ? $" ({string.Join(", ", removed.Take(5).Select(r => r.DisplayName))}{(removed.Count > 5 ? $" and {removed.Count - 5} more" : "")})"
                  : "") + "."
            : "There's no earlier inventory to compare with yet. The next refresh after a change will show it.";
        OnPropertyChanged(nameof(ChangedSummary));
        OnPropertyChanged(nameof(AttentionDisplay));

        var back =result.Notes.Where(n => n.CameBack).Select(n => n.Program.DisplayName).ToList();
        if (back.Count > 0)
            StatusText = $"Back after DeepPurge removed {(back.Count == 1 ? "it" : "them")}: {string.Join(", ", back)}.";
        if (_showOnlyChanged) ApplyFilter(_searchFilter);
    }

    private IReadOnlyList<RemovalRecord> _removalsToFinish = Array.Empty<RemovalRecord>();

    public bool HasRemovalToFinish => _removalsToFinish.Count > 0;

    public string FinishRemovalText => _removalsToFinish.Count switch
    {
        0 => "",
        1 => $"Finish removing {_removalsToFinish[0].Program.DisplayName}",
        var n => $"Finish removing {_removalsToFinish[0].Program.DisplayName} (+{n - 1} more)",
    };

    private void SetRemovalsToFinish(IReadOnlyList<RemovalRecord> records)
    {
        _removalsToFinish = records;
        OnPropertyChanged(nameof(HasRemovalToFinish));
        OnPropertyChanged(nameof(FinishRemovalText));
    }

    /// <summary>Looks for uninstalls whose restart has happened since; nothing runs at sign-in.</summary>
    public async Task CheckRemovalsToFinishAsync()
    {
        var ready = await Task.Run(() => RemovalHistoryStore.Default.ReadyToFinish(BootIdentity.Current(), DateTime.UtcNow));
        SetRemovalsToFinish(ready);
        if (ready.Count > 0)
            StatusText = $"{ready[0].Program.DisplayName} was waiting for a restart. Click \"{FinishRemovalText}\" to clean up what it left.";
    }

    /// <summary>
    /// Deletes the first waiting program's locked leftovers that are still
    /// the same files, then reruns its leftover scan.
    /// </summary>
    public async Task<(FinishRemovalResult Finished, ScanResult Scan)?> FinishNextRemovalAsync()
    {
        if (_removalsToFinish.Count == 0) return null;
        var record = _removalsToFinish[0];
        var mode = record.PendingCleanup?.ScanMode ?? ScanMode.Moderate;
        var finished = await Task.Run(() => RemovalHistoryStore.Default.FinishPending(record.Id));
        SetRemovalsToFinish(_removalsToFinish.Skip(1).ToList());
        if (finished is null) return null;
        var scan = await ScanLeftoversAsync(finished.Record.Program.ToProgram(), mode);
        return (finished, scan);
    }

    /// <summary>Forgets the first waiting program's restart cleanup without touching anything.</summary>
    public async Task DismissNextRemovalAsync()
    {
        if (_removalsToFinish.Count == 0) return;
        var record = _removalsToFinish[0];
        await Task.Run(() => RemovalHistoryStore.Default.Dismiss(record.Id));
        SetRemovalsToFinish(_removalsToFinish.Skip(1).ToList());
        StatusText = $"Won't offer to finish removing {record.Program.DisplayName} again.";
    }

    // ═══════════════════════════════════════════════════════
    //  SCAN ACTIONS
    // ═══════════════════════════════════════════════════════

    public async Task ScanJunkAsync()
    {
        IsBusy = true; StatusText = "Scanning for junk files...";
        try
        {
            var cats = await Task.Run(JunkFilesCleaner.ScanForJunk);
            ApplyJunkResults(cats);
            StatusText = $"Found {Plural.Of(cats.Sum(c => c.Files.Count), "junk item")}, {FormatSize(_totalJunkBytes)}";
        }
        finally { IsBusy = false; }
    }

    public async Task CleanJunkAsync(IEnumerable<JunkCategory> selected)
    {
        var list = selected.ToList();
        IsBusy = true;
        ShowOperationProgress(DryRunEnabled ? "Previewing junk cleanup..." : "Cleaning junk files...");

        var progress = new Progress<DeleteProgress>(p => UpdateOperationProgress(p,
            verb: DryRunEnabled ? "Would clean" : "Cleaning"));

        try
        {
            var options = CurrentDeleteOptions("junk");
            var ct = RenewCts();
            var summary = await Task.Run(() =>
                JunkFilesCleaner.DeleteJunkSafe(list, options, progress, ct), ct);

            var verb = summary.DryRun ? "Would free" : "Freed";
            var finalStatus = $"{verb} {FormatSize(summary.BytesFreed)} of disk space ({summary.ItemsDeleted} items{BuildSkippedSuffix(summary)})";
            if (!summary.DryRun) await ScanJunkAsync();
            StatusText = finalStatus;
            RecordCleanupSkippedReasons("junk", summary);
        }
        finally
        {
            IsBusy = false;
            HideOperationProgress();
        }
    }

    public async Task ScanEvidenceAsync()
    {
        IsBusy = true; StatusText = "Scanning for traces...";
        try
        {
            var cats = await Task.Run(EvidenceRemover.ScanAllTraces);
            ApplyEvidenceResults(cats);
            StatusText = $"Found {cats.Sum(c => c.ItemCount)} trace items across {cats.Count} categories";
        }
        finally { IsBusy = false; }
    }

    public async Task CleanEvidenceAsync(IEnumerable<TraceCategory> selected)
    {
        var list = selected.ToList();
        IsBusy = true;
        ShowOperationProgress(DryRunEnabled ? "Previewing trace cleanup..." : "Cleaning traces...");

        var progress = new Progress<DeleteProgress>(p => UpdateOperationProgress(p,
            verb: DryRunEnabled ? "Would clean" : "Cleaning"));

        try
        {
            var options = CurrentDeleteOptions("evidence");
            var ct = RenewCts();
            var summary = await Task.Run(() =>
                EvidenceRemover.CleanTracesSafe(list, options, progress, ct), ct);

            var verb = summary.DryRun ? "Would clean" : "Cleaned";
            var finalStatus = $"{verb} {summary.ItemsDeleted} trace items, {FormatSize(summary.BytesFreed)}{BuildSkippedSuffix(summary)}";
            if (!summary.DryRun) await ScanEvidenceAsync();
            StatusText = finalStatus;
            RecordCleanupSkippedReasons("evidence", summary);
        }
        finally
        {
            IsBusy = false;
            HideOperationProgress();
        }
    }

    public async Task ScanEmptyFoldersAsync()
    {
        IsBusy = true; StatusText = "Scanning for empty folders...";
        try
        {
            var folders = await Task.Run(EmptyFolderScanner.ScanCommonLocations);
            ApplyEmptyFolderResults(folders);
            StatusText = $"Found {folders.Count} empty folders";
        }
        finally { IsBusy = false; }
    }

    /// <summary>
    /// Deletes the selected empty folders off the UI thread and drops the
    /// confirmed ones from the list. The caller reports the summary.
    /// </summary>
    public async Task<DeleteSummary> DeleteEmptyFoldersAsync(IEnumerable<EmptyFolderInfo> selected)
    {
        var list = selected.ToList();
        IsBusy = true; StatusText = $"Deleting {list.Count} empty folders...";
        try
        {
            var options = new DeleteOptions(
                DryRun: DryRunEnabled,
                SecureDelete: SecureDeleteEnabled,
                UseRecycleBin: !SecureDeleteEnabled);
            var summary = await Task.Run(() => EmptyFolderScanner.DeleteEmptyFolders(
                list,
                options,
                progress: null,
                ct: default));
            var confirmed = new HashSet<EmptyFolderInfo>(
                list.Where((_, i) => i < summary.Results.Count && summary.Results[i].IsConfirmed));
            // Each Remove searches the list and updates the grid, so when most
            // of the list went, a reset plus re-adding the rest is cheaper.
            if (confirmed.Count > EmptyFolders.Count / 2)
            {
                var keep = EmptyFolders.Where(f => !confirmed.Contains(f)).ToList();
                EmptyFolders.Clear();
                foreach (var folder in keep) EmptyFolders.Add(folder);
            }
            else
            {
                foreach (var folder in confirmed) EmptyFolders.Remove(folder);
            }
            EmptyFoldersBadge = EmptyFolders.Count > 0 ? EmptyFolders.Count.ToString() : "";
            return summary;
        }
        finally { IsBusy = false; }
    }

    public async Task ScanDiskAsync()
    {
        IsBusy = true;
        var sysDrive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? @"C:\";
        var expectedFallback = FastDiskAnalyzer.UsesFallbackEnumeration(sysDrive);
        StatusText = expectedFallback
            ? "Analyzing disk space (fallback mode)..."
            : "Analyzing disk space (WizTree-style MFT scan)...";

        var sw = Stopwatch.StartNew();
        try
        {
            // FastDiskAnalyzer tries a raw NTFS MFT scan first (single sequential
            // read per volume) and falls back to FindFirstFileExW with the
            // large-fetch flag — both substantially faster than the old
            // Directory.EnumerateFiles path.
            var folderResult = await Task.Run(() =>
            {
                var items = FastDiskAnalyzer.AnalyzeDrive(sysDrive, out var usedFallback);
                return (Items: items, UsedFallback: usedFallback);
            });
            var largeResult = await Task.Run(() =>
            {
                var items = FastDiskAnalyzer.FindLargeFiles(sysDrive, out var usedFallback, 50 * 1024 * 1024, 200);
                return (Items: items, UsedFallback: usedFallback);
            });
            var folders = folderResult.Items;
            var large = largeResult.Items;
            var fallbackMode = folderResult.UsedFallback || largeResult.UsedFallback;

            DiskFolders.Clear();
            foreach (var f in folders) DiskFolders.Add(f);

            LargeFiles.Clear();
            foreach (var f in large) LargeFiles.Add(f);

            sw.Stop();
            StatusText = $"Found {folders.Count} top-level folders, {large.Count} large files " +
                         $"({FormatSize(large.Sum(f => f.SizeBytes))})" +
                         $"{(fallbackMode ? " (fallback mode)" : "")} in {sw.Elapsed.TotalSeconds:F1}s";
        }
        finally { IsBusy = false; }
    }

    public async Task ScanContextMenuAsync()
    {
        IsBusy = true; StatusText = "Scanning context menu entries...";
        try
        {
            var scan = await Task.Run(() => ContextMenuCleaner.ScanContextMenuEntriesDetailed());
            ApplyContextMenuResults(scan.Items.ToList());
            var orphaned = scan.Items.Count(e => e.IsOrphaned);
            StatusText = $"Found {scan.Items.Count} entries, {orphaned} orphaned{ScanConfidenceSuffix(scan)}";
        }
        finally { IsBusy = false; }
    }

    public async Task ScanServicesAsync()
    {
        IsBusy = true; StatusText = "Scanning Windows services...";
        try
        {
            var scan = await Task.Run(() => ServiceScanner.GetAllServicesDetailed());
            ApplyServiceResults(scan.Items.ToList());
            var orphaned = scan.Items.Count(s => s.IsOrphaned);
            StatusText = $"Found {scan.Items.Count} services, {orphaned} orphaned{ScanConfidenceSuffix(scan)}";
        }
        finally { IsBusy = false; }
    }

    public async Task ScanTasksAsync()
    {
        IsBusy = true; StatusText = "Scanning scheduled tasks...";
        try
        {
            var scan = await Task.Run(() => ScheduledTaskScanner.GetAllTasksDetailed());
            ApplyTaskResults(scan.Items.ToList());
            var orphaned = scan.Items.Count(t => t.IsOrphaned);
            StatusText = $"Found {scan.Items.Count} tasks, {orphaned} orphaned{ScanConfidenceSuffix(scan)}";
        }
        finally { IsBusy = false; }
    }

    // ═══════════════════════════════════════════════════════
    //  UNINSTALL / LEFTOVERS
    // ═══════════════════════════════════════════════════════

    public async Task<UninstallResult?> UninstallAsync(InstalledProgram program, ScanMode mode)
    {
        var ct = RenewCts();
        var preview = DryRunEnabled;
        IsBusy = true; StatusText = $"{(preview ? "Previewing the uninstall of" : "Uninstalling")} {program.DisplayName}...";
        try
        {
            return await _engine.UninstallAsync(
                program, mode, createRestorePoint: true, runBuiltInUninstaller: true, dryRun: preview, ct: ct);
        }
        finally { IsBusy = false; }
    }

    public async Task<ScanResult> ScanLeftoversAsync(InstalledProgram program, ScanMode mode)
    {
        var ct = RenewCts();
        IsBusy = true; StatusText = $"Scanning leftovers for {program.DisplayName}...";
        try
        {
            var regScanner = new RegistryLeftoverScanner();
            var fileScanner = new FileLeftoverScanner();
            var regLeftovers = await Task.Run(() => regScanner.ScanForLeftovers(program, mode), ct);
            var fileLeftovers = await Task.Run(() => fileScanner.ScanForLeftovers(program, mode), ct);
            var scan = new ScanResult
            {
                Program = program,
                RegistryLeftovers = regLeftovers,
                FileLeftovers = fileLeftovers,
                ScanTime = DateTime.Now,
                Mode = mode,
            };

            // A program that is still installed owns these files; list them
            // for review, never pre-selected.
            var stillInstalled = await Task.Run(() => UninstallEngine.GetStillInstalledReason(program), ct);
            if (stillInstalled != null)
                UninstallEngine.MarkLeftoversReviewOnly(scan, stillInstalled);
            return scan;
        }
        finally { IsBusy = false; }
    }

    public async Task<ScanResult> ForcedScanAsync(string name, string? folder, ScanMode mode)
    {
        var ct = RenewCts();
        IsBusy = true; StatusText = $"Forced scan: {name}...";
        try { return await _engine.ForcedScanAsync(name, folder, mode, ct); }
        finally { IsBusy = false; }
    }

    public async Task<(int regDel, int fileDel)> DeleteLeftoversAsync()
    {
        if (CurrentScanResult == null) return (0, 0);

        IsBusy = true;
        ShowOperationProgress(DryRunEnabled ? "Previewing leftover deletion..." : "Deleting leftovers...");

        var progress = new Progress<DeleteProgress>(p => UpdateOperationProgress(p,
            verb: DryRunEnabled ? "Would delete" : "Deleting"));

        try
        {
            var options = CurrentDeleteOptions();
            var ct = RenewCts();

            var (summary, regDel, fileDel) = await _engine.DeleteLeftoversAsync(
                CurrentScanResult.RegistryLeftovers,
                CurrentScanResult.FileLeftovers,
                options,
                progress,
                ct);

            // Before the deleted rows leave the list: the report has to name them.
            LastLeftoverReport = LeftoverReport.Build(CurrentScanResult, summary.Results);

            if (!summary.DryRun)
            {
                var confirmedPaths = summary.Results
                    .Where(r => r.IsConfirmed)
                    .Select(r => r.Path)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                CurrentScanResult.RegistryLeftovers.RemoveAll(
                    i => i.IsSelected &&
                         i.Confidence != LeftoverConfidence.Risky &&
                         confirmedPaths.Contains(i.Path));
                CurrentScanResult.FileLeftovers.RemoveAll(
                    i => i.IsSelected &&
                         i.Confidence != LeftoverConfidence.Risky &&
                         confirmedPaths.Contains(i.Path));
                RefreshLeftoverCollections();
                UpdateLeftoverStats();
            }

            // A file that failed while its uninstaller waits for a restart is
            // usually locked until then; keep its identity for after it.
            var lockedNote = "";
            if (!summary.DryRun)
            {
                var program = CurrentScanResult.Program;
                var failed = summary.Results
                    .Where(r => r.Outcome == DeletionOutcomeKind.Failed)
                    .Select(r => (r.Path, IsDirectory: Directory.Exists(r.Path)))
                    .Where(f => f.IsDirectory || File.Exists(f.Path))
                    .ToList();
                if (failed.Count > 0)
                {
                    var kept = await Task.Run(() => RemovalHistoryStore.Default.AddLockedLeftovers(program, failed));
                    if (kept > 0)
                        lockedNote = kept == 1
                            ? " 1 locked file will be removed after the restart, if it's still the same file."
                            : $" {kept} locked files will be removed after the restart, if they're still the same files.";
                }
            }

            var verb = summary.DryRun ? "Would delete" : "Deleted";
            StatusText = $"{verb} {regDel} registry + {fileDel} file items ({FormatSize(summary.BytesFreed)}).{lockedNote}";
            return (regDel, fileDel);
        }
        finally
        {
            IsBusy = false;
            HideOperationProgress();
        }
    }

    /// <summary>The last leftover scan and, once a delete ran, each row's outcome and failure reason.</summary>
    public LeftoverReportDocument? LastLeftoverReport { get; private set; }

    public void ShowLeftoverResults(ScanResult result)
    {
        CurrentScanResult = result;
        LastLeftoverReport = LeftoverReport.Build(result);
        RefreshLeftoverCollections();
        LeftoverTitle = $"Leftovers: {result.Program.DisplayName}";
        LeftoverInfo = $"Mode: {result.Mode}  |  {result.RegistryLeftovers.Count} registry + {result.FileLeftovers.Count} files";
        UpdateLeftoverStats();
        ShowLeftovers = true;
    }

    public void RefreshLeftoverCollections()
    {
        if (CurrentScanResult == null) return;
        RegistryLeftovers.Clear();
        foreach (var i in CurrentScanResult.RegistryLeftovers) RegistryLeftovers.Add(i);
        FileLeftovers.Clear();
        foreach (var i in CurrentScanResult.FileLeftovers) FileLeftovers.Add(i);
    }

    public void UpdateLeftoverStats()
    {
        if (CurrentScanResult == null) { LeftoverStats = ""; return; }
        var regSel = CurrentScanResult.RegistryLeftovers.Count(i => i.IsSelected);
        var fileSel = CurrentScanResult.FileLeftovers.Count(i => i.IsSelected);
        var sizeBytes = CurrentScanResult.FileLeftovers.Where(i => i.IsSelected).Sum(i => i.SizeBytes);
        var sizeStr = sizeBytes > 0 ? $" ({FormatSize(sizeBytes)})" : "";
        LeftoverStats = $"{regSel} registry + {fileSel} files selected{sizeStr}";
    }

    public void SelectAllSafe()
    {
        if (CurrentScanResult == null) return;
        foreach (var i in CurrentScanResult.RegistryLeftovers)
            i.IsSelected = i.Confidence == LeftoverConfidence.Safe && i.IsAutoRemovalEligible;
        foreach (var i in CurrentScanResult.FileLeftovers)
            i.IsSelected = i.Confidence == LeftoverConfidence.Safe && i.IsAutoRemovalEligible;
        UpdateLeftoverStats();
    }

    public void DeselectAll()
    {
        if (CurrentScanResult == null) return;
        foreach (var i in CurrentScanResult.RegistryLeftovers) i.IsSelected = false;
        foreach (var i in CurrentScanResult.FileLeftovers) i.IsSelected = false;
        UpdateLeftoverStats();
    }

    // ═══════════════════════════════════════════════════════
    //  REFRESH / RELOAD
    // ═══════════════════════════════════════════════════════

    public async Task RefreshAsync()
    {
        IconExtractor.ClearCache();
        _loadedPanels.Clear();
        IsBusy = true; StatusText = "Refreshing programs...";
        try
        {
            var programs = await Task.Run(() => InstalledProgramScanner.GetAllInstalledPrograms());
            Programs.Clear(); FilteredPrograms.Clear();
            foreach (var p in programs)
            {
                Programs.Add(p);
                if (PassesProgramFilters(p)) FilteredPrograms.Add(p);
            }
            ProgramCountText = $"{programs.Count} programs";
            ProgramsBadge = programs.Count.ToString();
            _loadedPanels.Add("Programs");
            RefreshOwners();
            StatusText = $"Refreshed {programs.Count} programs";

            ApplyRemovalHistory(programs, complete: true);
            StartIconBackfill(programs);
            StartPackageEnrichment(programs);
        }
        finally { IsBusy = false; }
    }

    // ═══════════════════════════════════════════════════════
    //  BULK UNINSTALL (BCUninstaller-inspired)
    // ═══════════════════════════════════════════════════════

    public async Task<List<UninstallResult>?> UninstallSelectedAsync(ScanMode mode)
    {
        // Only rows the search shows: a tick hidden by the filter is never acted on.
        var (selected, hiddenTicked) = BulkUninstallSelection.Split(Programs, FilteredPrograms);
        if (selected.Count == 0) return null;

        var ct = RenewCts();
        var preview = DryRunEnabled;
        IsBusy = true;
        ShowOperationProgress($"{(preview ? "Previewing" : "Uninstalling")} {selected.Count} programs...");

        var progress = new Progress<DeleteProgress>(p =>
            UpdateOperationProgress(p, verb: preview ? "Previewing" : "Uninstalling"));

        try
        {
            var results = await _engine.UninstallBatchAsync(
                selected, mode, createRestorePoint: true, progress: progress, dryRun: preview, ct: ct);

            if (preview)
            {
                var would = results.Count(r => r.IsPreview);
                StatusText = $"Preview: {would}/{results.Count} programs would be uninstalled. Nothing was changed." +
                    BulkUninstallSelection.HiddenNote(hiddenTicked) +
                    BulkUninstallSelection.SkippedNote(selected, results);
                return results;
            }

            // Remove successfully-uninstalled programs from the list.
            for (int i = 0; i < selected.Count; i++)
            {
                if (results[i].Success)
                {
                    Programs.Remove(selected[i]);
                    FilteredPrograms.Remove(selected[i]);
                }
                else
                {
                    selected[i].IsSelected = false;
                }
            }
            ProgramCountText = $"{Programs.Count} programs";
            ProgramsBadge = Programs.Count.ToString();

            var ok = results.Count(r => r.Success);
            var restorePoint = results.Select(r => r.RestorePoint).FirstOrDefault(p => p is not null);
            var firstReason = results
                .Select((r, i) => (r, i))
                .FirstOrDefault(x => !x.r.Success && x.r.FailureExplanation.Length > 0);
            StatusText = $"Uninstalled {ok}/{results.Count} programs." +
                BulkUninstallSelection.HiddenNote(hiddenTicked) +
                BulkUninstallSelection.SkippedNote(selected, results) +
                (firstReason.r is null ? "" : $" {selected[firstReason.i].DisplayName}: {firstReason.r.FailureExplanation}") +
                (restorePoint is null ? "" : $" {restorePoint.Summary}");
            return results;
        }
        finally
        {
            IsBusy = false;
            HideOperationProgress();
            // CTS is now owned by RenewCts — next operation will dispose it.
        }
    }

    // ═══════════════════════════════════════════════════════
    //  PACKAGE-MANAGER ENRICHMENT (winget + scoop)
    // ═══════════════════════════════════════════════════════

    private CancellationTokenSource? _enrichCts;

    private void StartPackageEnrichment(IReadOnlyList<InstalledProgram> programs)
    {
        if (string.Equals(
                Environment.GetEnvironmentVariable("DEEPPURGE_CAPTURE_MODE"),
                "1",
                StringComparison.Ordinal))
        {
            return;
        }

        _enrichCts?.Cancel();
        _enrichCts?.Dispose();
        _enrichCts = new CancellationTokenSource();
        var ct = _enrichCts.Token;
        var list = programs.ToList();

        _ = Task.Run(async () =>
        {
            try
            {
                var enrichment = await PackageManagerScanner.EnrichDetailedAsync(list, ct).ConfigureAwait(false);
                var sourceHealth = PackageManagerScanner.LastSourceHealth;

                // Add any new synthetic scoop entries back to the VM lists.
                var existingNames = new HashSet<string>(Programs.Select(p => p.DisplayName),
                    StringComparer.OrdinalIgnoreCase);
                var newcomers = list.Where(p => !existingNames.Contains(p.DisplayName)).ToList();
                if (newcomers.Count > 0)
                {
                    _ = _dispatcher.BeginInvoke(() =>
                    {
                        foreach (var n in newcomers)
                        {
                            Programs.Add(n);
                            if (PassesProgramFilters(n)) FilteredPrograms.Add(n);
                        }
                        ProgramCountText = $"{Programs.Count} programs";
                        ProgramsBadge = Programs.Count.ToString();
                    });
                }

                PrefetchScanner.EnrichWithLastUsed(list);

                _ = _dispatcher.BeginInvoke(() =>
                {
                    var upgradeable = Programs.Count(p => !string.IsNullOrEmpty(p.UpgradeAvailable));
                    var degraded = sourceHealth
                        .Where(h => h.Status != SelfTestStatus.Ok)
                        .Select(h => h.Source)
                        .ToList();
                    if (enrichment.IsDegraded || degraded.Count > 0)
                        StatusText = $"Package enrichment {enrichment.StatusDisplay.ToLowerInvariant()}: " +
                                     (degraded.Count > 0
                                         ? string.Join(", ", degraded)
                                         : enrichment.FailedSources.Count > 0
                                             ? string.Join(", ", enrichment.FailedSources.Select(issue => issue.Source).Take(3))
                                             : enrichment.Warnings.FirstOrDefault() ?? "review diagnostics") +
                                     ". Run deeppurgecli doctor for details.";
                    else if (upgradeable > 0)
                        StatusText = $"{upgradeable} programs have winget upgrades available";
                });
            }
            catch { /* non-fatal */ }
        }, ct);
    }

    // ═══════════════════════════════════════════════════════
    //  CLIPBOARD (TSV copy for all scan panels)
    // ═══════════════════════════════════════════════════════

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void CopyProgramsToClipboard()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("Name\tVersion\tPublisher\tSource\tFlags\tSignature\tSize\tInstalled");
        foreach (var p in FilteredPrograms)
            sb.AppendLine($"{p.DisplayName}\t{p.DisplayVersion}\t{p.Publisher}\t{p.SourceDisplay}\t{p.FlagsDisplay}\t{p.SignatureDisplay}\t{p.EstimatedSizeDisplay}\t{p.InstallDateDisplay}");
        SetClipboard(sb.ToString());
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void CopyJunkToClipboard()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("Category\tFiles\tSize");
        foreach (var c in JunkCategories)
            sb.AppendLine($"{c.Name}\t{c.Files.Count}\t{c.TotalSizeDisplay}");
        SetClipboard(sb.ToString());
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void CopyEvidenceToClipboard()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("Category\tItems\tSize");
        foreach (var c in TraceCategories)
            sb.AppendLine($"{c.Name}\t{c.ItemCount}\t{c.TotalSizeDisplay}");
        SetClipboard(sb.ToString());
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void CopyServicesToClipboard()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("Name\tDisplayName\tImagePath\tSignature");
        foreach (var s in Services)
            sb.AppendLine($"{s.Name}\t{s.DisplayName}\t{s.ImagePath}\t{s.SignatureDisplay}");
        SetClipboard(sb.ToString());
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void CopyAutorunsToClipboard()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("Name\tCommand\tLocation\tSignature");
        foreach (var a in Autoruns)
            sb.AppendLine($"{a.Name}\t{a.Command}\t{a.Location}\t{a.SignatureDisplay}");
        SetClipboard(sb.ToString());
    }

    private void SetClipboard(string text)
    {
        try
        {
            _dispatcher.Invoke(() => System.Windows.Clipboard.SetText(text));
            StatusText = $"Copied {text.Split('\n').Length - 2} rows to clipboard";
        }
        catch (Exception ex) { StatusText = $"Clipboard copy failed: {ex.Message}"; }
    }

    // ═══════════════════════════════════════════════════════
    //  REGISTRY HUNTER (Revo-style trace search)
    // ═══════════════════════════════════════════════════════

    public ObservableCollection<RegistryHit> RegistryHits { get; } = new();

    [ObservableProperty] public partial bool HunterUseRegex { get; set; }
    [ObservableProperty] public partial bool HunterSearchKeys { get; set; } = true;
    [ObservableProperty] public partial bool HunterSearchNames { get; set; } = true;
    [ObservableProperty] public partial bool HunterSearchData { get; set; } = true;
    [ObservableProperty] public partial int HunterLiveCount { get; set; }

    public async Task<int> HuntRegistryAsync(string needle)
    {
        if (!ExpertMode)
        {
            StatusText = "Turn on Expert mode in Settings to use Registry hunter.";
            return 0;
        }

        RegistryHits.Clear();
        HunterLiveCount = 0;

        if (string.IsNullOrWhiteSpace(needle) || needle.Length < 3)
        {
            StatusText = "Enter at least 3 characters to search the registry";
            return 0;
        }

        var scope = RegistrySearchScope.All;
        scope = (HunterSearchKeys ? scope : scope & ~RegistrySearchScope.Keys);
        scope = (HunterSearchNames ? scope : scope & ~RegistrySearchScope.Names);
        scope = (HunterSearchData ? scope : scope & ~RegistrySearchScope.Data);

        if (scope == 0)
        {
            StatusText = "Pick at least one search target (keys / names / data)";
            return 0;
        }

        var options = new RegistryHuntOptions(
            Scope: scope,
            UseRegex: HunterUseRegex,
            MaxHits: 500);

        var ct = RenewCts();
        IsBusy = true;
        StatusText = $"Searching registry for '{needle}'...";
        var sw = Stopwatch.StartNew();

        try
        {
            var progress = new Progress<int>(count =>
                _dispatcher.BeginInvoke(() => HunterLiveCount = count));

            var hits = await Task.Run(
                () => RegistryHunter.Search(needle, options, progress, ct),
                ct);

            foreach (var h in hits) RegistryHits.Add(h);
            HunterLiveCount = hits.Count;

            sw.Stop();
            StatusText = hits.Count >= options.MaxHits
                ? $"Registry hunter: {options.MaxHits}+ matches for '{needle}' (capped) in {sw.Elapsed.TotalSeconds:F1}s"
                : $"Registry hunter: {hits.Count} matches for '{needle}' in {sw.Elapsed.TotalSeconds:F1}s";
            return hits.Count;
        }
        finally
        {
            IsBusy = false;
            // CTS ownership moves to RenewCts — no manual dispose here.
        }
    }

    // ═══════════════════════════════════════════════════════
    //  DELETE-OPTIONS plumbing
    // ═══════════════════════════════════════════════════════

    /// <param name="category">"junk" or "evidence" applies that category's saved age limit.</param>
    public DeleteOptions CurrentDeleteOptions(string? category = null) => new(
        DryRun: DryRunEnabled,
        SecureDelete: SecureDeleteEnabled,
        UseRecycleBin: !SecureDeleteEnabled,
        MinAgeDays: category is null ? 0 : DeleteOptions.SettingsAgeFor(category));

    private void ShowOperationProgress(string initialText)
    {
        OperationProgress = 0;
        OperationProgressText = initialText;
        OperationProgressVisible = true;
    }

    private void HideOperationProgress()
    {
        OperationProgressVisible = false;
        OperationProgress = 0;
        OperationProgressText = "";
    }

    private void UpdateOperationProgress(DeleteProgress p, string verb)
    {
        _dispatcher.BeginInvoke(() =>
        {
            OperationProgress = p.Percent;
            var short_ = string.IsNullOrEmpty(p.CurrentItem)
                ? ""
                : p.CurrentItem.Length > 60 ? "…" + p.CurrentItem[^60..] : p.CurrentItem;
            OperationProgressText = $"{verb} {p.ItemsProcessed}/{p.ItemsTotal} · {short_}";
        });
    }

    private static string BuildSkippedSuffix(DeleteSummary summary)
    {
        if (summary.ItemsSkipped <= 0) return "";

        var first = summary.SkippedReasons.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(first))
            return $", {summary.ItemsSkipped} skipped";

        return $", {summary.ItemsSkipped} skipped; first: {TrimStatusDetail(first)}";
    }

    private static string TrimStatusDetail(string value)
        => value.Length <= 140 ? value : value[..137] + "...";

    private static void RecordCleanupSkippedReasons(string operation, DeleteSummary summary)
    {
        if (summary.ItemsSkipped <= 0) return;

        var detail = summary.SkippedReasons.Count > 0
            ? string.Join(" | ", summary.SkippedReasons.Take(5))
            : "No reason captured";
        ActivityLog.Record(
            operation,
            $"{summary.ItemsSkipped} skipped; {detail}",
            summary.BytesFreed,
            summary.ItemsSkipped,
            summary.DryRun);
    }

    /// <summary>
    /// Remove a program from the visible lists without re-scanning the entire
    /// registry. Called by the view after a successful uninstall so the user
    /// sees the program disappear immediately instead of staring at a stale
    /// row. A full <see cref="RefreshAsync"/> is still available behind the
    /// Refresh button if the uninstaller lied about success.
    /// </summary>
    public void RemoveProgramFromList(InstalledProgram program)
    {
        Programs.Remove(program);
        FilteredPrograms.Remove(program);
        ProgramCountText = $"{Programs.Count} programs";
        ProgramsBadge = Programs.Count.ToString();
    }

    public void OpenBackupFolder()
    {
        var dir = DataPaths.RegistryBackups;
        if (!Directory.Exists(dir))
        {
            StatusText = "No protected registry rollback artifacts have been created yet.";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = WindowsExecutableResolver.ResolveSystemHelper("explorer.exe"),
                Arguments = dir,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            StatusText = $"Could not open the protected backup folder: {ex.Message}";
        }
    }

    // ═══════════════════════════════════════════════════════
    //  HELPERS
    // ═══════════════════════════════════════════════════════

    public void UpdateSelectedCount()
    {
        int count = CurrentPanel switch
        {
            "Programs"      => FilteredPrograms.Count(p => p.IsSelected),
            "Junk"          => JunkCategories.Count(c => c.IsSelected),
            "Evidence"      => TraceCategories.Count(c => c.IsSelected),
            "EmptyFolders"  => EmptyFolders.Count(f => f.IsSelected),
            "ContextMenu"   => ContextMenuEntries.Count(c => c.IsSelected),
            "Services"      => Services.Count(s => s.IsSelected),
            "Tasks"         => ScheduledTasks.Count(t => t.IsSelected),
            _ => 0,
        };
        SelectedCountBadge = count > 0 ? $"{count} selected" : "";
    }

    public static string FormatSize(long bytes) => Core.Diagnostics.SizeFormatter.Format(bytes);

    public void CancelOperation()
    {
        try { _cts?.Cancel(); } catch { /* already disposed */ }
        try { _iconCts?.Cancel(); } catch { /* already disposed */ }
    }

    // ═══════════════════════════════════════════════════════
    //  INTERNAL: apply result sets
    // ═══════════════════════════════════════════════════════

    private void StartIconBackfill(IReadOnlyList<InstalledProgram> programs)
    {
        _iconCts?.Cancel();
        _iconCts?.Dispose();
        _iconCts = new CancellationTokenSource();
        var ct = _iconCts.Token;

        _ = Task.Run(() =>
        {
            foreach (var prog in programs)
            {
                if (ct.IsCancellationRequested) return;
                try
                {
                    var icon = IconExtractor.GetProgramIcon(
                        prog.DisplayIconPath, prog.UninstallString, prog.InstallLocation);
                    if (icon != null)
                        _dispatcher.BeginInvoke(() => prog.Icon = icon);
                }
                catch { /* icon extraction should never crash the app */ }
            }
        }, ct);
    }

    private void ApplyJunkResults(List<JunkCategory> cats)
    {
        JunkCategories.Clear();
        foreach (var c in cats) JunkCategories.Add(c);
        _totalJunkBytes = cats.Sum(c => c.ReclaimableSize);
        JunkBadge = FormatSize(_totalJunkBytes);
        TotalJunkDisplay = $"Junk: {FormatSize(_totalJunkBytes)}";
        JunkCardText = FormatSize(_totalJunkBytes);
        _loadedPanels.Add("Junk");
    }

    private void ApplyTaskResults(List<ScheduledTaskInfo> tasks)
    {
        ScheduledTasks.Clear();
        foreach (var t in tasks) ScheduledTasks.Add(t);
        var orphaned = tasks.Count(t => t.IsOrphaned);
        TasksBadge = orphaned > 0 ? $"{orphaned} orphaned" : $"{tasks.Count}";
        _loadedPanels.Add("Tasks");
    }

    private static string ScanConfidenceSuffix<T>(ScanResult<T> result)
    {
        if (!result.IsDegraded) return "";

        var sources = result.FailedSources
            .Select(issue => issue.Source)
            .Where(source => !string.IsNullOrWhiteSpace(source))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .ToList();
        var detail = sources.Count > 0
            ? $"; sources: {string.Join(", ", sources)}"
            : result.Warnings.Count > 0
                ? $"; {result.Warnings[0]}"
                : "";
        return $" [{result.StatusDisplay}{detail}]";
    }

    private void ApplyAutorunResults(List<AutorunEntry> autoruns)
    {
        Autoruns.Clear();
        foreach (var a in autoruns) Autoruns.Add(a);
        AutorunBadge = autoruns.Count.ToString();
        _loadedPanels.Add("Autorun");
        RefreshOwners();
    }

    private bool _hideMicrosoftAutoruns;

    /// <summary>Hides autoruns whose signature is valid and whose signer is Microsoft.</summary>
    public bool HideMicrosoftAutoruns
    {
        get => _hideMicrosoftAutoruns;
        set
        {
            if (!SetProperty(ref _hideMicrosoftAutoruns, value)) return;
            var view = System.Windows.Data.CollectionViewSource.GetDefaultView(Autoruns);
            view.Filter = value ? item => item is AutorunEntry { IsMicrosoftSigned: false } : null;
        }
    }

    /// <summary>
    /// Names the installed program behind each autorun and service. Runs again
    /// whenever either list or the program list loads, in whatever order.
    /// </summary>
    private void RefreshOwners()
    {
        if (Programs.Count == 0 || (Autoruns.Count == 0 && Services.Count == 0)) return;
        var matcher = new ProgramOwnerMatcher(Programs);
        foreach (var autorun in Autoruns) autorun.Owner = matcher.OwnerOf(autorun.Command);
        foreach (var service in Services) service.Owner = matcher.OwnerOf(service.ImagePath);
    }

    /// <summary>Shows the owner of a service or autorun in Programs, selected, for the user to uninstall.</summary>
    public InstalledProgram? FindOwnerInPrograms(ProgramOwner? owner)
    {
        if (owner?.Program is not { } program) return null;
        SearchFilter = string.Empty;
        return Programs.FirstOrDefault(p => ReferenceEquals(p, program)) ??
               Programs.FirstOrDefault(p => p.RegistryPath.Equals(program.RegistryPath, StringComparison.OrdinalIgnoreCase));
    }

    private void ApplyExtensionResults(List<BrowserExtension> exts)
    {
        BrowserExtensions.Clear();
        foreach (var e in exts) BrowserExtensions.Add(e);
        BrowserExtBadge = exts.Count.ToString();
        _loadedPanels.Add("BrowserExt");
    }

    private void ApplyWindowsAppResults(List<WindowsApp> apps)
    {
        WindowsApps.Clear();
        foreach (var a in apps) WindowsApps.Add(a);
        WindowsAppsBadge = apps.Count.ToString();
        _loadedPanels.Add("WindowsApps");
    }

    private void ApplyEvidenceResults(List<TraceCategory> traces)
    {
        TraceCategories.Clear();
        foreach (var t in traces) TraceCategories.Add(t);
        var total = traces.Sum(t => t.ItemCount);
        EvidenceBadge = total > 0 ? total.ToString() : "";
        _loadedPanels.Add("Evidence");
    }

    private void ApplyEmptyFolderResults(List<EmptyFolderInfo> empty)
    {
        EmptyFolders.Clear();
        foreach (var f in empty) EmptyFolders.Add(f);
        EmptyFoldersBadge = empty.Count > 0 ? empty.Count.ToString() : "";
        _loadedPanels.Add("EmptyFolders");
    }

    private void ApplyContextMenuResults(List<ContextMenuEntry> ctx)
    {
        ContextMenuEntries.Clear();
        foreach (var c in ctx) ContextMenuEntries.Add(c);
        var orphaned = ctx.Count(c => c.IsOrphaned);
        ContextMenuBadge = orphaned > 0 ? $"{orphaned} orphaned" : $"{ctx.Count}";
        _loadedPanels.Add("ContextMenu");
    }

    private void ApplyServiceResults(List<ServiceEntry> svcs)
    {
        Services.Clear();
        foreach (var s in svcs) Services.Add(s);
        var orphaned = svcs.Count(s => s.IsOrphaned);
        ServicesBadge = orphaned > 0 ? $"{orphaned} orphaned" : $"{svcs.Count}";
        _loadedPanels.Add("Services");
        RefreshOwners();
    }

    private void ApplyRestoreResults(List<RestorePointInfo> pts)
    {
        RestorePoints.Clear();
        foreach (var p in pts) RestorePoints.Add(p);
        _loadedPanels.Add("Restore");
    }
}
