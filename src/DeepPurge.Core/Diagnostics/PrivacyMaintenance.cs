using System.Text.Json;
using System.Text.RegularExpressions;
using DeepPurge.Core.App;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.Diagnostics;

public sealed record PrivacyMaintenanceResult(
    int LogFilesDeleted,
    int ActivityEntriesDeleted,
    int DeletionManifestsDeleted,
    int FilesScrubbed,
    long BytesDeleted,
    bool DryRun,
    List<string> Details,
    int DiagnosticsFilesDeleted = 0)
{
    public int FilesDeleted => LogFilesDeleted + DeletionManifestsDeleted + DiagnosticsFilesDeleted;
}

/// <summary>
/// Who and where to scrub: the folders that get a placeholder, plus the
/// account and machine names that get one wherever they appear.
/// </summary>
internal sealed record RedactionIdentity(
    IReadOnlyList<(string Path, string Token)> Roots,
    IReadOnlyList<string> UserNames,
    string MachineName)
{
    /// <summary>
    /// The real desktop user's folders first (DeepPurge often runs elevated
    /// under another account), then the running account's, then DeepPurge's
    /// own data folder.
    /// </summary>
    public static RedactionIdentity Current()
    {
        var realProfile = UserIdentity.RealProfilePath;
        var roots = new List<(string, string)>
        {
            (DataPaths.Root, "%DEEPPURGE_DATA%"),
            (UserIdentity.RealLocalAppData, "%LOCALAPPDATA%"),
            (UserContext.Current.RoamingAppData, "%APPDATA%"),
            (UserContext.Current.Temp, "%TEMP%"),
            (realProfile, "%USERPROFILE%"),
            (Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "%LOCALAPPDATA%"),
            (Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "%APPDATA%"),
            (Path.GetTempPath().TrimEnd('\\'), "%TEMP%"),
            (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "%USERPROFILE%"),
        };
        var names = new List<string> { Environment.UserName };
        if (!string.IsNullOrEmpty(realProfile)) names.Add(Path.GetFileName(realProfile.TrimEnd('\\')));
        return new RedactionIdentity(roots, names, Environment.MachineName);
    }
}

public static class PrivacyRedactor
{
    // Stops at whitespace: anything past a space is redacted by the profile
    // rule or the roots before this runs. Either slash counts, so C:/Users/...
    // and file:///C:/Users/... go too.
    private static readonly Regex DrivePathRegex = new(
        @"(?i)\b[A-Z]:[\\/](?:[^\s""'<>|]+)?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // A profile folder name may hold spaces ("C:\Users\First Last\..."), so
    // the segment after Users runs to the next slash, quote or line end,
    // and the rest of the path goes with it.
    private static readonly Regex ProfileFolderRegex = new(
        @"(?i)\b[A-Z]:[\\/]Users[\\/][^\\/""'<>|\r\n]+(?:[\\/][^\s""'<>|]*)*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Domain and local account SIDs (S-1-5-21-...) and Entra ID ones (S-1-12-1-...).
    private static readonly Regex AccountSidRegex = new(
        @"(?i)\bS-1-(?:5-21|12-1)(?:-\d+)+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string RedactPaths(string value) => RedactPaths(value, RedactionIdentity.Current());

    internal static string RedactPaths(string value, RedactionIdentity identity)
    {
        if (string.IsNullOrWhiteSpace(value)) return value;

        var result = value;
        foreach (var (path, token) in identity.Roots
                     .Where(r => !string.IsNullOrWhiteSpace(r.Path) && r.Path.TrimEnd('\\').Length > 3)
                     .OrderByDescending(r => r.Path.TrimEnd('\\').Length))
        {
            var root = path.TrimEnd('\\');
            result = result.Replace(root, token, StringComparison.OrdinalIgnoreCase);
            result = result.Replace(root.Replace('\\', '/'), token, StringComparison.OrdinalIgnoreCase);
        }

        result = ProfileFolderRegex.Replace(result, "<local-path>");
        result = AccountSidRegex.Replace(result, "<sid>");
        result = ReplaceWord(result, identity.MachineName, "<machine>");
        foreach (var name in identity.UserNames.Distinct(StringComparer.OrdinalIgnoreCase))
            result = ReplaceWord(result, name, "<user>");

        return DrivePathRegex.Replace(result, "<local-path>");
    }

    /// <summary>
    /// Replaces a name where it stands as its own word. Names shorter than
    /// three characters are left alone; they'd match inside ordinary text.
    /// </summary>
    private static string ReplaceWord(string text, string? word, string token)
    {
        if (string.IsNullOrWhiteSpace(word) || word.Trim().Length < 3) return text;
        return Regex.Replace(text, $@"(?<![\w-]){Regex.Escape(word.Trim())}(?![\w-])", token,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}

public static class PrivacyMaintenance
{
    /// <summary>
    /// The unattended pass run at GUI start and after a scheduled clean.
    /// Skipped when the settings file couldn't be read, since the defaults
    /// standing in for it may keep less than the user asked to keep. Never
    /// throws; a failure is logged and the caller carries on.
    /// </summary>
    public static PrivacyMaintenanceResult? ApplyAutomatic(string trigger)
    {
        if (AppSettings.IsUnreadable)
        {
            Log.Warn($"Automatic retention skipped ({trigger}): the settings file couldn't be read.");
            return null;
        }

        try
        {
            var result = Apply(AppSettings.Current);
            if (result.FilesDeleted > 0 || result.ActivityEntriesDeleted > 0)
                Log.Info($"Automatic retention ({trigger}): removed {Plural.Of(result.FilesDeleted, "file")} and " +
                         $"{result.ActivityEntriesDeleted} activity entr{(result.ActivityEntriesDeleted == 1 ? "y" : "ies")}.");
            return result;
        }
        catch (Exception ex)
        {
            Log.Warn($"Automatic retention failed ({trigger}): {ex.Message}");
            return null;
        }
    }

    public static PrivacyMaintenanceResult Apply(
        AppSettings settings,
        bool dryRun = false,
        string? logsDirectory = null,
        DateTime? nowUtc = null)
    {
        var details = new List<string>();
        var dir = logsDirectory ?? DataPaths.Logs;
        var now = nowUtc ?? DateTime.UtcNow;
        long bytesDeleted = 0;
        int logFilesDeleted = 0;
        int activityEntriesDeleted = 0;
        int deletionManifestsDeleted = 0;
        int diagnosticsFilesDeleted = 0;
        int filesScrubbed = 0;

        Directory.CreateDirectory(dir);

        PruneLogFiles(settings.RetentionDaysLogs, dir, now, dryRun, details, ref logFilesDeleted, ref bytesDeleted);
        PruneActivityEntries(settings.RetentionDaysActivity, dir, now, dryRun, details, ref activityEntriesDeleted);
        PruneDatedFiles(settings.RetentionDaysDeletionManifests, dir, "deletions-", "deletion manifest", now, dryRun, details, ref deletionManifestsDeleted, ref bytesDeleted);
        // Scan diagnostics are log data, so they follow the log retention.
        PruneDatedFiles(settings.RetentionDaysLogs, dir, "scan-diagnostics-", "scan diagnostics file", now, dryRun, details, ref diagnosticsFilesDeleted, ref bytesDeleted);

        if (settings.ScrubSensitivePathsInReports)
        {
            filesScrubbed += ScrubTextFiles(Directory.EnumerateFiles(dir, "deeppurge.log*"), dryRun, details);
            filesScrubbed += ScrubActivityLog(Path.Combine(dir, "activity.jsonl"), dryRun, details);
        }

        return new PrivacyMaintenanceResult(
            logFilesDeleted,
            activityEntriesDeleted,
            deletionManifestsDeleted,
            filesScrubbed,
            bytesDeleted,
            dryRun,
            details,
            diagnosticsFilesDeleted);
    }

    private static void PruneLogFiles(
        int retentionDays,
        string dir,
        DateTime now,
        bool dryRun,
        List<string> details,
        ref int deleted,
        ref long bytesDeleted)
    {
        if (retentionDays <= 0) return;
        var cutoff = now.AddDays(-retentionDays);
        foreach (var file in Directory.EnumerateFiles(dir, "deeppurge.log*"))
        {
            var info = new FileInfo(file);
            if (info.LastWriteTimeUtc >= cutoff) continue;
            deleted++;
            bytesDeleted += info.Length;
            details.Add($"{(dryRun ? "Would delete" : "Deleted")} log file: {info.Name}");
            if (!dryRun) TryDelete(file);
        }
    }

    private static void PruneActivityEntries(
        int retentionDays,
        string dir,
        DateTime now,
        bool dryRun,
        List<string> details,
        ref int removed)
    {
        if (retentionDays <= 0) return;
        var path = Path.Combine(dir, "activity.jsonl");
        if (!File.Exists(path)) return;

        var cutoff = now.AddDays(-retentionDays);
        var keep = new List<string>();
        foreach (var line in File.ReadAllLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var entry = JsonSerializer.Deserialize<ActivityEntry>(line);
                if (entry != null && entry.TimestampUtc < cutoff)
                {
                    removed++;
                    continue;
                }
            }
            catch
            {
                // Keep malformed lines; diagnostics should preserve evidence
                // unless a valid timestamp proves the entry expired.
            }
            keep.Add(line);
        }

        if (removed > 0)
        {
            details.Add($"{(dryRun ? "Would remove" : "Removed")} {removed} expired activity entr{(removed == 1 ? "y" : "ies")}");
            if (!dryRun) File.WriteAllLines(path, keep, System.Text.Encoding.UTF8);
        }
    }

    /// <summary>
    /// Deletes <c>{prefix}yyyy-MM-dd.jsonl</c> files dated before the
    /// retention window. The date comes from the name, parsed exactly, so a
    /// file whose name doesn't carry one is kept.
    /// </summary>
    private static void PruneDatedFiles(
        int retentionDays,
        string dir,
        string prefix,
        string label,
        DateTime now,
        bool dryRun,
        List<string> details,
        ref int deleted,
        ref long bytesDeleted)
    {
        if (retentionDays <= 0) return;
        var cutoff = now.AddDays(-retentionDays).Date;

        foreach (var file in Directory.EnumerateFiles(dir, prefix + "*.jsonl"))
        {
            var name = Path.GetFileNameWithoutExtension(file)[prefix.Length..];
            if (!DateTime.TryParseExact(name, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var date)) continue;
            if (date.Date >= cutoff) continue;

            var info = new FileInfo(file);
            deleted++;
            bytesDeleted += info.Length;
            details.Add($"{(dryRun ? "Would delete" : "Deleted")} {label}: {info.Name}");
            if (!dryRun) TryDelete(file);
        }
    }

    private static int ScrubTextFiles(IEnumerable<string> files, bool dryRun, List<string> details)
    {
        int scrubbed = 0;
        foreach (var file in files)
        {
            if (!File.Exists(file)) continue;
            var original = File.ReadAllText(file);
            var redacted = PrivacyRedactor.RedactPaths(original);
            if (redacted == original) continue;
            scrubbed++;
            details.Add($"{(dryRun ? "Would scrub" : "Scrubbed")} path details in {Path.GetFileName(file)}");
            if (!dryRun) File.WriteAllText(file, redacted, System.Text.Encoding.UTF8);
        }
        return scrubbed;
    }

    private static int ScrubActivityLog(string path, bool dryRun, List<string> details)
    {
        if (!File.Exists(path)) return 0;

        var changed = false;
        var output = new List<string>();
        foreach (var line in File.ReadAllLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var entry = JsonSerializer.Deserialize<ActivityEntry>(line);
                if (entry == null) continue;
                var redacted = PrivacyRedactor.RedactPaths(entry.Summary);
                if (redacted != entry.Summary) changed = true;
                output.Add(JsonSerializer.Serialize(entry with { Summary = redacted }));
            }
            catch
            {
                var redacted = PrivacyRedactor.RedactPaths(line);
                if (redacted != line) changed = true;
                output.Add(redacted);
            }
        }

        if (!changed) return 0;

        details.Add($"{(dryRun ? "Would scrub" : "Scrubbed")} path details in activity.jsonl");
        if (!dryRun) File.WriteAllLines(path, output, System.Text.Encoding.UTF8);
        return 1;
    }

    private static void TryDelete(string file)
    {
        try
        {
            if (!HandleBoundFileOperations.DeleteFileWithinScope(
                    file,
                    Path.GetDirectoryName(file)!,
                    out var reason))
                Log.Warn($"Privacy retention delete failed for '{file}': {reason}");
        }
        catch (Exception ex) { Log.Warn($"Privacy retention delete failed for '{file}': {ex.Message}"); }
    }
}
