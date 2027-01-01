using System.Security.Principal;
using System.Text.RegularExpressions;
using DeepPurge.Core.Diagnostics;
using Microsoft.Win32;

namespace DeepPurge.Core.App;

/// <summary>
/// The person at the desktop, whose folders and HKCU the per-user scanners
/// work on. Under Administrator Protection or over-the-shoulder elevation the
/// process runs as another account, so <see cref="Environment.GetFolderPath(Environment.SpecialFolder)"/>,
/// <see cref="Path.GetTempPath"/> and <see cref="global::Microsoft.Win32.Registry.CurrentUser"/> point
/// at that account instead. Everything here reads the desktop user's own
/// profile and hive (HKEY_USERS\&lt;SID&gt;), with shell folders taken from
/// their User Shell Folders key so redirected folders count.
/// </summary>
public sealed class UserContext
{
    private const string ShellFoldersKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders";
    private const string MachineEnvironmentKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

    private static readonly AsyncLocal<UserContext?> _override = new();
    private static readonly Lazy<UserContext> _desktopUser = new(CreateDesktopUser);

    private readonly Lazy<RegistryKey> _hive;

    internal UserContext(string sid, string profilePath, Func<RegistryKey> openHive, bool isProcessUser)
    {
        Sid = sid;
        ProfilePath = profilePath;
        IsProcessUser = isProcessUser;
        _hive = new Lazy<RegistryKey>(openHive);
    }

    /// <summary>The desktop user, or the context a test installed with <see cref="Use"/>.</summary>
    public static UserContext Current => _override.Value ?? _desktopUser.Value;

    /// <summary>Runs the caller's async flow against <paramref name="context"/> until disposed.</summary>
    internal static IDisposable Use(UserContext context)
    {
        var previous = _override.Value;
        _override.Value = context;
        return new Restore(previous);
    }

    public string Sid { get; }
    public string ProfilePath { get; }

    /// <summary>True when the desktop user is the account this process runs as.</summary>
    public bool IsProcessUser { get; }

    /// <summary>
    /// The desktop user's HKCU: <see cref="global::Microsoft.Win32.Registry.CurrentUser"/> for the
    /// process user, otherwise HKEY_USERS\&lt;SID&gt;. Shared, so never dispose it.
    /// </summary>
    public RegistryKey Hive => _hive.Value;

    public RegistryKey? OpenHiveKey(string subKey, bool writable = false)
    {
        try { return Hive.OpenSubKey(subKey, writable); }
        catch (Exception ex)
        {
            Log.Warn($"Desktop user's HKCU\\{subKey} unreadable: {ex.Message}");
            return null;
        }
    }

    public string LocalAppData => ShellFolder("Local AppData", @"AppData\Local");
    public string RoamingAppData => ShellFolder("AppData", @"AppData\Roaming");
    public string LocalLowAppData => Path.Combine(ProfilePath, "AppData", "LocalLow");
    public string Desktop => ShellFolder("Desktop", "Desktop");
    public string Documents => ShellFolder("Personal", "Documents");
    public string Favorites => ShellFolder("Favorites", "Favorites");
    public string Recent => ShellFolder("Recent", @"AppData\Roaming\Microsoft\Windows\Recent");
    public string StartMenu => ShellFolder("Start Menu", @"AppData\Roaming\Microsoft\Windows\Start Menu");
    public string Programs => ShellFolder("Programs", @"AppData\Roaming\Microsoft\Windows\Start Menu\Programs");
    public string Startup => ShellFolder("Startup", @"AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup");
    public string SendTo => ShellFolder("SendTo", @"AppData\Roaming\Microsoft\Windows\SendTo");

    /// <summary>
    /// The desktop user's Temp folder: TEMP from their Environment key, or
    /// AppData\Local\Temp. The process user keeps <see cref="Path.GetTempPath"/>.
    /// </summary>
    public string Temp
    {
        get
        {
            if (IsProcessUser) return Path.TrimEndingDirectorySeparator(Path.GetTempPath());
            try
            {
                using var env = OpenHiveKey("Environment");
                if (env?.GetValue("TEMP", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string raw &&
                    Expand(raw) is { } expanded)
                    return expanded;
            }
            catch (Exception ex) { Log.Warn($"Desktop user's TEMP unreadable: {ex.Message}"); }
            return Path.Combine(LocalAppData, "Temp");
        }
    }

    /// <summary>
    /// A folder variable as this user's programs see it: their own
    /// Environment key first, then the machine's, expanded against their
    /// profile. Null when it's unset or doesn't expand to a full path.
    /// </summary>
    public string? EnvironmentFolder(string name)
    {
        try
        {
            using var env = OpenHiveKey("Environment");
            if (env?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string raw &&
                !string.IsNullOrWhiteSpace(raw))
                return Expand(raw.Trim().Trim('"'));

            using var machine = global::Microsoft.Win32.Registry.LocalMachine.OpenSubKey(MachineEnvironmentKey);
            return machine?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string value &&
                   !string.IsNullOrWhiteSpace(value)
                ? Expand(value.Trim().Trim('"'))
                : null;
        }
        catch (Exception ex)
        {
            Log.Warn($"Environment variable {name} unreadable: {ex.Message}");
            return null;
        }
    }

    /// <summary>A User Shell Folders value, expanded against this user's profile.</summary>
    public string ShellFolder(string valueName, string defaultRelativePath)
    {
        try
        {
            using var key = OpenHiveKey(ShellFoldersKey);
            if (key?.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string raw &&
                Expand(raw) is { } expanded)
                return expanded;
        }
        catch (Exception ex) { Log.Warn($"Shell folder '{valueName}' unreadable: {ex.Message}"); }
        return Path.Combine(ProfilePath, defaultRelativePath);
    }

    /// <summary>
    /// <see cref="Environment.ExpandEnvironmentVariables"/> for this user:
    /// %USERPROFILE%, %APPDATA%, %LOCALAPPDATA%, %TEMP% and %TMP% come from
    /// the desktop user, since the process's own values belong to the
    /// elevated account. Everything else expands from the environment.
    /// </summary>
    public string ExpandVariables(string text)
    {
        if (string.IsNullOrEmpty(text) || IsProcessUser || text.IndexOf('%') < 0)
            return Environment.ExpandEnvironmentVariables(text ?? "");
        var value = ReplaceVariable(text, "USERPROFILE", ProfilePath);
        value = ReplaceVariable(value, "LOCALAPPDATA", LocalAppData);
        value = ReplaceVariable(value, "APPDATA", RoamingAppData);
        if (value.Contains("%TEMP%", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("%TMP%", StringComparison.OrdinalIgnoreCase))
        {
            var temp = Temp;
            value = ReplaceVariable(ReplaceVariable(value, "TEMP", temp), "TMP", temp);
        }
        return Environment.ExpandEnvironmentVariables(value);
    }

    /// <summary>A shell folder or TEMP value expanded against this user's profile; null unless it's a full path.</summary>
    private string? Expand(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var value = ReplaceVariable(raw, "USERPROFILE", ProfilePath);
        value = ReplaceVariable(value, "APPDATA", Path.Combine(ProfilePath, "AppData", "Roaming"));
        value = ReplaceVariable(value, "LOCALAPPDATA", Path.Combine(ProfilePath, "AppData", "Local"));
        var expanded = Environment.ExpandEnvironmentVariables(value);
        return Path.IsPathFullyQualified(expanded) ? Path.TrimEndingDirectorySeparator(expanded) : null;
    }

    private static string ReplaceVariable(string text, string name, string value)
        => Regex.Replace(
            text,
            Regex.Escape($"%{name}%"),
            value.Replace("$", "$$"),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static UserContext CreateDesktopUser()
    {
        string processSid;
        try { processSid = WindowsIdentity.GetCurrent().User?.Value ?? ""; }
        catch { processSid = ""; }

        var sid = UserIdentity.RealUserSid;
        if (string.IsNullOrEmpty(sid) || sid.Equals(processSid, StringComparison.OrdinalIgnoreCase))
        {
            return new UserContext(
                processSid,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                () => global::Microsoft.Win32.Registry.CurrentUser,
                isProcessUser: true);
        }

        Log.Info($"Per-user scans target the desktop user {sid}, not the elevated account {processSid}.");
        return new UserContext(sid, UserIdentity.RealProfilePath, () => OpenUserHive(sid), isProcessUser: false);
    }

    private static RegistryKey OpenUserHive(string sid)
    {
        RegistryKey? hive = null;
        try { hive = global::Microsoft.Win32.Registry.Users.OpenSubKey(sid, writable: true); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            try { hive = global::Microsoft.Win32.Registry.Users.OpenSubKey(sid); }
            catch (Exception inner) { Log.Warn($"Desktop user's hive {sid} unreadable: {inner.Message}"); }
        }
        catch (Exception ex) { Log.Warn($"Desktop user's hive {sid} unreadable: {ex.Message}"); }

        if (hive is not null) return hive;
        // Not loaded (the user signed out) or not readable: the elevated
        // account's own hive is all there is.
        Log.Warn($"Desktop user's hive {sid} isn't loaded; per-user registry scans use this process's HKCU.");
        return global::Microsoft.Win32.Registry.CurrentUser;
    }

    private sealed class Restore(UserContext? previous) : IDisposable
    {
        public void Dispose() => _override.Value = previous;
    }
}
