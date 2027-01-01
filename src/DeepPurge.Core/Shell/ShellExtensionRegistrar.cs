using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using DeepPurge.Core.Registry;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.Shell;

public static class ShellExtensionRegistrar
{
    /// <summary>The verb's key name under <c>exefile\shell</c>.</summary>
    internal const string VerbName = "DeepPurge";
    private const string MenuKeyPath = @"Software\Classes\exefile\shell\" + VerbName;
    private const string CommandKeyPath = MenuKeyPath + @"\command";

    public static bool Register(string deeppurgePath)
    {
        if (string.IsNullOrWhiteSpace(deeppurgePath) || !File.Exists(deeppurgePath))
            return false;

        try
        {
            using var menuKey = UserContext.Current.Hive.CreateSubKey(MenuKeyPath);
            if (menuKey == null) return false;

            menuKey.SetValue("", "Uninstall with DeepPurge");
            menuKey.SetValue("Icon", deeppurgePath);

            using var cmdKey = UserContext.Current.Hive.CreateSubKey(CommandKeyPath);
            if (cmdKey == null) return false;

            cmdKey.SetValue("", $"\"{deeppurgePath}\" --target \"%1\"");
            Log.Info($"Shell extension registered: {deeppurgePath}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"Failed to register shell extension: {ex.Message}", ex);
            return false;
        }
    }

    public static bool Unregister() => Unregister(RegistryBackupStore.Production);

    internal static bool Unregister(RegistryBackupStore backupStore)
    {
        try
        {
            var result = RegistryDeletion.DeleteKeyTree($@"HKCU\{MenuKeyPath}", "shell-extension-unregister", dryRun: false, backupStore);
            if (result.Deleted || result.Status == RegistryDeletionStatus.SkippedMissing)
            {
                Log.Info("Shell extension unregistered");
                return true;
            }

            Log.Warn($"Shell extension unregister skipped: {result.Status} {result.ErrorMessage}");
            return false;
        }
        catch (Exception ex)
        {
            Log.Error($"Failed to unregister shell extension: {ex.Message}", ex);
            return false;
        }
    }

    public static bool IsRegistered()
    {
        try
        {
            using var key = UserContext.Current.Hive.OpenSubKey(MenuKeyPath);
            return key != null;
        }
        catch { return false; }
    }
}
