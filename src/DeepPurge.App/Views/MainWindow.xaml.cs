using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DeepPurge.App.Tray;
using DeepPurge.App.ViewModels;
using DeepPurge.Core.App;
using DeepPurge.Core.Browsers;
using DeepPurge.Core.Execution;
using DeepPurge.Core.Export;
using DeepPurge.Core.FileSystem;
using DeepPurge.Core.Models;
using DeepPurge.Core.Packages;
using DeepPurge.Core.Safety;
using DeepPurge.Core.Schedule;
using DeepPurge.Core.Services;
using DeepPurge.Core.Shell;
using DeepPurge.Core.Startup;
using DeepPurge.Core.Tasks;

namespace DeepPurge.App.Views;

public partial class MainWindow : Window
{
    private static bool IsCaptureSession =>
        string.Equals(
            Environment.GetEnvironmentVariable("DEEPPURGE_CAPTURE_MODE"),
            "1",
            StringComparison.Ordinal);

    private readonly MainViewModel _vm;
    private DispatcherTimer? _toastTimer;
    private string _currentPanel = "Programs";
    private TrayIconService? _trayIcon;
    private bool _exitRequested;
    private string? _lastDriverOperationId;

    private static readonly IReadOnlyDictionary<string, string> PanelDescriptions =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Forced"] = "Clean up after a program whose uninstaller is missing or broken.",
            ["WindowsApps"] = "Store and packaged apps installed for your account.",
            ["Junk"] = "Temp files, caches and logs. Scan first, then clean the categories you check.",
            ["Evidence"] = "Browser history, recent files and other traces of what you've used.",
            ["EmptyFolders"] = "Folders with nothing in them. Junctions and links are never followed.",
            ["Disk"] = "What's taking up space on the Windows drive, and its biggest files.",
            ["Autorun"] = "What starts with Windows. Turning an entry off can be undone.",
            ["BrowserExt"] = "Extensions in each browser profile, with their permissions and risk.",
            ["ContextMenu"] = "Right-click menu entries whose program is gone.",
            ["Services"] = "Windows services, including ones whose program was removed.",
            ["Tasks"] = "Scheduled tasks and the programs they run.",
            ["Restore"] = "Windows restore points. Make one before a big cleanup.",
            ["DeletionRecovery"] = "Every cleanup DeepPurge recorded, and what can still be put back.",
            ["Hunter"] = "Search the registry for a program's name, publisher or folder.",
            ["Orphans"] = "Services, tasks, firewall rules and PATH entries left behind by removed programs.",
            ["Backups"] = "The .reg backups DeepPurge saves before it deletes registry keys.",
            ["Drivers"] = "Third-party driver packages, including older versions Windows still keeps.",
            ["StartupImpact"] = "How much each startup entry slows boot, taken from Windows' own boot traces.",
            ["Shortcuts"] = "Shortcuts that point to files that no longer exist.",
            ["Duplicates"] = "Identical files in your profile, grouped so you can pick which copies go.",
            ["Winapp2"] = "Community cleaning rules, checked against this PC before they run.",
            ["Repair"] = "SFC, DISM and cache rebuilds, with their output shown as they run.",
            ["Schedule"] = "Cleanups that run on a schedule, limited to the options you pick.",
            ["InstallMonitor"] = "Record what an installer changes so you can remove exactly that later.",
            ["Health"] = "A quick score for junk, usage traces, startup and free space.",
            ["Slimming"] = "Windows components you can remove to free space. Needs Expert mode.",
            ["History"] = "Cleanups and other maintenance run on this PC.",
            ["Settings"] = "Exclusions, cookies to keep, and how long DeepPurge keeps its own logs.",
            ["About"] = "Check that this copy is genuine, and see its version and checksum.",
        };

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;

        try
        {
            foreach (var name in ThemeManager.ThemeNames) cmbTheme.Items.Add(name);
            cmbTheme.SelectedIndex = ThemeManager.CurrentThemeIndex;
        }
        catch
        {
            cmbTheme.Items.Add("Default");
            cmbTheme.SelectedIndex = 0;
        }

        SourceInitialized += (_, _) =>
        {
            if (!IsCaptureSession)
                _trayIcon = new TrayIconService(this, _vm, RestoreFromTray, ExitFromTray, ShowToast);
        };
        Loaded += OnWindowLoaded;
        StateChanged += OnWindowStateChanged;
    }

    // =============================================================
    //  STARTUP
    // =============================================================

    private void UpdateSettingsUnreadableBanner()
    {
        if (!AppSettings.IsUnreadable)
        {
            settingsUnreadableBanner.Visibility = Visibility.Collapsed;
            return;
        }

        var copy = AppSettings.UnreadableCopyPath;
        txtSettingsUnreadable.Text = string.IsNullOrEmpty(copy)
            ? $"{AppSettings.UnreadableReason}. The file is left untouched."
            : $"{AppSettings.UnreadableReason}. The file is left untouched, and a copy is kept at {copy}.";
        settingsUnreadableBanner.Visibility = Visibility.Visible;
    }

    private void ResetUnreadableSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            AppSettings.ResetUnreadable();
            UpdateSettingsUnreadableBanner();
            ShowToast("Settings reset to defaults. Cleaning and uninstalling are available again.");
        }
        catch (Exception ex) { ShowToast($"Couldn't reset settings: {ex.Message}", isError: true); }
    }

    private void RestoreUnreadableSettings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Pick a DeepPurge settings export or backup",
            Filter = "Settings (*.json;*.bak)|*.json;*.bak|All files (*.*)|*.*",
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            AppSettings.RestoreUnreadable(dlg.FileName);
            UpdateSettingsUnreadableBanner();
            ShowToast("Settings restored. Cleaning and uninstalling are available again.");
        }
        catch (Exception ex) { ShowToast($"Couldn't restore settings: {ex.Message}", isError: true); }
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        UpdateSettingsUnreadableBanner();
        if (IsCaptureSession)
        {
            try
            {
                await _vm.RefreshAsync();
            }
            catch (Exception ex)
            {
                _vm.StatusText = $"Program inventory error: {ex.Message}";
            }
            finally
            {
                _vm.IsInitialScanRunning = false;
                FadeOutLoadingOverlay();
            }
            return;
        }

        // Retention runs on its own thread; it logs its own failures.
        _ = Task.Run(() => DeepPurge.Core.Diagnostics.PrivacyMaintenance.ApplyAutomatic("app start"));

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var scan = _vm.RunInitialScanAsync();
            var completed = await Task.WhenAny(scan, Task.Delay(Timeout.Infinite, cts.Token));
            if (completed != scan)
                ShowToast("Initial scan timed out — showing partial results", isWarning: true);
            else
                await scan;
        }
        catch (OperationCanceledException) { ShowToast("Initial scan timed out — showing partial results", isWarning: true); }
        catch (Exception ex) { ShowToast($"Startup scan error: {ex.Message}", isError: true); }
        finally { FadeOutLoadingOverlay(); }

        var target = (Application.Current as App)?.StartupTargetPath;
        if (!string.IsNullOrEmpty(target))
        {
            if (target.Contains("..")) target = null;
            if (target != null && (File.Exists(target) || Directory.Exists(target)))
            {
                txtForcedName.Text = Path.GetFileNameWithoutExtension(target);
                txtForcedPath.Text = Path.GetDirectoryName(target) ?? "";
                navForced.IsChecked = true;
                ShowToast($"Target: {Path.GetFileName(target)}");
            }
            else
            {
                ShowToast($"Target not found: {target}", isWarning: true);
            }
        }
    }

    private void FadeOutLoadingOverlay()
    {
        var anim = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(500))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        anim.Completed += (_, _) => LoadingOverlay.Visibility = Visibility.Collapsed;
        LoadingOverlay.BeginAnimation(OpacityProperty, anim);
    }

    // =============================================================
    //  THEME
    // =============================================================

    private void Theme_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (cmbTheme.SelectedIndex >= 0) ThemeManager.ApplyTheme(cmbTheme.SelectedIndex);
    }

    private void ThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        ThemeManager.ToggleLightDark();
        cmbTheme.SelectedIndex = ThemeManager.CurrentThemeIndex;
    }

    // =============================================================
    //  TOAST NOTIFICATIONS
    // =============================================================

    private void ShowToast(string message, bool isError = false, bool isWarning = false)
    {
        toastText.Text = message;
        // A resource reference, not FindResource, so the icon follows a theme switch while shown.
        if (isError)       { toastIcon.Text = "\uE711"; toastIcon.SetResourceReference(TextBlock.ForegroundProperty, "RedBrush"); }
        else if (isWarning){ toastIcon.Text = "\uE7BA"; toastIcon.SetResourceReference(TextBlock.ForegroundProperty, "YellowBrush"); }
        else               { toastIcon.Text = "\uE73E"; toastIcon.SetResourceReference(TextBlock.ForegroundProperty, "GreenBrush"); }

        // Screen readers announce a live region only when it raises the event, and they read its Name.
        AutomationProperties.SetName(toastPanel, message);
        AutomationProperties.SetLiveSetting(toastPanel, isError ? AutomationLiveSetting.Assertive : AutomationLiveSetting.Polite);
        (UIElementAutomationPeer.FromElement(toastPanel) ?? UIElementAutomationPeer.CreatePeerForElement(toastPanel))
            ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);

        toastPanel.IsHitTestVisible = true;
        toastPanel.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(250))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

        // Problems stay up long enough to read; a routine confirmation gets out of the way.
        var shownFor = isError ? 7000 : isWarning ? 5500 : 3500;
        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(shownFor) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer?.Stop();
            var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(400))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
            fadeOut.Completed += (_, _) => toastPanel.IsHitTestVisible = false;
            toastPanel.BeginAnimation(OpacityProperty, fadeOut);
        };
        _toastTimer.Start();
    }

    private void WarnStatus(string message)
    {
        _vm.StatusText = message;
        ShowToast(message, isWarning: true);
    }

    /// <summary>
    /// Toasts one administrative change. Returns true only when something
    /// changed, so callers update their lists on that and nothing else; a
    /// preview says what would happen.
    /// </summary>
    private bool ReportChange(AdministrativeMutationResult result, string done, string wouldDo, string notDone)
    {
        if (result.Succeeded)
        {
            ShowToast(done);
            return true;
        }
        if (result.Outcome == AdministrativeMutationOutcome.Preview)
        {
            _vm.StatusText = $"Preview: would {wouldDo}. Nothing was changed.";
            ShowToast(_vm.StatusText);
            return false;
        }
        ShowToast(result.Reason ?? notDone,
            isError: result.Outcome == AdministrativeMutationOutcome.Failed,
            isWarning: result.IsReviewOnly);
        return false;
    }

    /// <summary>
    /// Toasts a deletion batch from what the executor reports, not from what
    /// was selected: deleted (or, in Preview, would delete), skipped, failed.
    /// </summary>
    private void ReportDeletions(DeleteSummary summary, string noun)
    {
        var done = summary.DryRun ? summary.ItemsPreviewed : summary.ItemsConfirmed;
        var failed = summary.ItemsFailed + summary.ItemsCancelled;
        var skipped = summary.ItemsSkipped - failed;
        var notes = new List<string>();
        if (skipped > 0) notes.Add($"{skipped} skipped");
        if (failed > 0) notes.Add($"{failed} failed");
        var tail = notes.Count > 0 ? $" ({string.Join(", ", notes)})" : "";
        _vm.StatusText = summary.DryRun
            ? $"Preview: would delete {done} {noun}{tail}. Nothing was changed."
            : $"Deleted {done} {noun}{tail}";
        ShowToast(_vm.StatusText, isError: failed > 0 && done == 0, isWarning: notes.Count > 0);
    }

    /// <summary>
    /// Runs blocking work (registry, SCM, Task Scheduler, file system) off
    /// the UI thread, with IsBusy held until it ends however it ends.
    /// </summary>
    private async Task<T> RunBusyAsync<T>(string status, Func<T> work)
    {
        _vm.IsBusy = true;
        _vm.StatusText = status;
        try { return await Task.Run(work); }
        finally { _vm.IsBusy = false; }
    }

    /// <summary>Stops an action Preview can't simulate, and says so.</summary>
    private bool BlockedByPreview(string action)
    {
        if (!_vm.DryRunEnabled) return false;
        _vm.StatusText = $"Preview is on, so DeepPurge didn't {action}. Turn Preview off to do it.";
        ShowToast(_vm.StatusText, isWarning: true);
        return true;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.Minimized) return;
        HideToTray();
    }

    private void HideToTray()
    {
        Hide();
        _trayIcon?.ShowBackgroundHint();
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void ExitFromTray()
    {
        _exitRequested = true;
        Close();
    }

    // =============================================================
    //  NAVIGATION
    // =============================================================

    private UIElement[] AllPanels => new UIElement[]
    {
        dgPrograms, panelForced, dgWindowsApps, dgJunk, dgEvidence,
        dgEmptyFolders, panelDisk, dgAutorun, dgBrowserExt, dgContextMenu,
        dgServices, dgTasks, dgRestore, panelLeftovers,
        panelHunter, panelOrphans, panelDeletionRecovery, panelBackups,
        // v0.9 system-tools panels
        dgDrivers, dgStartupImpact, dgShortcuts, dgDuplicates,
        panelWinapp2, panelRepair, panelSchedule, panelInstallMonitor, panelHealth, panelSlimming,
        dgHistory, panelSettings, panelAbout,
    };

    private void NavButton_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb || dgPrograms == null) return;
        var tag = rb.Tag as string ?? "";
        _currentPanel = tag;
        _vm.CurrentPanel = tag;
        // Panels opened from code (a Health next step, a toast) keep their nav item in view.
        rb.BringIntoView();

        foreach (var p in AllPanels) p.Visibility = Visibility.Collapsed;

        bool isProgramPanel = tag == "Programs";
        toolbarMain.Visibility = isProgramPanel ? Visibility.Visible : Visibility.Collapsed;
        toolbarGeneric.Visibility = isProgramPanel ? Visibility.Collapsed : Visibility.Visible;
        genericButtons.Children.Clear();
        txtPanelSubtitle.Text = PanelDescriptions.TryGetValue(tag, out var description)
            ? description
            : "";

        // One loud button per panel: the destructive action is red, and a scan next to
        // it stays neutral. A panel without a destructive action keeps its scan as the
        // accent. Labels are sentence case, like the titles.
        switch (tag)
        {
            case "Programs":
                dgPrograms.Visibility = Visibility.Visible;
                break;
            case "Forced":
                panelForced.Visibility = Visibility.Visible; txtPanelTitle.Text = "Forced uninstall";
                break;
            case "WindowsApps":
                dgWindowsApps.Visibility = Visibility.Visible; txtPanelTitle.Text = "Windows apps";
                EnableWhenListed(AppendToolbarButton("Remove selected", RemoveWindowsApp_Click, "DangerButton"), dgWindowsApps);
                break;
            case "Junk":
                dgJunk.Visibility = Visibility.Visible; txtPanelTitle.Text = "Junk cleaner";
                AppendToolbarButton("Scan", ScanJunk_Click);
                EnableWhenListed(AppendToolbarButton("Clean selected", CleanJunk_Click, "DangerButton"), dgJunk);
                break;
            case "Evidence":
                dgEvidence.Visibility = Visibility.Visible; txtPanelTitle.Text = "Evidence remover";
                AppendToolbarButton("Scan", ScanEvidence_Click);
                EnableWhenListed(AppendToolbarButton("Clean selected", CleanEvidence_Click, "DangerButton"), dgEvidence);
                break;
            case "EmptyFolders":
                dgEmptyFolders.Visibility = Visibility.Visible; txtPanelTitle.Text = "Empty folders";
                AppendToolbarButton("Scan", ScanEmptyFolders_Click);
                EnableWhenListed(AppendToolbarButton("Delete selected", DeleteEmptyFolders_Click, "DangerButton"), dgEmptyFolders);
                break;
            case "Disk":
                panelDisk.Visibility = Visibility.Visible; txtPanelTitle.Text = "Disk analyzer";
                AppendToolbarButton("Scan system drive", ScanDisk_Click);
                EnableWhenListed(AppendToolbarButton("Delete selected files", DeleteLargeFiles_Click, "DangerButton"), dgLargeFiles);
                break;
            case "Autorun":
                dgAutorun.Visibility = Visibility.Visible; txtPanelTitle.Text = "Autorun manager";
                AppendToolbarButton(_vm.HideMicrosoftAutoruns ? ShowMicrosoftLabel : HideMicrosoftLabel, ToggleMicrosoftAutoruns_Click);
                AppendToolbarButton("Enable or disable", Ctx_ToggleAutorun_Click);
                AppendToolbarButton("Delete entry", DeleteAutorun_Click, "DangerButton");
                break;
            case "BrowserExt":
                dgBrowserExt.Visibility = Visibility.Visible; txtPanelTitle.Text = "Browser extensions";
                var removeExtension = AppendToolbarButton(
                    "Remove selected",
                    RemoveBrowserExt_Click,
                    "DangerButton");
                removeExtension.SetBinding(
                    IsEnabledProperty,
                    new System.Windows.Data.Binding("SelectedItem.IsRemovable")
                    {
                        Source = dgBrowserExt,
                        FallbackValue = false,
                    });
                break;
            case "ContextMenu":
                dgContextMenu.Visibility = Visibility.Visible; txtPanelTitle.Text = "Context menu cleaner";
                AppendToolbarButton("Scan", ScanContextMenu_Click);
                EnableWhenListed(AppendToolbarButton("Remove orphaned", RemoveContextMenu_Click, "DangerButton"), dgContextMenu);
                break;
            case "Services":
                dgServices.Visibility = Visibility.Visible; txtPanelTitle.Text = "Services";
                AppendToolbarButton("Scan", ScanServices_Click);
                AppendToolbarButton("Disable", DisableService_Click);
                var deleteService = AppendToolbarButton("Delete service", DeleteService_Click, "DangerButton");
                deleteService.SetBinding(
                    VisibilityProperty,
                    new System.Windows.Data.Binding(nameof(MainViewModel.ExpertMode))
                    {
                        Source = _vm,
                        Converter = new System.Windows.Controls.BooleanToVisibilityConverter(),
                    });
                break;
            case "Tasks":
                dgTasks.Visibility = Visibility.Visible; txtPanelTitle.Text = "Scheduled tasks";
                AppendToolbarButton("Scan", ScanTasks_Click);
                AppendToolbarButton("Delete task", DeleteTask_Click, "DangerButton");
                break;
            case "Restore":
                dgRestore.Visibility = Visibility.Visible; txtPanelTitle.Text = "Restore points";
                AppendToolbarButton("Create restore point", CreateRestorePoint_Click, "AccentButton");
                break;
            case "DeletionRecovery":
                panelDeletionRecovery.Visibility = Visibility.Visible; txtPanelTitle.Text = "Deletion recovery";
                AppendToolbarButton("Refresh", RefreshDeletionManifests_Click);
                EnableWhenListed(AppendToolbarButton("Preview restore", DryRunDeletionManifest_Click, "AccentButton"), dgDeletionManifests);
                EnableWhenListed(AppendToolbarButton("Restore selected", RestoreDeletionManifest_Click), dgDeletionManifests);
                AppendToolbarButton("Restore whole run", RestoreDeletionOperation_Click);
                AppendToolbarButton("Open logs", OpenDeletionManifestFolder_Click);
                AppendToolbarButton("Open backups", OpenDeletionBackupFolder_Click);
                MaybeAutoLoad("DeletionRecovery", () => _vm.LoadDeletionManifestsCommand.Execute(null));
                break;
            case "Hunter":
                panelHunter.Visibility = Visibility.Visible; txtPanelTitle.Text = "Registry hunter";
                break;
            case "Orphans":
                panelOrphans.Visibility = Visibility.Visible; txtPanelTitle.Text = "Orphaned artifacts";
                AppendToolbarButton("Scan", OrphanScan_Click, "AccentButton");
                MaybeAutoLoad("Orphans", () => _vm.ScanOrphansCommand.Execute(null));
                break;
            case "Backups":
                panelBackups.Visibility = Visibility.Visible; txtPanelTitle.Text = "Registry backups";
                break;

            case "Health":
                panelHealth.Visibility = Visibility.Visible; txtPanelTitle.Text = "Health dashboard";
                AppendToolbarButton("Run health check", (_, _) => _vm.RunHealthCheckCommand.Execute(null), "AccentButton");
                MaybeAutoLoad("Health", () => _vm.RunHealthCheckCommand.Execute(null));
                break;
            case "Slimming":
                panelSlimming.Visibility = Visibility.Visible; txtPanelTitle.Text = "System slimming";
                AppendToolbarButton("Scan components", (_, _) => _vm.ScanSlimmableCommand.Execute(null));
                AppendToolbarButton("Remove components", (_, _) => _vm.RunSlimCommand.Execute(null), "DangerButton");
                break;

            // ─── v0.9 SYSTEM TOOLS ───
            case "Drivers":
                dgDrivers.Visibility = Visibility.Visible; txtPanelTitle.Text = "Driver store";
                AppendToolbarButton("Scan", ScanDrivers_Click);
                AppendToolbarButton("Roll back last", RollbackDriver_Click);
                EnableWhenListed(AppendToolbarButton("Delete selected", DeleteDrivers_Click, "DangerButton"), dgDrivers);
                MaybeAutoLoad("Drivers", () => _vm.ScanDriversCommand.Execute(null));
                break;
            case "StartupImpact":
                dgStartupImpact.Visibility = Visibility.Visible; txtPanelTitle.Text = "Startup impact";
                AppendToolbarButton("Scan", ScanStartupImpact_Click, "AccentButton");
                MaybeAutoLoad("StartupImpact", () => _vm.ScanStartupImpactCommand.Execute(null));
                break;
            case "Shortcuts":
                dgShortcuts.Visibility = Visibility.Visible; txtPanelTitle.Text = "Broken shortcuts";
                AppendToolbarButton("Scan", ScanShortcuts_Click);
                EnableWhenListed(AppendToolbarButton("Recycle all", RecycleBrokenShortcuts_Click, "DangerButton"), dgShortcuts);
                MaybeAutoLoad("Shortcuts", () => _vm.ScanShortcutsCommand.Execute(null));
                break;
            case "Duplicates":
                dgDuplicates.Visibility = Visibility.Visible; txtPanelTitle.Text = "Duplicate files";
                AppendToolbarButton("Scan user profile", ScanDuplicates_Click);
                EnableWhenListed(AppendToolbarButton("Delete duplicates", DeleteDuplicates_Click, "DangerButton"), dgDuplicates);
                // No auto-scan on Duplicates — a user-profile walk is heavy and
                // the user should opt in explicitly.
                break;
            case "Winapp2":
                panelWinapp2.Visibility = Visibility.Visible; txtPanelTitle.Text = "Community cleaners (winapp2)";
                AppendToolbarButton("Refresh rules", LoadWinapp2_Click);
                EnableWhenListed(AppendToolbarButton("Run applicable rules", RunWinapp2_Click, "DangerButton"), dgWinapp2);
                MaybeAutoLoad("Winapp2", () => _vm.LoadWinapp2Command.Execute(null));
                break;
            case "Repair":
                panelRepair.Visibility = Visibility.Visible; txtPanelTitle.Text = "Repair Windows";
                break;
            case "Schedule":
                panelSchedule.Visibility = Visibility.Visible; txtPanelTitle.Text = "Scheduled cleaning";
                AppendToolbarButton("Create job", CreateScheduledJob_Click, "AccentButton");
                AppendToolbarButton("Refresh", RefreshSchedule_Click);
                AppendToolbarButton("Migrate legacy jobs", MigrateScheduledJobs_Click);
                AppendToolbarButton("Remove job", RemoveScheduledJob_Click, "DangerButton");
                // Refresh every time — schedule list is cheap and can change externally.
                _vm.RefreshScheduledJobsCommand.Execute(null);
                break;
            case "InstallMonitor":
                panelInstallMonitor.Visibility = Visibility.Visible; txtPanelTitle.Text = "Install monitor";
                break;
            case "History":
                dgHistory.Visibility = Visibility.Visible; txtPanelTitle.Text = "Activity history";
                _vm.LoadHistoryCommand.Execute(null);
                break;
            case "Settings":
                panelSettings.Visibility = Visibility.Visible; txtPanelTitle.Text = "Settings";
                AppendToolbarButton("Save settings", SaveSettings_Click, "AccentButton");
                AppendToolbarButton("Reload", ReloadSettings_Click);
                AppendToolbarButton("Import", ImportSettings_Click);
                AppendToolbarButton("Export", ExportSettings_Click);
                AppendToolbarButton("Prune old data", PrunePrivacyData_Click, "DangerButton");
                break;
            case "About":
                panelAbout.Visibility = Visibility.Visible; txtPanelTitle.Text = "About and updates";
                _vm.RefreshAboutTrustFacts();
                AppendToolbarButton("Recheck this copy", RefreshAboutTrust_Click);
                AppendToolbarButton("Copy SHA256", CopyAboutSha256_Click);
                break;
        }
    }

    // Tracks "this panel has been scanned at least once this session." The old
    // `if (Count == 0) Scan()` guard would re-trigger scans every time the user
    // navigated away and back if the previous scan returned zero results —
    // expensive for Drivers / Shortcuts scans.
    private readonly HashSet<string> _autoLoaded = new(StringComparer.OrdinalIgnoreCase);
    private void MaybeAutoLoad(string panel, Action load)
    {
        if (_autoLoaded.Add(panel)) load();
    }

    // ─── v0.9 panel click handlers — all delegate to VM commands so
    //     business logic stays out of the view. Keeps the Ctrl+F
    //     "where does X live?" search consistent with existing handlers.

    private void ScanDrivers_Click(object s, RoutedEventArgs e)
        => _vm.ScanDriversCommand.Execute(null);

    private async void DeleteDrivers_Click(object s, RoutedEventArgs e)
    {
        var row = dgDrivers.SelectedItem as DeepPurge.Core.Drivers.DriverPackage;
        if (row == null) { WarnStatus("Select a driver row first."); return; }
        if (!row.MutationSupported)
        {
            WarnStatus(string.IsNullOrWhiteSpace(row.SafetyReason)
                ? $"Driver {row.PublishedName} is protected or excluded."
                : row.SafetyReason);
            return;
        }

        var preview = _vm.DryRunEnabled;
        _vm.StatusText = preview
            ? $"Previewing removal of driver '{row.PublishedName}' ({row.OriginalName})..."
            : $"Exporting and removing driver '{row.PublishedName}' ({row.OriginalName})...";
        try
        {
            var result = await new DeepPurge.Core.Drivers.DriverStoreScanner().DeleteAsync(row, force: false, dryRun: preview);
            if (result.Outcome == DeepPurge.Core.Drivers.DriverMutationOutcome.Preview)
            {
                _vm.StatusText = $"Preview: would export and remove {row.PublishedName}. Nothing was changed.";
                ShowToast(_vm.StatusText);
                return;
            }
            row.LastOperationId = result.OperationId;
            row.LastMutationOutcome = result.Outcome;
            row.BackupDirectory = result.BackupDirectory;
            row.PackageSha256 = result.PackageSha256;
            if (result.Artifact is not null) _lastDriverOperationId = result.OperationId;

            _vm.StatusText = result.Outcome == DeepPurge.Core.Drivers.DriverMutationOutcome.Deleted
                ? $"Removed {row.PublishedName}; rollback ready ({result.OperationId})." +
                  (result.RebootRequired ? " Restart Windows to finish removing it." : "")
                : $"Driver {result.Outcome}: {result.Reason ?? result.Output.Trim()}";
            ShowToast(_vm.StatusText,
                isError: result.Outcome == DeepPurge.Core.Drivers.DriverMutationOutcome.Failed,
                isWarning: result.RebootRequired);
            if (result.Outcome == DeepPurge.Core.Drivers.DriverMutationOutcome.Deleted)
                _vm.ScanDriversCommand.Execute(null);
        }
        catch (Exception ex) { _vm.StatusText = $"Driver delete failed: {ex.Message}"; }
    }

    private async void RollbackDriver_Click(object s, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastDriverOperationId))
        {
            WarnStatus("No driver rollback operation is available in this session.");
            return;
        }
        if (BlockedByPreview("roll back the driver")) return;

        _vm.StatusText = $"Validating driver backup {_lastDriverOperationId}...";
        try
        {
            var result = await new DeepPurge.Core.Drivers.DriverStoreScanner()
                .RollbackAsync(_lastDriverOperationId);
            _vm.StatusText = result.Outcome == DeepPurge.Core.Drivers.DriverMutationOutcome.Restored
                ? $"Restored {result.PublishedName} from its verified backup." +
                  (result.RebootRequired ? " Restart Windows to finish installing it." : "")
                : $"Driver rollback {result.Outcome}: {result.Reason ?? result.Output.Trim()}";
            ShowToast(_vm.StatusText,
                isError: result.Outcome == DeepPurge.Core.Drivers.DriverMutationOutcome.Failed,
                isWarning: result.RebootRequired);
            if (result.Outcome == DeepPurge.Core.Drivers.DriverMutationOutcome.Restored)
                _vm.ScanDriversCommand.Execute(null);
        }
        catch (Exception ex) { _vm.StatusText = $"Driver rollback failed: {ex.Message}"; }
    }

    private void ScanStartupImpact_Click(object s, RoutedEventArgs e)
        => _vm.ScanStartupImpactCommand.Execute(null);

    private void ScanShortcuts_Click(object s, RoutedEventArgs e)
        => _vm.ScanShortcutsCommand.Execute(null);

    private void RecycleBrokenShortcuts_Click(object s, RoutedEventArgs e)
        => _vm.RecycleBrokenShortcutsCommand.Execute(null);

    private void ScanDuplicates_Click(object s, RoutedEventArgs e)
        => _vm.ScanDuplicatesCommand.Execute(null);

    private void DeleteDuplicates_Click(object s, RoutedEventArgs e)
    {
        if (_vm.DuplicateGroups.Count == 0) { WarnStatus("Run a duplicate scan first."); return; }
        if (_vm.DuplicateGroups.Any(g => !g.HasExplicitKeeper))
        {
            WarnStatus("Select a retained keeper in every duplicate group first.");
            return;
        }
        var wasted = _vm.DuplicateGroups.Sum(g => g.WastedBytes);
        _vm.StatusText = $"Deleting selected copies from {DeepPurge.Core.Diagnostics.Plural.Of(_vm.DuplicateGroups.Count, "group")}, {DeepPurge.Core.Diagnostics.SizeFormatter.Format(wasted)} reclaimable" +
                         (_vm.DryRunEnabled ? " (dry-run)" : "") + "...";
        _vm.DeleteDuplicatesCommand.Execute(null);
    }

    private void LoadWinapp2_Click(object s, RoutedEventArgs e)
        => _vm.LoadWinapp2Command.Execute(null);

    private void RunWinapp2_Click(object s, RoutedEventArgs e)
    {
        if (_vm.Winapp2Entries.Count == 0) { WarnStatus("Load community cleaners first."); return; }
        _vm.StatusText = $"Running {_vm.Winapp2Entries.Count} applicable cleaners" +
                         (_vm.DryRunEnabled ? " (dry-run)" : "") + "...";
        _vm.RunWinapp2Command.Execute(null);
    }

    private void CreateScheduledJob_Click(object s, RoutedEventArgs e)
    {
        var name = txtScheduleName.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            WarnStatus("Enter a scheduled job name.");
            return;
        }

        if (!TryParseScheduleTime(txtScheduleTime.Text, out var hour, out var minute))
        {
            WarnStatus("Enter schedule time as HH:MM.");
            return;
        }

        var frequency = ParseScheduleFrequency(GetComboTag(cmbScheduleFrequency, "Weekly"));
        var day = ParseDayOfWeek(GetComboTag(cmbScheduleDay, "Monday"));
        var args = GetComboTag(cmbSchedulePreset, "clean junk evidence");

        var ok = _vm.CreateScheduledJob(name, frequency, day, hour, minute, args);
        ShowToast(ok ? $"Scheduled {name}" : _vm.StatusText, isError: !ok);
    }

    private void RemoveScheduledJob_Click(object s, RoutedEventArgs e)
    {
        if (lstScheduledJobs.SelectedItem is not ScheduledJobInfo job ||
            string.IsNullOrWhiteSpace(job.Name))
        {
            WarnStatus("Select a scheduled job first.");
            return;
        }

        var ok = _vm.DeleteScheduledJob(job.Name);
        ShowToast(ok ? $"Removed {job.Name}" : _vm.StatusText, isError: !ok);
    }

    private void MigrateScheduledJobs_Click(object s, RoutedEventArgs e)
    {
        var ok = _vm.MigrateLegacyScheduledJobs();
        ShowToast(_vm.StatusText, isError: !ok);
    }

    private void RefreshSchedule_Click(object s, RoutedEventArgs e)
        => _vm.RefreshScheduledJobsCommand.Execute(null);

    private static bool TryParseScheduleTime(string value, out int hour, out int minute)
    {
        hour = 0;
        minute = 0;
        var parts = (value ?? "").Trim().Split(':', StringSplitOptions.TrimEntries);
        return parts.Length is 1 or 2 &&
               int.TryParse(parts[0], out hour) &&
               int.TryParse(parts.Length == 2 ? parts[1] : "0", out minute) &&
               hour is >= 0 and <= 23 &&
               minute is >= 0 and <= 59;
    }

    private static string GetComboTag(ComboBox combo, string fallback)
        => combo.SelectedItem is ComboBoxItem item && item.Tag is not null
            ? item.Tag.ToString() ?? fallback
            : fallback;

    private static ScheduleFrequency ParseScheduleFrequency(string value)
        => Enum.TryParse<ScheduleFrequency>(value, ignoreCase: true, out var frequency)
            ? frequency
            : ScheduleFrequency.Weekly;

    private static DayOfWeek ParseDayOfWeek(string value)
        => Enum.TryParse<DayOfWeek>(value, ignoreCase: true, out var day)
            ? day
            : DayOfWeek.Monday;

    private void SaveSettings_Click(object s, RoutedEventArgs e)
    {
        var ok = _vm.SaveSettingsEditor();
        ShowToast(ok ? "Settings saved" : _vm.StatusText, isWarning: !ok);
    }

    private void ReloadSettings_Click(object s, RoutedEventArgs e)
    {
        _vm.ReloadSettingsEditor();
        ShowToast("Settings reloaded");
    }

    private void ExportSettings_Click(object s, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export DeepPurge Settings",
            Filter = "JSON Settings (*.json)|*.json",
            FileName = $"DeepPurge_Settings_{DateTime.Now:yyyyMMdd}.json",
        };
        if (dlg.ShowDialog(this) != true) return;

        var ok = _vm.ExportSettingsTo(dlg.FileName);
        ShowToast(ok ? "Settings exported" : _vm.StatusText, isError: !ok);
    }

    private void ImportSettings_Click(object s, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import DeepPurge Settings",
            Filter = "JSON Settings (*.json)|*.json",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) != true) return;

        var ok = _vm.ImportSettingsFrom(dlg.FileName);
        ShowToast(ok ? "Settings imported" : _vm.StatusText, isError: !ok);
    }

    private void PrunePrivacyData_Click(object s, RoutedEventArgs e)
    {
        var ok = _vm.PrunePrivacyData();
        ShowToast(ok ? "Old logs and manifests pruned" : _vm.StatusText, isError: !ok);
    }

    private void RefreshAboutTrust_Click(object s, RoutedEventArgs e)
    {
        _vm.RefreshAboutTrustFacts();
        ShowToast("Executable trust facts refreshed");
    }

    private void CopyAboutSha256_Click(object s, RoutedEventArgs e)
    {
        var value = _vm.LocalSha256Display;
        if (string.IsNullOrWhiteSpace(value) ||
            value.Contains("unavailable", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("not calculated", StringComparison.OrdinalIgnoreCase))
        {
            ShowToast("Refresh trust facts before copying SHA256", isWarning: true);
            return;
        }

        try
        {
            Clipboard.SetText(value);
            ShowToast("Executable SHA256 copied");
        }
        catch (Exception ex)
        {
            ShowToast($"Copy failed: {ex.Message}", isError: true);
        }
    }

    /// <summary>
    /// Auto-scroll the Repair output box to the tail as new lines stream in.
    /// Wired via TextChanged so it's independent of which repair button
    /// produced the output.
    /// </summary>
    private void RepairOutput_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (sender is System.Windows.Controls.TextBox tb) tb.ScrollToEnd();
    }

    /// <summary>
    /// Add a button to the generic toolbar in the order you call this method.
    /// (The old code inserted at index 0, which reversed the intended order.)
    /// </summary>
    private Button AppendToolbarButton(string text, RoutedEventHandler handler, string? style = null)
    {
        var btn = new Button
        {
            Content = text,
            Margin = new Thickness(6, 0, 0, 6),
            Padding = new Thickness(14, 6, 14, 6),
            MinHeight = 34,
            ToolTip = BuildToolbarHelpText(text),
        };
        AutomationProperties.SetName(btn, text);
        AutomationProperties.SetHelpText(btn, BuildToolbarHelpText(text));
        if (style != null) btn.Style = (Style)FindResource(style);
        switch (text)
        {
            case "Delete entry":
            case "Enable or disable":
                btn.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding("SelectedItem.MutationSupported")
                {
                    Source = dgAutorun,
                    FallbackValue = false,
                });
                break;
            case "Disable":
                btn.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding("SelectedItem.MutationSupported")
                {
                    Source = dgServices,
                    FallbackValue = false,
                });
                break;
            case "Delete service":
                btn.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding("SelectedItem.DeletionSupported")
                {
                    Source = dgServices,
                    FallbackValue = false,
                });
                break;
            case "Delete task":
                btn.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding("SelectedItem.MutationSupported")
                {
                    Source = dgTasks,
                    FallbackValue = false,
                });
                break;
            case "Remove job":
                btn.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding("SelectedItem.DeletionSupported")
                {
                    Source = lstScheduledJobs,
                    FallbackValue = false,
                });
                break;
            case "Remove components":
                btn.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding(nameof(MainViewModel.ExpertMode))
                {
                    Source = _vm,
                    FallbackValue = false,
                });
                ToolTipService.SetShowOnDisabled(btn, true);
                break;
        }
        btn.Click += handler;
        genericButtons.Children.Add(btn);
        return btn;
    }

    /// <summary>
    /// Keep a toolbar action off until its list has rows, so a delete button
    /// never looks ready on an empty panel. Its tooltip still shows while it's off.
    /// </summary>
    private static Button EnableWhenListed(Button btn, ItemsControl list)
    {
        btn.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding(nameof(ItemsControl.HasItems))
        {
            Source = list,
            FallbackValue = false,
        });
        ToolTipService.SetShowOnDisabled(btn, true);
        return btn;
    }

    private static string BuildToolbarHelpText(string text)
    {
        return text switch
        {
            "Scan system drive" => $"Scan the Windows system drive ({GetSystemDriveLabel()}) for folder sizes and large files.",
            "Preview restore" => "Show which registry and file entries can come back, without restoring anything.",
            "Restore selected" => "Restore the selected deletion record where rollback data is available.",
            "Restore whole run" => "Restore everything one cleanup run removed, where rollback data is available.",
            "Run applicable rules" => "Run the community cleaner rules that match this PC, using the current safety mode.",
            "Delete duplicates" => "Delete the extra copies after the scan groups files with matching hashes.",
            "Delete selected files" => "Delete the selected large files. Preview and secure delete in the status bar apply.",
            "Recycle all" => "Move every broken shortcut found to the Recycle Bin.",
            "Create job" => "Create a scheduled DeepPurge cleanup job from the selected preset.",
            "Remove job" => "Remove the selected scheduled DeepPurge cleanup job.",
            "Remove components" => "Remove the checked Windows components. Needs Expert mode, which you can turn on in Settings.",
            "Migrate legacy jobs" => "Move cleanup jobs made by older DeepPurge versions to the current format.",
            "Open logs" => "Open the folder that holds deletion records.",
            "Open backups" => "Open the folder that holds registry backup exports.",
            "Enable or disable" => "Switch the selected startup entry off, or back on. Nothing is deleted.",
            "Roll back last" => "Put back the driver package deleted last in this session, from its backup.",
            "Save settings" => "Save these settings to settings.json.",
            "Reload" => "Discard unsaved changes and load the saved settings again.",
            "Import" => "Load settings from a JSON settings file.",
            "Export" => "Save these settings to a JSON file you choose.",
            "Recheck this copy" => "Check the running copy's path, signature and SHA256 again.",
            "Copy SHA256" => "Copy the running copy's SHA256 to compare with the checksum on the release page.",
            _ => text,
        };
    }

    private static string GetSystemDriveLabel()
    {
        var root = Path.GetPathRoot(Environment.SystemDirectory);
        return string.IsNullOrWhiteSpace(root) ? "system drive" : root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    // =============================================================
    //  PROGRAMS — UNINSTALL / SCAN / LEFTOVERS
    // =============================================================

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        var program = GetSelectedProgram();
        if (program == null) { WarnStatus("Select a program to uninstall."); return; }
        if (!program.CanUninstall)
        {
            ShowToast(program.RemovalStatus, isWarning: true);
            return;
        }

        try
        {
            if (!_vm.DryRunEnabled && !await CloseRunningProgramFirstAsync(program)) return;
            var result = await _vm.UninstallAsync(program, GetScanMode());
            if (result?.IsPreview == true)
            {
                ShowToast($"{result.Output.TrimEnd('.')}. Nothing was changed.");
                return;
            }
            var ok = result?.Success == true;
            var unconfirmed = result?.RemovalUnconfirmedReason ?? string.Empty;

            // Drop the row immediately on confirmed success so the user sees
            // the uninstall take effect without waiting for a full re-scan.
            if (ok && !result!.IsPreview && unconfirmed.Length == 0) _vm.RemoveProgramFromList(program);

            if (result?.LeftoverScan != null)
            {
                _vm.ShowLeftoverResults(result.LeftoverScan);
                foreach (var p in AllPanels) p.Visibility = Visibility.Collapsed;
                panelLeftovers.Visibility = Visibility.Visible;
                btnDeleteLeftovers.IsEnabled = true;
            }

            var restoreNote = result?.RestorePoint is { } point ? $" {point.Summary}" : "";
            var restartNote = result?.RebootRequested == true
                ? " Restart Windows to finish (Restart, not Shut down). DeepPurge offers to finish the cleanup the next time it opens."
                : "";
            if (!ok && result?.FailureExplanation is { Length: > 0 } why)
            {
                _vm.StatusText = $"{program.DisplayName} wasn't uninstalled. {why}";
                ShowToast(_vm.StatusText + restoreNote, isError: true);
            }
            else if (ok && unconfirmed.Length > 0)
                ShowToast(
                    $"{program.DisplayName}'s uninstaller finished, but {unconfirmed}. Leftovers are listed for review only.{restartNote}{restoreNote}",
                    isWarning: true);
            else
            {
                var oneDrive = ok ? OneDriveFolders.ReinstallNote(program.InstallLocation) : "";
                ShowToast(
                    (ok ? $"Uninstalled {program.DisplayName}." : $"Uninstall may have issues for {program.DisplayName}.") +
                    restartNote + (oneDrive.Length > 0 ? " " + oneDrive : "") + restoreNote,
                    isWarning: !ok || restartNote.Length > 0 || oneDrive.Length > 0 || result?.RestorePoint is { Covered: false });
            }
        }
        catch (Exception ex) { ShowToast($"Error: {ex.Message}", isError: true); }
    }

    private InstalledProgram? _closeAndContinueTarget;
    private DateTime _closeAndContinueAtUtc;

    /// <summary>
    /// True when nothing of the program is running, or the user clicked
    /// Uninstall a second time and its processes closed. The first click only
    /// says what's running; there's no dialog.
    /// </summary>
    private async Task<bool> CloseRunningProgramFirstAsync(InstalledProgram program)
    {
        var running = await Task.Run(() => Core.Uninstall.RunningProgramGuard.ProcessesOf(program));
        if (running.Count == 0) return true;

        var names = Core.Uninstall.RunningProgramGuard.Describe(running);
        var confirmed = ReferenceEquals(_closeAndContinueTarget, program) &&
                        DateTime.UtcNow - _closeAndContinueAtUtc < TimeSpan.FromSeconds(30);
        if (!confirmed)
        {
            _closeAndContinueTarget = program;
            _closeAndContinueAtUtc = DateTime.UtcNow;
            WarnStatus($"{program.DisplayName} is running ({names}). Click Uninstall again to close it and continue.");
            return false;
        }

        _closeAndContinueTarget = null;
        _vm.StatusText = $"Closing {names}...";
        var still = await Core.Uninstall.RunningProgramGuard.CloseAsync(running, TimeSpan.FromSeconds(10));
        if (still.Count == 0) return true;
        WarnStatus($"Couldn't close {string.Join(", ", still)}. Close it yourself, then uninstall.");
        return false;
    }

    private async void ScanLeftovers_Click(object sender, RoutedEventArgs e)
    {
        var program = GetSelectedProgram();
        if (program == null) { WarnStatus("Select a program to scan."); return; }

        try
        {
            var result = await _vm.ScanLeftoversAsync(program, GetScanMode());
            _vm.ShowLeftoverResults(result);
            foreach (var p in AllPanels) p.Visibility = Visibility.Collapsed;
            panelLeftovers.Visibility = Visibility.Visible;
            btnDeleteLeftovers.IsEnabled = true;

            ShowToast($"Found {_vm.RegistryLeftovers.Count + _vm.FileLeftovers.Count} leftovers");
        }
        catch (Exception ex) { ShowToast($"Scan error: {ex.Message}", isError: true); }
    }

    // The filter toggles are bound to the view model, which has already flipped by the time Click runs.
    private void ToggleChangedFilter_Click(object sender, RoutedEventArgs e)
    {
        _vm.StatusText = _vm.ShowOnlyChanged ? _vm.ChangedSummary : "Showing every program.";
    }

    private async void FinishRemoval_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.DryRunEnabled)
        {
            WarnStatus("Turn off Preview to finish this removal. It deletes files.");
            return;
        }
        try
        {
            var outcome = await _vm.FinishNextRemovalAsync();
            if (outcome is not { } done) { WarnStatus("Nothing left to finish. Another DeepPurge window may have done it, or the history couldn't be read (see the log)."); return; }

            _vm.ShowLeftoverResults(done.Scan);
            foreach (var p in AllPanels) p.Visibility = Visibility.Collapsed;
            panelLeftovers.Visibility = Visibility.Visible;
            btnDeleteLeftovers.IsEnabled = true;

            var files = done.Finished.LockedFiles;
            var deleted = files.Count(f => f.Outcome == Core.History.LockedLeftoverOutcome.Deleted);
            var replaced = files.Where(f => f.Outcome == Core.History.LockedLeftoverOutcome.Replaced).ToList();
            var failed = files.Count(f => f.Outcome == Core.History.LockedLeftoverOutcome.Failed);
            var name = done.Finished.Record.Program.DisplayName;
            var message = files.Count == 0
                ? $"Scanned what {name} left behind. Review the list and delete what you don't need."
                : $"Deleted {DeepPurge.Core.Diagnostics.Plural.Of(deleted, "file")} {name} had locked." +
                  (replaced.Count > 0 ? $" Left {replaced.Count} alone because a different file sits there now ({System.IO.Path.GetFileName(replaced[0].Path)}{(replaced.Count > 1 ? ", ..." : "")})." : "") +
                  (failed > 0 ? $" {failed} still couldn't be deleted and may show in the list." : "") +
                  " Review what's left below.";
            ShowToast(message, isWarning: replaced.Count > 0 || failed > 0);
        }
        catch (Exception ex) { ShowToast($"Couldn't finish the removal: {ex.Message}", isError: true); }
    }

    private async void DismissRemoval_Click(object sender, RoutedEventArgs e)
    {
        try { await _vm.DismissNextRemovalAsync(); }
        catch (Exception ex) { ShowToast($"Couldn't dismiss it: {ex.Message}", isError: true); }
    }

    private void ToggleBrokenFilter_Click(object sender, RoutedEventArgs e)
    {
        _vm.StatusText = _vm.ShowOnlyBroken
            ? (_vm.FilteredPrograms.Count == 1
                ? "1 program has a missing uninstaller. Select it and click Forced uninstall."
                : $"{_vm.FilteredPrograms.Count} programs have a missing uninstaller. Select one and click Forced uninstall.")
            : "Showing every program.";
    }

    /// <summary>
    /// Hands the selected program to Forced Uninstall. Its install folder is
    /// filled in only when it's the program's own, never a drive root, a
    /// Windows or profile folder, or a folder holding another program.
    /// </summary>
    private async void OpenInForced_Click(object sender, RoutedEventArgs e)
    {
        if (dgPrograms.SelectedItem is not InstalledProgram program)
        {
            WarnStatus("Select a program first.");
            return;
        }
        var inventory = _vm.Programs.ToList();
        var (folder, reason) = await Task.Run(() =>
        {
            var f = Core.Uninstall.UninstallEngine.ForcedScanFolder(program, inventory, out var why);
            return (f, why);
        });
        txtForcedName.Text = program.DisplayName;
        txtForcedPath.Text = folder;
        navForced.IsChecked = true;
        if (reason.Length > 0)
            WarnStatus($"Forced uninstall will search by name only: {reason}.");
        else
            _vm.StatusText = $"Forced uninstall is set up for {program.DisplayName}. Choose Scan for leftovers to find what it left.";
    }

    private string _folderUninstallerOffered = "";

    /// <summary>
    /// Looks in the Forced Uninstall folder for an unregistered Inno Setup or
    /// NSIS uninstaller. The first click says what it found; a second click
    /// runs it, interactively and one at a time, through the same checks as
    /// any other uninstaller (the shared-folder guard among them).
    /// </summary>
    private async void FindFolderUninstaller_Click(object sender, RoutedEventArgs e)
    {
        var folder = txtForcedPath.Text.Trim();
        if (folder.Length == 0) { WarnStatus("Pick the program's install folder first."); return; }
        try
        {
            var found = await Task.Run(() => LocalUninstallerFinder.Find(folder));
            if (found.Count == 0)
            {
                _folderUninstallerOffered = "";
                WarnStatus($"No Inno Setup or NSIS uninstaller in {folder}. Run Forced Scan to find what's left.");
                return;
            }

            var first = found[0];
            if (!first.ExePath.Equals(_folderUninstallerOffered, StringComparison.OrdinalIgnoreCase))
            {
                _folderUninstallerOffered = first.ExePath;
                var more = found.Count > 1 ? $" ({found.Count - 1} more found)" : "";
                _vm.StatusText = $"Found {first.Kind} uninstaller {first.ExePath}{more}. Click Find its uninstaller again to run it.";
                ShowToast(_vm.StatusText);
                return;
            }

            _folderUninstallerOffered = "";
            var program = LocalUninstallerFinder.AsProgram(first);
            var result = await _vm.UninstallAsync(program, GetScanMode());
            if (result?.IsPreview == true)
            {
                ShowToast($"{result.Output.TrimEnd('.')}. Nothing was changed.");
                return;
            }
            if (result is { Success: false, UninstallerSkipped: true })
            {
                WarnStatus($"{first.ExePath} wasn't run. {result.ErrorOutput}");
                return;
            }
            if (result?.LeftoverScan != null)
            {
                _vm.ShowLeftoverResults(result.LeftoverScan);
                foreach (var p in AllPanels) p.Visibility = Visibility.Collapsed;
                panelLeftovers.Visibility = Visibility.Visible;
                btnDeleteLeftovers.IsEnabled = true;
            }
            ShowToast(result?.Success == true
                ? $"{first.Kind} uninstaller finished. Review what it left."
                : $"The uninstaller in {first.Folder} may not have finished.", isWarning: result?.Success != true);
        }
        catch (Exception ex) { ShowToast($"Error: {ex.Message}", isError: true); }
    }

    private async void ForcedScan_Click(object sender, RoutedEventArgs e)
    {
        var name = txtForcedName.Text.Trim();
        if (string.IsNullOrEmpty(name)) { WarnStatus("Enter a program name."); return; }

        try
        {
            var folder = string.IsNullOrWhiteSpace(txtForcedPath.Text) ? null : txtForcedPath.Text.Trim();
            var refusal = await Task.Run(() => Core.Uninstall.UninstallEngine.ForcedUninstallRefusal(name, folder));
            if (refusal.Length > 0) { WarnStatus(refusal); return; }
            var hiddenDrive = await Task.Run(() => Core.Diagnostics.MappedDrives.Explain(folder));
            if (hiddenDrive.Length > 0) { WarnStatus(hiddenDrive); return; }
            var scanResult = await _vm.ForcedScanAsync(name, folder, GetScanMode());
            _vm.ShowLeftoverResults(scanResult);
            foreach (var p in AllPanels) p.Visibility = Visibility.Collapsed;
            panelLeftovers.Visibility = Visibility.Visible;
            btnDeleteLeftovers.IsEnabled = true;

            ShowToast($"Found {scanResult.RegistryLeftovers.Count + scanResult.FileLeftovers.Count} leftovers");
        }
        catch (Exception ex) { ShowToast($"Error: {ex.Message}", isError: true); }
    }

    private async void DeleteLeftovers_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.CurrentScanResult == null) { WarnStatus("Scan for leftovers before deleting."); return; }

        var regItems = _vm.RegistryLeftovers.Where(i => i.IsSelected).ToList();
        var fileItems = _vm.FileLeftovers.Where(i => i.IsSelected).ToList();
        if (regItems.Count == 0 && fileItems.Count == 0)
        {
            WarnStatus("Select registry or file leftovers to delete.");
            return;
        }

        int blocked = 0;
        foreach (var item in regItems.ToList())
        {
            if (!SafetyGuard.IsRegistryPathSafeToDelete(item.Path))
            { item.IsSelected = false; regItems.Remove(item); blocked++; }
        }
        foreach (var item in fileItems.ToList())
        {
            if (!SafetyGuard.IsPathSafeToDelete(item.Path))
            { item.IsSelected = false; fileItems.Remove(item); blocked++; }
        }
        if (blocked > 0) ShowToast($"{blocked} protected items skipped", isWarning: true);

        try
        {
            var (reg, file) = await _vm.DeleteLeftoversAsync();
            ShowToast($"Deleted {reg} registry + {file} file leftovers");
            dgRegistryLeftovers.Items.Refresh();
            dgFileLeftovers.Items.Refresh();
        }
        catch (Exception ex) { ShowToast($"Delete error: {ex.Message}", isError: true); }
    }

    private void BackToPrograms_Click(object sender, RoutedEventArgs e)
    {
        panelLeftovers.Visibility = Visibility.Collapsed;
        dgPrograms.Visibility = Visibility.Visible;
    }

    private void SelectAllSafe_Click(object sender, RoutedEventArgs e)
    {
        _vm.SelectAllSafe();
        dgRegistryLeftovers.Items.Refresh();
        dgFileLeftovers.Items.Refresh();
    }

    private void DeselectAll_Click(object sender, RoutedEventArgs e)
    {
        _vm.DeselectAll();
        dgRegistryLeftovers.Items.Refresh();
        dgFileLeftovers.Items.Refresh();
    }

    // =============================================================
    //  PANEL ACTIONS (SafetyGuard protected)
    // =============================================================

    private async void ScanJunk_Click(object sender, RoutedEventArgs e) => await _vm.ScanJunkAsync();

    private async void CleanJunk_Click(object sender, RoutedEventArgs e)
    {
        var selected = _vm.JunkCategories.Where(c => c.IsSelected && c.Files.Count > 0).ToList();
        if (selected.Count == 0) { WarnStatus("Select at least one junk category with detected files."); return; }

        try { await _vm.CleanJunkAsync(selected); }
        catch (Exception ex) { ShowToast($"Clean error: {ex.Message}", isError: true); }
    }

    private async void ScanEvidence_Click(object sender, RoutedEventArgs e) => await _vm.ScanEvidenceAsync();

    private async void CleanEvidence_Click(object sender, RoutedEventArgs e)
    {
        var selected = _vm.TraceCategories.Where(c => c.IsSelected).ToList();
        if (selected.Count == 0) { WarnStatus("Select at least one evidence category to clean."); return; }
        try
        {
            await _vm.CleanEvidenceAsync(selected);
            ShowToast(_vm.StatusText, isWarning: _vm.StatusText.Contains("skipped", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) { ShowToast($"Clean error: {ex.Message}", isError: true); }
    }

    private async void ScanEmptyFolders_Click(object sender, RoutedEventArgs e) => await _vm.ScanEmptyFoldersAsync();

    private async void DeleteEmptyFolders_Click(object sender, RoutedEventArgs e)
    {
        var selected = _vm.EmptyFolders
            .Where(f => f.IsSelected && SafetyGuard.IsPathSafeToDelete(f.Path))
            .ToList();
        if (selected.Count == 0) { WarnStatus("Select at least one empty folder to delete."); return; }

        try { ReportDeletions(await _vm.DeleteEmptyFoldersAsync(selected), "empty folders"); }
        catch (Exception ex) { ShowToast($"Empty folder delete error: {ex.Message}", isError: true); }
    }

    private async void ScanDisk_Click(object sender, RoutedEventArgs e) => await _vm.ScanDiskAsync();

    private async void DeleteLargeFiles_Click(object sender, RoutedEventArgs e)
    {
        var selected = _vm.LargeFiles.Where(f => f.IsSelected).ToList();
        if (selected.Count == 0) { WarnStatus("Select at least one large file to delete."); return; }
        var options = new DeleteOptions(
            DryRun: _vm.DryRunEnabled,
            SecureDelete: _vm.SecureDeleteEnabled,
            UseRecycleBin: !_vm.SecureDeleteEnabled);
        try
        {
            var batch = await RunBusyAsync($"Deleting {selected.Count} files...", () => new DeletionExecutor().Execute(
                selected.Select(f => new DeletionRequest(
                    f.Path,
                    ExpectedSizeBytes: f.SizeBytes,
                    Operation: "large-file-clean")),
                options));
            for (var i = 0; i < selected.Count && i < batch.Results.Count; i++)
            {
                if (batch.Results[i].IsConfirmed)
                    _vm.LargeFiles.Remove(selected[i]);
            }
            ReportDeletions(batch.Summary, "files");
        }
        catch (Exception ex) { ShowToast($"Large file delete error: {ex.Message}", isError: true); }
    }

    private async void ScanContextMenu_Click(object sender, RoutedEventArgs e) => await _vm.ScanContextMenuAsync();

    private async void RemoveContextMenu_Click(object sender, RoutedEventArgs e)
    {
        var selected = _vm.ContextMenuEntries.Where(c => c.IsSelected).ToList();
        if (selected.Count == 0) { WarnStatus("Select at least one context menu entry to remove."); return; }
        var preview = _vm.DryRunEnabled;
        IReadOnlyList<AdministrativeMutationResult> results;
        try
        {
            results = await RunBusyAsync(
                $"Removing {selected.Count} context menu entr{(selected.Count == 1 ? "y" : "ies")}...",
                () => ContextMenuCleaner.RemoveOrphanedEntriesDetailed(selected, dryRun: preview));
        }
        catch (Exception ex) { ShowToast($"Context menu removal error: {ex.Message}", isError: true); return; }
        if (preview)
        {
            var would = results.Count(result => result.Outcome == AdministrativeMutationOutcome.Preview);
            _vm.StatusText = $"Preview: would remove {would} of {selected.Count} context menu entr{(selected.Count == 1 ? "y" : "ies")}. Nothing was changed.";
            ShowToast(_vm.StatusText, isWarning: would < selected.Count);
            return;
        }
        var changedTargets = results
            .Where(result => result.Succeeded)
            .Select(result => result.Target)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in selected)
        {
            if (changedTargets.Contains($"HKCR\\{item.RegistryPath}"))
                _vm.ContextMenuEntries.Remove(item);
        }
        var removed = results.Count(result => result.Succeeded);
        var notChanged = results.Count(result => !result.Succeeded);
        _vm.StatusText = $"Removed {removed} context menu entr{(removed == 1 ? "y" : "ies")}" +
                         (notChanged > 0 ? $"; {notChanged} not changed" : "");
        ShowToast(_vm.StatusText, isError: removed == 0 && notChanged > 0, isWarning: notChanged > 0);
    }

    /// <summary>
    /// Runs one administrative change off the UI thread and toasts it.
    /// True only when something changed.
    /// </summary>
    private async Task<bool> ChangeAsync(
        string status, Func<AdministrativeMutationResult> change, string done, string wouldDo, string notDone)
    {
        try { return ReportChange(await RunBusyAsync(status, change), done, wouldDo, notDone); }
        catch (Exception ex)
        {
            ShowToast($"{notDone}: {ex.Message}", isError: true);
            return false;
        }
    }

    private async void ScanServices_Click(object sender, RoutedEventArgs e) => await _vm.ScanServicesAsync();

    private async void DisableService_Click(object sender, RoutedEventArgs e)
    {
        if (dgServices.SelectedItem is not ServiceEntry svc)
        { WarnStatus("Select a service first."); return; }
        var preview = _vm.DryRunEnabled;
        if (await ChangeAsync($"Disabling {svc.DisplayName}...",
                () => ServiceScanner.DisableServiceDetailed(svc, dryRun: preview),
                $"Disabled {svc.DisplayName}", $"disable {svc.DisplayName}", $"Failed to disable {svc.DisplayName}"))
            dgServices.Items.Refresh();
    }

    private void DeleteService_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.ExpertMode)
        {
            WarnStatus("Enable Expert mode in Settings / Privacy to delete services.");
            return;
        }

        if (dgServices.SelectedItem is not ServiceEntry svc)
        { WarnStatus("Select a service first."); return; }
        var result = ServiceScanner.DeleteServiceDetailed(svc, dryRun: _vm.DryRunEnabled);
        if (ReportChange(result, $"Deleted {svc.DisplayName}", $"delete the {svc.DisplayName} service", $"Service deletion was not completed for {svc.DisplayName}"))
            _vm.Services.Remove(svc);
    }

    private async void ScanTasks_Click(object sender, RoutedEventArgs e) => await _vm.ScanTasksAsync();

    private async void DeleteTask_Click(object sender, RoutedEventArgs e)
    {
        if (dgTasks.SelectedItem is not ScheduledTaskInfo task)
        { WarnStatus("Select a scheduled task first."); return; }
        var preview = _vm.DryRunEnabled;
        if (await ChangeAsync($"Deleting the {task.Name} task...",
                () => ScheduledTaskScanner.DeleteTaskDetailed(task, dryRun: preview),
                $"Deleted {task.Name}", $"delete the {task.Name} task", $"Task deletion was not completed for {task.Name}"))
            _vm.ScheduledTasks.Remove(task);
    }

    private async void CreateRestorePoint_Click(object sender, RoutedEventArgs e)
    {
        if (BlockedByPreview("create a restore point")) return;
        _vm.IsBusy = true; _vm.StatusText = "Creating system restore point...";
        try
        {
            var point = await Task.Run(() => RestorePointManager.CreateRestorePoint("DeepPurge Manual Checkpoint"));
            ShowToast(
                point.Summary,
                isError: !point.Covered,
                isWarning: point.Outcome == RestorePointOutcome.ReusedRecent);
            if (point.Covered)
            {
                var pts = await Task.Run(() => DeepPurge.Core.Safety.SystemRestoreManager.GetRestorePoints());
                _vm.RestorePoints.Clear();
                foreach (var p in pts) _vm.RestorePoints.Add(p);
            }
        }
        finally { _vm.IsBusy = false; }
    }

    private async void DeleteAutorun_Click(object sender, RoutedEventArgs e)
    {
        if (dgAutorun.SelectedItem is not AutorunEntry entry)
        { WarnStatus("Select an autorun entry first."); return; }
        var preview = _vm.DryRunEnabled;
        if (await ChangeAsync($"Deleting the {entry.Name} autorun...",
                () => AutorunScanner.DeleteAutorunDetailed(entry, dryRun: preview),
                $"Deleted {entry.Name}", $"delete the {entry.Name} autorun", $"Autorun deletion was not completed for {entry.Name}"))
            _vm.Autoruns.Remove(entry);
    }

    private async void RemoveWindowsApp_Click(object sender, RoutedEventArgs e)
    {
        if (dgWindowsApps.SelectedItem is not WindowsApp app)
        { WarnStatus("Select a Windows app first."); return; }
        if (app.IsNonRemovable)
        { ShowToast($"{app.DisplayName} is non-removable", isWarning: true); return; }

        _vm.IsBusy = true;
        try
        {
            var preview = _vm.DryRunEnabled;
            var ok = await WindowsAppManager.RemoveAppAsync(app, dryRun: preview);
            if (ok && preview)
            {
                _vm.StatusText = $"Preview: would remove {app.DisplayName} ({app.PackageFullName}). Nothing was changed.";
                ShowToast(_vm.StatusText);
            }
            else if (ok) { _vm.WindowsApps.Remove(app); ShowToast($"Removed {app.DisplayName}"); }
            else ShowToast(preview
                    ? $"{app.DisplayName} couldn't be removed: its package name isn't one DeepPurge will pass to Remove-AppxPackage."
                    : $"Failed to remove {app.DisplayName}",
                isError: !preview, isWarning: preview);
        }
        finally { _vm.IsBusy = false; }
    }

    private async void RemoveBrowserExt_Click(object sender, RoutedEventArgs e)
    {
        if (dgBrowserExt.SelectedItem is not BrowserExtension ext)
        { WarnStatus("Select a browser extension first."); return; }
        if (!ext.IsRemovable)
        {
            ShowToast(
                string.IsNullOrWhiteSpace(ext.RemovalReason)
                    ? "This extension is protected or no longer has an exact package."
                    : ext.RemovalReason,
                isWarning: true);
            return;
        }

        var preview = _vm.DryRunEnabled;
        bool ok;
        string reason;
        try
        {
            (ok, reason) = await RunBusyAsync($"Removing {ext.Name}...", () =>
            {
                var removed = BrowserExtensionScanner.TryRemoveExtension(ext, out var why, dryRun: preview);
                return (removed, why);
            });
        }
        catch (Exception ex) { ShowToast($"Failed to remove {ext.Name}: {ex.Message}", isError: true); return; }
        if (ok && preview) { _vm.StatusText = reason; ShowToast(reason); }
        else if (ok)
        {
            _vm.BrowserExtensions.Remove(ext);
            _vm.StatusText = $"Removed {ext.Name}. Restart {ext.Browser}." +
                (ext.ProfileSyncs ? " " + ext.SyncNote : "");
            ShowToast(_vm.StatusText, isWarning: ext.ProfileSyncs);
        }
        else { _vm.StatusText = reason; ShowToast(reason, isError: true); }
    }

    // =============================================================
    //  CONTEXT MENU — CHECK ALL / UNCHECK ALL / INVERT
    // =============================================================

    private void ToggleAllItems(DataGrid? grid, bool value)
    {
        if (grid?.ItemsSource is not System.Collections.IEnumerable items) return;
        foreach (var item in items)
        {
            var prop = item.GetType().GetProperty("IsSelected");
            if (prop != null && prop.CanWrite) prop.SetValue(item, value);
        }
        grid.Items.Refresh();
        _vm.UpdateSelectedCount();
    }

    private void Ctx_CheckAll_Click(object sender, RoutedEventArgs e)
    { ToggleAllItems(FindParentGrid(sender), true); ShowToast("All items checked"); }

    private void Ctx_UncheckAll_Click(object sender, RoutedEventArgs e)
    { ToggleAllItems(FindParentGrid(sender), false); ShowToast("All items unchecked"); }

    private void Ctx_InvertSelection_Click(object sender, RoutedEventArgs e)
    {
        var grid = FindParentGrid(sender);
        if (grid?.ItemsSource is not System.Collections.IEnumerable items) return;
        foreach (var item in items)
        {
            var prop = item.GetType().GetProperty("IsSelected");
            if (prop != null && prop.CanWrite)
                prop.SetValue(item, !(bool)(prop.GetValue(item) ?? false));
        }
        grid.Items.Refresh();
        _vm.UpdateSelectedCount();
    }

    // =============================================================
    //  CONTEXT MENU — FAST ACTIONS
    // =============================================================

    private void Ctx_OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (dgPrograms.SelectedItem is InstalledProgram p && !string.IsNullOrEmpty(p.InstallLocation))
            TryStart("explorer.exe", p.InstallLocation);
        else WarnStatus("No install location is available for this program.");
    }

    private void Ctx_OpenRegistry_Click(object sender, RoutedEventArgs e)
    {
        if (dgPrograms.SelectedItem is not InstalledProgram p || string.IsNullOrEmpty(p.RegistryPath)) return;

        try
        {
            var fullPath = p.RegistryPath
                .Replace("HKLM\\", "HKEY_LOCAL_MACHINE\\", StringComparison.OrdinalIgnoreCase)
                .Replace("HKCU\\", DeepPurge.Core.App.UserContext.Current.IsProcessUser
                    ? "HKEY_CURRENT_USER\\"
                    : $"HKEY_USERS\\{DeepPurge.Core.App.UserContext.Current.Sid}\\", StringComparison.OrdinalIgnoreCase)
                .Replace("HKCR\\", "HKEY_CLASSES_ROOT\\", StringComparison.OrdinalIgnoreCase)
                .Replace("HKU\\",  "HKEY_USERS\\",        StringComparison.OrdinalIgnoreCase);

            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Applets\Regedit", writable: true);
            key?.SetValue("LastKey", fullPath);
            TryStart("regedit.exe");
        }
        catch { WarnStatus("Could not open Registry Editor."); }
    }

    private void Ctx_CopyName_Click(object sender, RoutedEventArgs e)
    {
        var grid = FindParentGrid(sender);
        if (grid?.SelectedItem == null) return;
        var item = grid.SelectedItem;
        string? text = null;
        foreach (var propName in new[] { "DisplayName", "Name", "Description" })
        {
            var prop = item.GetType().GetProperty(propName);
            if (prop != null) { text = prop.GetValue(item)?.ToString(); if (!string.IsNullOrEmpty(text)) break; }
        }
        if (!string.IsNullOrEmpty(text)) { Clipboard.SetText(text); ShowToast($"Copied: {text}"); }
    }

    private void Ctx_CopyCommand_Click(object sender, RoutedEventArgs e)
    {
        if (dgAutorun.SelectedItem is AutorunEntry entry && !string.IsNullOrEmpty(entry.Command))
        { Clipboard.SetText(entry.Command); ShowToast("Command copied"); }
    }

    private const string HideMicrosoftLabel = "Hide Microsoft-signed";
    private const string ShowMicrosoftLabel = "Show Microsoft-signed";

    private void ToggleMicrosoftAutoruns_Click(object sender, RoutedEventArgs e)
    {
        _vm.HideMicrosoftAutoruns = !_vm.HideMicrosoftAutoruns;
        if (sender is Button button)
        {
            var label = _vm.HideMicrosoftAutoruns ? ShowMicrosoftLabel : HideMicrosoftLabel;
            button.Content = label;
            AutomationProperties.SetName(button, label);
        }
        _vm.StatusText = _vm.HideMicrosoftAutoruns
            ? "Hiding startup entries with a valid Microsoft signature."
            : "Showing every startup entry.";
    }

    private void Ctx_GoToAutorunOwner_Click(object sender, RoutedEventArgs e)
        => GoToOwner((dgAutorun.SelectedItem as AutorunEntry)?.Owner);

    private void Ctx_GoToServiceOwner_Click(object sender, RoutedEventArgs e)
        => GoToOwner((dgServices.SelectedItem as ServiceEntry)?.Owner);

    /// <summary>Opens Programs with the owner selected, ready for Uninstall.</summary>
    private void GoToOwner(Core.Uninstall.ProgramOwner? owner)
    {
        if (owner == null) { WarnStatus("No installed program owns this entry."); return; }
        var program = _vm.FindOwnerInPrograms(owner);
        if (program == null) { WarnStatus($"{owner.DisplayName} isn't in the Programs list."); return; }
        navPrograms.IsChecked = true;
        dgPrograms.SelectedItem = program;
        dgPrograms.ScrollIntoView(program);
        _vm.StatusText = $"{program.DisplayName} owns this entry. Click Uninstall to remove it.";
    }

    private void Ctx_OpenAutorunPath_Click(object sender, RoutedEventArgs e)
    {
        if (dgAutorun.SelectedItem is not AutorunEntry entry || string.IsNullOrEmpty(entry.Command)) return;
        var path = entry.Command.Trim('"').Split(' ')[0];
        if (File.Exists(path)) TryStart("explorer.exe", $"/select,\"{path}\"");
    }

    private void Ctx_ToggleAutorun_Click(object sender, RoutedEventArgs e)
    {
        if (dgAutorun.SelectedItem is not AutorunEntry entry) return;
        var wouldDo = $"{(entry.IsEnabled ? "disable" : "enable")} {entry.Name}";
        var result = AutorunScanner.ToggleAutorunDetailed(entry, dryRun: _vm.DryRunEnabled);
        if (ReportChange(result, $"{(entry.IsEnabled ? "Enabled" : "Disabled")} {entry.Name}", wouldDo, $"Autorun toggle was not completed for {entry.Name}"))
            dgAutorun.Items.Refresh();
    }

    private void Ctx_ExcludePath_Click(object sender, RoutedEventArgs e)
    {
        var grid = FindParentGrid(sender);
        if (grid?.SelectedItem == null) { WarnStatus("Select an item before excluding its path."); return; }
        var item = grid.SelectedItem;
        string? path = null;
        foreach (var propName in new[] { "Path", "DisplayPath", "Directory" })
        {
            var prop = item.GetType().GetProperty(propName);
            if (prop != null) { path = prop.GetValue(item)?.ToString(); if (!string.IsNullOrEmpty(path)) break; }
        }
        if (string.IsNullOrEmpty(path)) { WarnStatus("No path is available for exclusion."); return; }
        var settings = DeepPurge.Core.App.AppSettings.Current;
        if (!settings.ExcludedPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            settings.ExcludedPaths.Add(path);
            settings.Save();
            ShowToast($"Excluded: {path}");
        }
        else ShowToast($"Already excluded: {path}");
    }

    private void Ctx_OpenFolderPath_Click(object sender, RoutedEventArgs e)
    {
        if (dgEmptyFolders.SelectedItem is not EmptyFolderInfo folder) return;
        var parent = Path.GetDirectoryName(folder.Path);
        if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
            TryStart("explorer.exe", parent);
    }

    private void Ctx_OpenExtFolder_Click(object sender, RoutedEventArgs e)
    {
        if (dgBrowserExt.SelectedItem is BrowserExtension ext && !string.IsNullOrEmpty(ext.Path))
            TryStart("explorer.exe", ext.Path);
    }

    private void Ctx_OpenServicesMsc_Click(object sender, RoutedEventArgs e) => TryStart("services.msc");
    private void Ctx_OpenTaskScheduler_Click(object sender, RoutedEventArgs e) => TryStart("taskschd.msc");

    // =============================================================
    //  MASTER CHECKBOX
    // =============================================================

    private void MasterCheckbox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb) return;
        ToggleAllItems(FindParentGrid(sender), cb.IsChecked == true);
    }

    // =============================================================
    //  EXPORT
    // =============================================================

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export installed programs",
            Filter = "HTML Report (*.html)|*.html|CSV (*.csv)|*.csv|JSON (*.json)|*.json|CycloneDX 1.6 inventory (*.cdx.json)|*.cdx.json",
            FileName = $"DeepPurge_Export_{DateTime.Now:yyyyMMdd}",
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var programs = _vm.Programs.ToList();
            var format = dlg.FilterIndex == 4
                ? ProgramExportFormat.CycloneDx
                : ProgramExporter.FormatFromPath(dlg.FileName);
            ProgramExporter.Export(programs, dlg.FileName, format);
            ShowToast($"Exported {programs.Count} programs");
            TryStart("explorer.exe", $"/select,\"{dlg.FileName}\"");
        }
        catch (Exception ex) { ShowToast($"Export failed: {ex.Message}", isError: true); }
    }

    private void SaveLeftoverReport_Click(object sender, RoutedEventArgs e)
    {
        var report = _vm.LastLeftoverReport;
        if (report is null) { WarnStatus("Scan for leftovers first."); return; }

        var safeName = string.Concat(report.Program.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save Leftover Report",
            Filter = "CSV (*.csv)|*.csv|JSON (*.json)|*.json",
            FileName = $"DeepPurge_Leftovers_{(safeName.Length > 0 ? safeName : "program")}_{DateTime.Now:yyyyMMdd-HHmm}",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            LeftoverReport.Save(report, dlg.FileName);
            var failed = report.Leftovers.Count(r => r.Outcome == "Failed");
            ShowToast(failed > 0
                ? $"Saved the report for {report.Leftovers.Count} leftovers ({failed} failed)"
                : $"Saved the report for {report.Leftovers.Count} leftovers");
            TryStart("explorer.exe", $"/select,\"{dlg.FileName}\"");
        }
        catch (Exception ex) { ShowToast($"Saving the report failed: {ex.Message}", isError: true); }
    }

    // =============================================================
    //  HELPERS
    // =============================================================

    private DataGrid? FindParentGrid(object sender)
    {
        if (sender is MenuItem mi && mi.Parent is ContextMenu cm && cm.PlacementTarget is DataGrid dg) return dg;
        if (sender is DependencyObject dep)
        {
            DependencyObject? parent = dep;
            while (parent != null)
            {
                parent = VisualTreeHelper.GetParent(parent);
                if (parent is DataGrid g) return g;
            }
        }
        return _currentPanel switch
        {
            "Programs"     => dgPrograms,
            "Junk"         => dgJunk,
            "Evidence"     => dgEvidence,
            "EmptyFolders" => dgEmptyFolders,
            "ContextMenu"  => dgContextMenu,
            "Services"     => dgServices,
            "Tasks"        => dgTasks,
            "Restore"      => dgRestore,
            _ => null,
        };
    }

    private InstalledProgram? GetSelectedProgram() =>
        dgPrograms.SelectedItem as InstalledProgram ?? _vm.FilteredPrograms.FirstOrDefault(p => p.IsSelected);

    private DeepPurge.Core.Models.ScanMode GetScanMode()
    {
        if (rbSafe?.IsChecked == true)     return DeepPurge.Core.Models.ScanMode.Safe;
        if (rbAdvanced?.IsChecked == true) return DeepPurge.Core.Models.ScanMode.Advanced;
        return DeepPurge.Core.Models.ScanMode.Moderate;
    }

    private async void PreviewTeardown_Click(object sender, RoutedEventArgs e) => await RunTeardownAsync(dryRun: true);

    private async void RunTeardown_Click(object sender, RoutedEventArgs e) => await RunTeardownAsync(dryRun: false);

    /// <summary>
    /// Removes (or previews removing) DeepPurge's scheduled jobs, Explorer
    /// entry and ProgramData stores. Undo backups always stay here; the CLI's
    /// --include-rollback is the one way to remove them.
    /// </summary>
    private async Task RunTeardownAsync(bool dryRun)
    {
        try
        {
            var steps = await Task.Run(() => SelfTeardown.Production.Run(dryRun, includeRollback: false));
            foreach (var step in steps)
                DeepPurge.Core.Diagnostics.Log.Info($"Teardown{(dryRun ? " preview" : "")}: {step.Outcome} {step.Item}: {step.Detail}");

            txtTeardownStatus.Text = steps.Count == 0
                ? "Nothing to remove. DeepPurge has nothing on this PC outside its own folder."
                : string.Join(Environment.NewLine, steps.Select(step => step.Outcome switch
                {
                    TeardownOutcome.WouldRemove => $"Would remove {step.Item}.",
                    TeardownOutcome.Removed => $"Removed {step.Item}.",
                    TeardownOutcome.Kept => $"Kept {step.Item}: {step.Detail}",
                    _ => $"Couldn't remove {step.Item}: {step.Detail}",
                }));

            var failed = steps.Count(step => step.Outcome == TeardownOutcome.Failed);
            if (failed > 0)
                ShowToast($"{DeepPurge.Core.Diagnostics.Plural.Of(failed, "item")} couldn't be removed. Details are in the card and the log.", isError: true);
            else if (dryRun)
                ShowToast(steps.Count == 0 ? "Nothing to remove" : $"Preview: {DeepPurge.Core.Diagnostics.Plural.Of(steps.Count(s => s.Outcome == TeardownOutcome.WouldRemove), "item")} would be removed");
            else
                ShowToast(steps.Count == 0 ? "Nothing to remove" : $"Removed {DeepPurge.Core.Diagnostics.Plural.Of(steps.Count(s => s.Outcome == TeardownOutcome.Removed), "item")}");
        }
        catch (Exception ex)
        {
            DeepPurge.Core.Diagnostics.Log.Error("Teardown failed", ex);
            ShowToast($"Removal failed: {ex.Message}", isError: true);
        }
    }

    private void OpenLicenseNotices_Click(object sender, RoutedEventArgs e)
    {
        // The release zip puts the notices beside the exes; a development
        // build has none, so it gets the repo copy.
        var local = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt");
        TryStart("explorer.exe", File.Exists(local)
            ? $"\"{local}\""
            : "\"https://github.com/SysAdminDoc/DeepPurge/blob/main/THIRD-PARTY-NOTICES.txt\"");
    }

    private static void TryStart(string fileName, string? args = null)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = WindowsExecutableResolver.ResolveShellTarget(fileName),
                Arguments = args ?? "",
                UseShellExecute = true,
            };
            Process.Start(psi);
        }
        catch { /* best-effort — don't crash the UI on failed Process.Start */ }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _vm.SearchFilter = txtSearch.Text;
        if (txtSearchHint != null)
            txtSearchHint.Visibility = string.IsNullOrEmpty(txtSearch.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await _vm.RefreshAsync();

    private void Programs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (dgPrograms.SelectedItem is InstalledProgram p)
            _vm.StatusText = $"{p.DisplayName}  |  {p.CapabilityDisplay}  |  {p.ActionTrustDisplay}  |  {p.InstallLocation}";
    }

    private void Programs_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (dgPrograms.SelectedItem is InstalledProgram p && !string.IsNullOrEmpty(p.InstallLocation))
            TryStart("explorer.exe", p.InstallLocation);
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Select the program's install folder" };
        if (dlg.ShowDialog() == true) txtForcedPath.Text = dlg.FolderName;
    }

    private void BrowseInstaller_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select the installer executable",
            Filter = "Executables (*.exe;*.msi)|*.exe;*.msi|All files (*.*)|*.*",
        };
        if (dlg.ShowDialog() == true) txtMonitorInstaller.Text = dlg.FileName;
    }

    private async void StartInstallTrace_Click(object sender, RoutedEventArgs e)
    {
        var name = txtMonitorName.Text.Trim();
        var installer = txtMonitorInstaller.Text.Trim();
        var args = txtMonitorArgs.Text.Trim();
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(installer))
        {
            WarnStatus("Enter a program name and installer path first.");
            return;
        }
        _vm.StatusText = "Tracing installer — do not close DeepPurge...";
        var delta = await _vm.TraceInstallerAsync(name, installer, string.IsNullOrEmpty(args) ? null : args);
        if (delta != null)
        {
            DeepPurge.Core.Diagnostics.ActivityLog.Record("snapshot", $"{name}: +{delta.AddedFiles.Count} files, +{delta.AddedRegistryKeys.Count} keys", delta.TotalAddedBytes, delta.AddedFiles.Count);
            ShowToast($"Trace captured for {name}");
        }
    }

    private async void ReplayInstallTrace_Click(object sender, RoutedEventArgs e)
    {
        var name = txtMonitorName.Text.Trim();
        if (string.IsNullOrEmpty(name))
        {
            WarnStatus("Enter the program name you traced first.");
            return;
        }

        var (found, blocked, removed, skipped, freed, previewed) = await _vm.ForcedUninstallByManifestAsync(name);
        _vm.StatusText = previewed && !_vm.DryRunEnabled
            ? $"{name}: replay preview ready. Choose Replay uninstall again to remove {DeepPurge.Core.Diagnostics.Plural.Of(removed, "file")}."
            : _vm.SnapshotStatus;
        if (!found || blocked)
        {
            ShowToast(_vm.SnapshotStatus, isWarning: true);
            return;
        }

        DeepPurge.Core.Diagnostics.ActivityLog.Record(
            "replay-uninstall", $"{name}: {removed} removed, {skipped} skipped", freed, removed, dryRun: previewed);
        ShowToast(_vm.StatusText, isWarning: skipped > 0);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exitRequested && !IsCaptureSession)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        _vm.CancelOperation();
        _trayIcon?.Dispose();
        base.OnClosing(e);
    }

    // =============================================================
    //  v0.8 — bulk / hunter / winget / backups
    // =============================================================

    private async void BulkUninstall_Click(object sender, RoutedEventArgs e)
    {
        var (selected, hiddenTicked) = Core.Uninstall.BulkUninstallSelection.Split(
            _vm.Programs,
            _vm.FilteredPrograms);
        if (selected.Count == 0)
        {
            ShowToast(
                hiddenTicked > 0
                    ? "The ticked programs are hidden by the search. Clear it or tick programs you can see."
                    : "Tick the checkbox next to programs to uninstall in bulk",
                isWarning: true);
            return;
        }

        _vm.StatusText = $"Bulk uninstalling {DeepPurge.Core.Diagnostics.Plural.Of(selected.Count, "program")} silently (restore point created at start)." +
            Core.Uninstall.BulkUninstallSelection.HiddenNote(hiddenTicked);

        try
        {
            var results = await _vm.UninstallSelectedAsync(GetScanMode());
            if (results == null) return;
            if (results.Any(r => r.IsPreview) || _vm.DryRunEnabled)
            {
                ShowToast(_vm.StatusText);
                return;
            }
            var ok = results.Count(r => r.Success);
            ShowToast(
                ok == results.Count
                    ? $"Uninstalled all {ok} programs"
                    : $"Uninstalled {ok}/{results.Count} programs (see status bar for details)",
                isWarning: ok != results.Count);
        }
        catch (Exception ex) { ShowToast($"Bulk uninstall error: {ex.Message}", isError: true); }
    }

    private async void RegistryHunt_Click(object sender, RoutedEventArgs e)
    {
        try { await _vm.HuntRegistryAsync(txtHunter.Text.Trim()); }
        catch (Exception ex) { ShowToast($"Hunt error: {ex.Message}", isError: true); }
    }

    private async void HunterInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            try { await _vm.HuntRegistryAsync(txtHunter.Text.Trim()); }
            catch (Exception ex) { ShowToast($"Hunt error: {ex.Message}", isError: true); }
        }
    }

    private void OpenBackupFolder_Click(object sender, RoutedEventArgs e) => _vm.OpenBackupFolder();

    private void RefreshDeletionManifests_Click(object sender, RoutedEventArgs e)
        => _vm.LoadDeletionManifestsCommand.Execute(null);

    private void DryRunDeletionManifest_Click(object sender, RoutedEventArgs e)
        => _vm.DryRunRestoreDeletionManifestCommand.Execute(null);

    private void RestoreDeletionManifest_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedDeletionManifest == null) { WarnStatus("Select a deletion manifest first."); return; }
        _vm.StatusText = $"Restoring registry backups from {_vm.SelectedDeletionManifest.Date:yyyy-MM-dd} and recycled files...";
        _vm.RestoreSelectedDeletionManifestCommand.Execute(null);
    }

    private void RestoreDeletionOperation_Click(object sender, RoutedEventArgs e)
        => _vm.RestoreSelectedDeletionOperationCommand.Execute(null);

    private void OpenDeletionManifestFolder_Click(object sender, RoutedEventArgs e)
        => _vm.OpenDeletionManifestFolderCommand.Execute(null);

    private void OpenDeletionBackupFolder_Click(object sender, RoutedEventArgs e)
        => _vm.OpenDeletionBackupFolderCommand.Execute(null);

    private void OrphanScan_Click(object sender, RoutedEventArgs e)
        => _vm.ScanOrphansCommand.Execute(null);

    private void DeleteOrphanedFirewallRules_Click(object sender, RoutedEventArgs e)
        => _vm.DeleteOrphanedFirewallRulesCommand.Execute(null);

    private void RemoveOrphanedPathEntries_Click(object sender, RoutedEventArgs e)
        => _vm.RemoveOrphanedPathEntriesCommand.Execute(null);

    /// <summary>
    /// Context-menu action: push the program's upgrade through winget.
    /// Only meaningful when <see cref="InstalledProgram.UpgradeAvailable"/> is populated
    /// by <c>PackageManagerScanner</c>; otherwise we offer to run a search anyway.
    /// </summary>
    private async void Ctx_WingetUpgrade_Click(object sender, RoutedEventArgs e)
    {
        if (dgPrograms.SelectedItem is not InstalledProgram p) return;

        if (string.IsNullOrEmpty(p.PackageId))
        {
            ShowToast($"{p.DisplayName} isn't tracked by winget", isWarning: true);
            return;
        }

        try
        {
            var command = PackageManagerCommandBuilder.CreateWingetUpgradeCommand(p.PackageId);
            ShowToast($"Running winget as the desktop user for {p.DisplayName}");
            var result = await ExternalProcessRunner.RunAsync(command);
            if (result.Success)
                ShowToast($"winget upgrade completed for {p.DisplayName}");
            else
                ShowToast(
                    $"winget upgrade failed: {result.StartError ?? result.Status.ToString()}",
                    isError: true);
        }
        catch (ArgumentException)
        {
            DeepPurge.Core.Diagnostics.Log.Warn($"Blocked unsafe winget package id: {p.PackageId}");
            ShowToast($"Unsafe winget package id blocked: {p.PackageId}", isWarning: true);
        }
        catch (Exception ex) { ShowToast($"winget launch failed: {ex.Message}", isError: true); }
    }
}
