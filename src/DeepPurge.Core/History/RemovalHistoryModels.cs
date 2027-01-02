using System.Text.Json.Serialization;
using DeepPurge.Core.Models;

namespace DeepPurge.Core.History;

/// <summary>What identifies an installed program across a removal and a later reinstall.</summary>
public sealed class ProgramIdentity
{
    public string DisplayName { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string DisplayVersion { get; set; } = "";
    public string RegistryPath { get; set; } = "";
    public string InstallLocation { get; set; } = "";
    public string WinGetId { get; set; } = "";
    public RegistrySource Source { get; set; }

    // The rest is kept only for removal records, where the leftover scan
    // after a restart needs it; inventory snapshots leave it out.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? RegistryKeyName { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? OwnerSid { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DisplayIconPath { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? UninstallString { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? PortableExePath { get; set; }

    public static ProgramIdentity From(InstalledProgram p, bool forRemoval = false) => new()
    {
        DisplayName = p.DisplayName,
        Publisher = p.Publisher,
        DisplayVersion = p.DisplayVersion,
        RegistryPath = p.RegistryPath,
        InstallLocation = p.InstallLocation,
        WinGetId = WinGetIdOf(p),
        Source = p.Source,
        RegistryKeyName = forRemoval ? p.RegistryKeyName : null,
        OwnerSid = forRemoval ? p.OwnerSid : null,
        DisplayIconPath = forRemoval ? p.DisplayIconPath : null,
        UninstallString = forRemoval ? p.UninstallString : null,
        PortableExePath = forRemoval || p.Source == RegistrySource.Portable ? p.PortableExePath : null,
    };

    /// <summary>A stand-in for the removed program, enough to rerun its leftover scan.</summary>
    public InstalledProgram ToProgram() => new()
    {
        DisplayName = DisplayName,
        Publisher = Publisher,
        DisplayVersion = DisplayVersion,
        RegistryPath = RegistryPath,
        RegistryKeyName = RegistryKeyName ?? "",
        InstallLocation = InstallLocation,
        WinGetPackageIdentifier = WinGetId,
        Source = Source,
        OwnerSid = OwnerSid ?? "",
        DisplayIconPath = DisplayIconPath ?? "",
        UninstallString = UninstallString ?? "",
        PortableExePath = PortableExePath ?? "",
    };

    private static string WinGetIdOf(InstalledProgram p)
        => p.WinGetPackageIdentifier.Length > 0
            ? p.WinGetPackageIdentifier
            : p.PackageManager.Equals("winget", StringComparison.OrdinalIgnoreCase) && !p.PackageMatchedByName
                ? p.PackageId
                : "";
}

/// <summary>A file that was locked when its leftover delete ran, described exactly enough to recognize it later.</summary>
public sealed class LockedLeftover
{
    public string Path { get; set; } = "";
    public uint VolumeSerialNumber { get; set; }
    public ulong FileIndex { get; set; }
    public long SizeBytes { get; set; }
    public long LastWriteUtcTicks { get; set; }
}

/// <summary>Which boot a record was made in.</summary>
public sealed class BootStamp
{
    /// <summary>A GUID kept in a volatile registry key, so it's gone after a restart and survives sleep and Fast Startup.</summary>
    public string BootId { get; set; } = "";
    /// <summary>When Windows started, from the clock minus the uptime; used only when no boot ID could be read.</summary>
    public long BootTimeUtcTicks { get; set; }
}

/// <summary>Cleanup the uninstaller left for after a restart (it returned 3010 or 1641).</summary>
public sealed class PendingCleanup
{
    public BootStamp RecordedBoot { get; set; } = new();
    public ScanMode ScanMode { get; set; } = ScanMode.Moderate;
    public List<LockedLeftover> LockedFiles { get; set; } = new();
}

public sealed class RemovalRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public ProgramIdentity Program { get; set; } = new();
    public DateTime RemovedUtc { get; set; }
    public int ExitCode { get; set; }
    /// <summary>When a full inventory first showed the program gone. A program that never left is never reported as back.</summary>
    public DateTime? ConfirmedAbsentUtc { get; set; }
    /// <summary>When a later inventory first showed it again.</summary>
    public DateTime? ReturnedUtc { get; set; }
    public PendingCleanup? PendingCleanup { get; set; }
}

public sealed class RemovalHistoryDocument
{
    public int SchemaVersion { get; set; } = RemovalHistoryStore.CurrentSchemaVersion;
    public List<RemovalRecord> Records { get; set; } = new();
}

public sealed class InventorySnapshot
{
    public DateTime CapturedUtc { get; set; }
    public List<ProgramIdentity> Programs { get; set; } = new();
}

/// <summary>
/// The last inventory that differed from the one before it, and that one.
/// Refreshing with nothing new keeps both, so the Changed filter still
/// shows the last set of changes.
/// </summary>
public sealed class InventoryDocument
{
    public int SchemaVersion { get; set; } = RemovalHistoryStore.CurrentSchemaVersion;
    public InventorySnapshot? Baseline { get; set; }
    public InventorySnapshot? Latest { get; set; }
}

public sealed record ProgramUpdate(ProgramIdentity Before, ProgramIdentity After);

public sealed class InventoryDiff
{
    public List<ProgramIdentity> Added { get; } = new();
    public List<ProgramIdentity> Removed { get; } = new();
    public List<ProgramUpdate> Updated { get; } = new();
    public bool IsEmpty => Added.Count == 0 && Removed.Count == 0 && Updated.Count == 0;

    /// <summary>
    /// Pairs entries by their Uninstall key first, then pairs what's left by
    /// winget ID or by publisher plus name without its version, which catches
    /// an upgrade that moved to a new product code.
    /// </summary>
    public static InventoryDiff Compare(IReadOnlyList<ProgramIdentity> before, IReadOnlyList<ProgramIdentity> after)
    {
        var diff = new InventoryDiff();
        var byKey = new Dictionary<string, Queue<ProgramIdentity>>(StringComparer.OrdinalIgnoreCase);
        foreach (var old in before)
        {
            var key = EntryKey(old);
            if (!byKey.TryGetValue(key, out var queue)) byKey[key] = queue = new Queue<ProgramIdentity>();
            queue.Enqueue(old);
        }

        var added = new List<ProgramIdentity>();
        foreach (var now in after)
        {
            if (byKey.TryGetValue(EntryKey(now), out var queue) && queue.Count > 0)
            {
                var old = queue.Dequeue();
                if (!old.DisplayVersion.Equals(now.DisplayVersion, StringComparison.OrdinalIgnoreCase) ||
                    !old.DisplayName.Equals(now.DisplayName, StringComparison.OrdinalIgnoreCase))
                    diff.Updated.Add(new ProgramUpdate(old, now));
            }
            else
            {
                added.Add(now);
            }
        }

        var removed = byKey.Values.SelectMany(q => q).ToList();
        foreach (var now in added)
        {
            var old = removed.FirstOrDefault(r => SameProductAcrossVersions(r, now));
            if (old is null)
            {
                diff.Added.Add(now);
                continue;
            }
            removed.Remove(old);
            diff.Updated.Add(new ProgramUpdate(old, now));
        }
        diff.Removed.AddRange(removed);
        return diff;
    }

    private static string EntryKey(ProgramIdentity p)
        => p.RegistryPath.Length > 0 ? "reg:" + p.RegistryPath
            : p.PortableExePath is { Length: > 0 } exe ? "exe:" + exe
            : "name:" + p.DisplayName + "|" + p.Publisher;

    private static bool SameProductAcrossVersions(ProgramIdentity old, ProgramIdentity now)
    {
        if (old.WinGetId.Length > 0 && now.WinGetId.Length > 0)
            return old.WinGetId.Equals(now.WinGetId, StringComparison.OrdinalIgnoreCase);
        return old.Source == now.Source &&
               old.Publisher.Trim().Length > 0 &&
               old.Publisher.Trim().Equals(now.Publisher.Trim(), StringComparison.OrdinalIgnoreCase) &&
               ProgramMatcher.NameWithoutVersion(old) == ProgramMatcher.NameWithoutVersion(now);
    }
}

/// <summary>Decides whether a program in today's inventory is one DeepPurge removed earlier.</summary>
internal static class ProgramMatcher
{
    /// <summary>
    /// Same winget ID, else the same Uninstall key, else (for portable apps)
    /// the same executable, else the same publisher and exact name. A name
    /// alone never matches, and two different winget IDs never do.
    /// </summary>
    internal static bool Matches(ProgramIdentity recorded, ProgramIdentity current)
    {
        if (recorded.WinGetId.Length > 0 && current.WinGetId.Length > 0)
            return recorded.WinGetId.Equals(current.WinGetId, StringComparison.OrdinalIgnoreCase);
        if (recorded.RegistryPath.Length > 0 &&
            recorded.RegistryPath.Equals(current.RegistryPath, StringComparison.OrdinalIgnoreCase))
            return true;
        if (recorded.Source == RegistrySource.Portable || current.Source == RegistrySource.Portable)
            return recorded.Source == current.Source &&
                   recorded.PortableExePath is { Length: > 0 } exe &&
                   exe.Equals(current.PortableExePath, StringComparison.OrdinalIgnoreCase);
        var publisher = recorded.Publisher.Trim();
        return publisher.Length > 0 &&
               publisher.Equals(current.Publisher.Trim(), StringComparison.OrdinalIgnoreCase) &&
               recorded.DisplayName.Trim().Equals(current.DisplayName.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The display name with its own version string taken out ("App 2.1" with
    /// version 2.1 gives "app"). Only the entry's exact version is removed,
    /// so "Python 3.11" and "Python 3.12" without matching versions stay apart.
    /// </summary>
    internal static string NameWithoutVersion(ProgramIdentity p)
    {
        var name = p.DisplayName;
        if (p.DisplayVersion.Length > 0)
            name = name.Replace(p.DisplayVersion, " ", StringComparison.OrdinalIgnoreCase);
        return string.Join(' ', name.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
    }
}
