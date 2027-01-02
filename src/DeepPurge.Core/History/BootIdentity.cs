using DeepPurge.Core.App;
using DeepPurge.Core.Diagnostics;
using Microsoft.Win32;

namespace DeepPurge.Core.History;

/// <summary>
/// Tells whether Windows restarted since a record was made. The main signal
/// is a GUID in a volatile HKLM key: Windows drops volatile keys at a
/// restart and keeps them through sleep, hibernation and a Fast Startup
/// shutdown, which also skip the file moves a 3010 uninstaller queued. That
/// makes it immune to clock changes. It's not an autostart entry.
/// </summary>
public static class BootIdentity
{
    // Creating this volatile also makes a missing HKLM\SOFTWARE\DeepPurge
    // volatile, so the pair leaves nothing behind after a restart.
    private const string KeyPath = @"SOFTWARE\DeepPurge\Boot";
    private const string ValueName = "Id";

    /// <summary>How far the computed boot time may drift (clock sync, rounding) without counting as a restart.</summary>
    internal static readonly TimeSpan ClockMargin = TimeSpan.FromMinutes(2);

    public static BootStamp Current() => new()
    {
        BootId = ReadOrCreateBootId(),
        BootTimeUtcTicks = (DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64)).Ticks,
    };

    /// <summary>
    /// True when the current boot isn't the one recorded: different boot IDs
    /// when both are known, else a boot time clearly after the record.
    /// </summary>
    public static bool RestartedSince(BootStamp recorded, DateTime recordedUtc, BootStamp current)
    {
        if (recorded.BootId.Length > 0 && current.BootId.Length > 0)
            return !string.Equals(recorded.BootId, current.BootId, StringComparison.Ordinal);
        var bootedUtc = new DateTime(current.BootTimeUtcTicks, DateTimeKind.Utc);
        return bootedUtc > DateTime.SpecifyKind(recordedUtc, DateTimeKind.Utc) + ClockMargin;
    }

    private static string ReadOrCreateBootId()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using (var existing = hklm.OpenSubKey(KeyPath))
            {
                if (existing?.GetValue(ValueName) is string id && id.Length > 0)
                    return id;
            }
            if (!UserIdentity.IsProcessElevated) return "";

            using var key = hklm.CreateSubKey(KeyPath, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryOptions.Volatile);
            if (key.GetValue(ValueName) is string raced && raced.Length > 0) return raced;
            var fresh = Guid.NewGuid().ToString("N");
            key.SetValue(ValueName, fresh, RegistryValueKind.String);
            return fresh;
        }
        catch (Exception ex)
        {
            Log.Warn($"Couldn't read the boot ID, falling back to the boot time: {ex.Message}");
            return "";
        }
    }
}
