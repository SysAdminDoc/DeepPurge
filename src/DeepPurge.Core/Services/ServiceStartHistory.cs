using DeepPurge.Core.App;
using DeepPurge.Core.Execution;
using DeepPurge.Core.Safety;

namespace DeepPurge.Core.Services;

/// <summary>
/// A service's start configuration: the <c>Start</c> value plus the
/// <c>DelayedAutostart</c> flag, which only means something when Start is
/// Automatic (2).
/// </summary>
internal readonly record struct ServiceStartConfig(int Start, bool DelayedAutostart)
{
    internal static readonly ServiceStartConfig Disabled = new(4, false);
    internal static readonly ServiceStartConfig Automatic = new(2, false);

    internal bool IsDelayedAutomatic => Start == 2 && DelayedAutostart;

    internal string Display => IsDelayedAutomatic ? "Automatic (Delayed Start)" : Start switch
    {
        0 => "Boot",
        1 => "System",
        2 => "Automatic",
        3 => "Manual",
        4 => "Disabled",
        _ => Start.ToString(),
    };

    internal string ScToken => IsDelayedAutomatic ? "delayed-auto" : Start switch
    {
        0 => "boot",
        1 => "system",
        2 => "auto",
        3 => "demand",
        4 => "disabled",
        _ => "demand",
    };

    /// <summary>Same start behavior, ignoring a DelayedAutostart flag that a non-Automatic start leaves behind.</summary>
    internal bool Matches(ServiceStartConfig other)
        => Start == other.Start && (Start != 2 || DelayedAutostart == other.DelayedAutostart);
}

/// <summary>Reads and changes a service's start configuration.</summary>
internal interface IServiceStartAccess
{
    bool TryRead(string serviceName, out ServiceStartConfig config, out string error);
    ExternalProcessResult Apply(string serviceName, ServiceStartConfig config);
}

internal sealed record ServiceStartRecord(string Name, int Start, bool DelayedAutostart, DateTime DisabledUtc);

/// <summary>
/// The start type each service had before DeepPurge disabled it, so enabling
/// it again puts back Manual or Delayed Start instead of forcing Automatic.
/// Kept in an administrator-owned ProgramData folder: changing a service
/// needs elevation, and the desktop user must not be able to plant a record
/// that an elevated enable would then apply.
/// </summary>
internal sealed class ServiceStartHistory
{
    private readonly ProtectedJsonFile<List<ServiceStartRecord>> _store;

    internal ServiceStartHistory(string root, bool requireTrustedAcl)
        => _store = new ProtectedJsonFile<List<ServiceStartRecord>>(root, "prior-start.json", requireTrustedAcl);

    internal static ServiceStartHistory Production => new(DataPaths.ServiceStartHistory, requireTrustedAcl: true);

    internal bool TryGet(string serviceName, out ServiceStartConfig config)
    {
        var record = (_store.Read() ?? new()).FirstOrDefault(r =>
            r.Name.Equals(serviceName, StringComparison.OrdinalIgnoreCase));
        config = record is null ? default : new ServiceStartConfig(record.Start, record.DelayedAutostart);
        return record is not null && record.Start is >= 0 and <= 3;
    }

    internal void Record(string serviceName, ServiceStartConfig prior)
        => _store.Write(Others(_store.ReadForUpdate(() => new()), serviceName)
            .Append(new ServiceStartRecord(serviceName, prior.Start, prior.DelayedAutostart, DateTime.UtcNow))
            .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList());

    internal void Forget(string serviceName)
    {
        var all = _store.Read();
        if (all is null || !all.Any(r => r.Name.Equals(serviceName, StringComparison.OrdinalIgnoreCase))) return;
        _store.Write(Others(all, serviceName).ToList());
    }

    private static IEnumerable<ServiceStartRecord> Others(List<ServiceStartRecord> all, string serviceName)
        => all.Where(r => !r.Name.Equals(serviceName, StringComparison.OrdinalIgnoreCase));
}
