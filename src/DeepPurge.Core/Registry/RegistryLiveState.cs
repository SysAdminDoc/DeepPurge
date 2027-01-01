using DeepPurge.Core.Diagnostics;

namespace DeepPurge.Core.Registry;

internal enum RegistryLiveStateKind
{
    /// <summary>The key or value is exactly as it was when it was backed up.</summary>
    Unchanged,

    /// <summary>It still exists but differs from the backup.</summary>
    Changed,

    /// <summary>It's gone.</summary>
    Missing,

    /// <summary>The record lacks the fields to check, or the key can't be read.</summary>
    Unreadable,
}

/// <summary>
/// Compares a registry record's backed-up object with what's in the registry
/// now, using the same handle-bound capture the delete used, so a record can
/// say whether its delete happened before anything is imported over it.
/// </summary>
internal static class RegistryLiveState
{
    internal static RegistryLiveStateKind Read(DeletionEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.RegistryHive) ||
            string.IsNullOrWhiteSpace(entry.RegistrySubKey) ||
            string.IsNullOrWhiteSpace(entry.ObjectIdentity) ||
            !RegistryDeletion.TryParseKeyPath($"{entry.RegistryHive}\\{entry.RegistrySubKey}", out var target))
            return RegistryLiveStateKind.Unreadable;

        try
        {
            var status = RegistryNative.TryOpenForRead(target, out var chain);
            if (status == RegistryOpenStatus.Missing) return RegistryLiveStateKind.Missing;
            if (status != RegistryOpenStatus.Opened) return RegistryLiveStateKind.Unreadable;

            using (chain)
            {
                var snapshot = string.IsNullOrEmpty(entry.RegistryValueName)
                    ? RegistryNative.CaptureTree(target, chain!.Target)
                    : RegistryNative.CaptureValue(target, entry.RegistryValueName, chain!.Target);
                if (snapshot is null) return RegistryLiveStateKind.Missing;
                return string.Equals(snapshot.ObjectIdentity, entry.ObjectIdentity, StringComparison.Ordinal)
                    ? RegistryLiveStateKind.Unchanged
                    : RegistryLiveStateKind.Changed;
            }
        }
        catch
        {
            return RegistryLiveStateKind.Unreadable;
        }
    }
}
