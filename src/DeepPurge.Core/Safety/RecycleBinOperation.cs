using System.Runtime.InteropServices;
using System.Text;

namespace DeepPurge.Core.Safety;

/// <summary>How a request to move one item to the Recycle Bin ended.</summary>
public enum RecycleOutcome
{
    /// <summary>The item is in the Recycle Bin and can be put back.</summary>
    Recycled,

    /// <summary>The item is gone, but Windows deleted it instead of recycling it.</summary>
    DeletedPermanently,

    /// <summary>Nothing was removed; the item is where it was.</summary>
    Failed,
}

/// <summary>What the shell reported for one recycle attempt.</summary>
internal readonly record struct RecycleEngineReport(
    int PerformResult,
    bool Aborted,
    bool RefusedPermanentDelete,
    bool PostDeleteSeen,
    int DeleteResult,
    bool NewItemMissing);

/// <summary>The shell call that recycles one item. Tests swap in a fake.</summary>
internal interface IRecycleEngine
{
    RecycleEngineReport Recycle(string path);
}

/// <summary>
/// Moves one item to the Recycle Bin through <c>IFileOperation</c> and says
/// truthfully where it went. There is no fallback to a second delete call:
/// a failed or cancelled operation leaves the item in place. The shell
/// deletes permanently without asking when the bin can't take an item, so
/// the volume is checked first, the progress sink refuses a delete the shell
/// says it won't recycle, and a missing Recycle Bin item afterwards is
/// recorded as a permanent delete.
/// </summary>
internal static class RecycleBinOperation
{
    private static readonly AsyncLocal<IRecycleEngine?> EngineOverride = new();
    private static readonly IRecycleEngine ShellEngine = new ShellRecycleEngine();

    internal static IDisposable UseEngineForTests(IRecycleEngine engine)
    {
        var previous = EngineOverride.Value;
        EngineOverride.Value = engine;
        return new Restore(() => EngineOverride.Value = previous);
    }

    internal static RecycleOutcome Recycle(string path, bool isDirectory, long sizeBytes, out string reason)
    {
        if (!RecycleBinCapacity.CanRecycle(path, isDirectory ? null : sizeBytes, out reason))
            return RecycleOutcome.Failed;

        RecycleEngineReport report;
        try
        {
            report = (EngineOverride.Value ?? ShellEngine).Recycle(path);
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException or
                                   InvalidCastException or UnauthorizedAccessException or
                                   PlatformNotSupportedException)
        {
            reason = $"The Recycle Bin operation failed: {ex.Message}";
            return RecycleOutcome.Failed;
        }

        return Classify(
            report,
            File.Exists(path) || Directory.Exists(path),
            () => RecycleBinRestorer.IsInRecycleBin(path),
            out reason);
    }

    internal static RecycleOutcome Classify(
        RecycleEngineReport report,
        bool targetStillExists,
        Func<bool> foundInRecycleBin,
        out string reason)
    {
        if (targetStillExists)
        {
            reason = report.RefusedPermanentDelete
                ? "Windows said it would delete this permanently instead of recycling it, so it was left in place."
                : report.Aborted
                    ? "The Recycle Bin operation was cancelled."
                    : report.PerformResult < 0
                        ? $"The Recycle Bin operation failed (HRESULT 0x{report.PerformResult:X8})."
                        : report.PostDeleteSeen && report.DeleteResult < 0
                            ? $"The Recycle Bin operation failed (HRESULT 0x{report.DeleteResult:X8})."
                            : "The Recycle Bin operation reported success but the item is still there.";
            return RecycleOutcome.Failed;
        }

        // The item is gone. PostDeleteItem hands back the new Recycle Bin item,
        // or null when the shell deleted it outright.
        if (report.PostDeleteSeen)
        {
            if (report.DeleteResult >= 0 && !report.NewItemMissing)
            {
                reason = "";
                return RecycleOutcome.Recycled;
            }
            reason = "Windows couldn't put this in the Recycle Bin and deleted it permanently.";
            return RecycleOutcome.DeletedPermanently;
        }

        if (foundInRecycleBin())
        {
            reason = "";
            return RecycleOutcome.Recycled;
        }
        reason = "The item is gone and isn't in the Recycle Bin, so it counts as deleted permanently.";
        return RecycleOutcome.DeletedPermanently;
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}

/// <summary>
/// Decides up front whether the shell would recycle an item or delete it.
/// Reads the settings of the account DeepPurge runs as, because that
/// account's shell does the recycling (under Administrator Protection that is
/// the elevated account, not the desktop user).
/// </summary>
internal static class RecycleBinCapacity
{
    private const string BitBucketVolumes =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume";
    private const string ExplorerPolicies =
        @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";

    internal static bool CanRecycle(string path, long? sizeBytes, out string reason)
        => CanRecycle(path, sizeBytes, DriveTypeOf, VolumeGuidOf, ReadDword, out reason);

    internal static bool CanRecycle(
        string path,
        long? sizeBytes,
        Func<string, DriveType> driveType,
        Func<string, string?> volumeGuid,
        Func<bool, string, string, int?> readDword,
        out string reason)
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal) ||
            root.StartsWith("//", StringComparison.Ordinal))
        {
            reason = "Network locations have no Recycle Bin, so this was left in place instead of being deleted permanently.";
            return false;
        }

        if (driveType(root) != DriveType.Fixed)
        {
            reason = $"The {root.TrimEnd('\\')} drive has no Recycle Bin, so this was left in place instead of being deleted permanently.";
            return false;
        }

        if (readDword(false, ExplorerPolicies, "NoRecycleFiles") == 1 ||
            readDword(true, ExplorerPolicies, "NoRecycleFiles") == 1)
        {
            reason = "Policy turns the Recycle Bin off on this PC, so this was left in place instead of being deleted permanently.";
            return false;
        }

        if (volumeGuid(path) is { } guid)
        {
            var key = $@"{BitBucketVolumes}\{guid}";
            if (readDword(false, key, "NukeOnDelete") == 1)
            {
                reason = "This drive's Recycle Bin is set to remove files immediately, so this was left in place.";
                return false;
            }
            if (sizeBytes is long size && readDword(false, key, "MaxCapacity") is int maxMb && maxMb > 0 &&
                size > maxMb * 1024L * 1024L)
            {
                reason = $"This is larger than the drive's Recycle Bin ({maxMb:N0} MB), so it was left in place instead of being deleted permanently.";
                return false;
            }
        }

        reason = "";
        return true;
    }

    private static DriveType DriveTypeOf(string root)
    {
        try { return new DriveInfo(root).DriveType; }
        catch { return DriveType.Unknown; }
    }

    private static string? VolumeGuidOf(string path)
    {
        var mount = new StringBuilder(1024);
        if (!GetVolumePathNameW(path, mount, (uint)mount.Capacity)) return null;
        var volume = new StringBuilder(64);
        if (!GetVolumeNameForVolumeMountPointW(mount.ToString(), volume, (uint)volume.Capacity)) return null;
        var text = volume.ToString();
        var open = text.IndexOf('{');
        var close = text.IndexOf('}');
        return open >= 0 && close > open ? text[open..(close + 1)] : null;
    }

    private static int? ReadDword(bool machine, string subKey, string valueName)
    {
        try
        {
            var hive = machine
                ? global::Microsoft.Win32.Registry.LocalMachine
                : global::Microsoft.Win32.Registry.CurrentUser;
            using var key = hive.OpenSubKey(subKey);
            return key?.GetValue(valueName) is int value ? value : null;
        }
        catch
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(string fileName, StringBuilder volumePathName, uint bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string volumeMountPoint, StringBuilder volumeName, uint bufferLength);
}

/// <summary>The real engine: one <c>IFileOperation</c> delete with a progress sink.</summary>
internal sealed class ShellRecycleEngine : IRecycleEngine
{
    private const uint FOF_SILENT = 0x0004;
    private const uint FOF_NOCONFIRMATION = 0x0010;
    private const uint FOF_ALLOWUNDO = 0x0040;
    private const uint FOF_NOERRORUI = 0x0400;
    private const uint FOFX_RECYCLEONDELETE = 0x00080000;
    private const uint FOFX_EARLYFAILURE = 0x00100000;

    private static readonly Guid FileOperationClsid = new("3AD05575-8857-4850-9277-11B85BDB8E09");
    private static readonly Guid ShellItemIid = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");

    public RecycleEngineReport Recycle(string path)
    {
        var sink = new RecycleProgressSink();
        object? operation = null;
        var item = IntPtr.Zero;
        try
        {
            var type = Type.GetTypeFromCLSID(FileOperationClsid, throwOnError: true)!;
            var fileOperation = (IFileOperation)Activator.CreateInstance(type)!;
            operation = fileOperation;

            ThrowOnFailure(fileOperation.SetOperationFlags(
                FOF_ALLOWUNDO | FOFX_RECYCLEONDELETE | FOF_NOCONFIRMATION |
                FOF_NOERRORUI | FOF_SILENT | FOFX_EARLYFAILURE));

            var iid = ShellItemIid;
            ThrowOnFailure(SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out item));
            ThrowOnFailure(fileOperation.DeleteItem(item, sink));

            var performed = fileOperation.PerformOperations();
            var aborted = fileOperation.GetAnyOperationsAborted(out var anyAborted) != 0 || anyAborted;
            return new RecycleEngineReport(
                performed,
                aborted,
                sink.RefusedPermanentDelete,
                sink.PostDeleteSeen,
                sink.DeleteResult,
                sink.NewItemMissing);
        }
        finally
        {
            if (item != IntPtr.Zero) Marshal.Release(item);
            if (operation != null && Marshal.IsComObject(operation))
                Marshal.FinalReleaseComObject(operation);
        }
    }

    private static void ThrowOnFailure(int hr)
    {
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(
        string path, IntPtr bindContext, ref Guid riid, out IntPtr item);
}

/// <summary>
/// Watches the one delete. <c>PreDeleteItem</c> carries
/// <c>TSF_DELETE_RECYCLE_IF_POSSIBLE</c> when the shell plans to recycle; a
/// delete without it would be permanent, so it's refused before it happens.
/// <c>PostDeleteItem</c> returns the new Recycle Bin item, or null when the
/// item was deleted outright.
/// </summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
internal sealed class RecycleProgressSink : IFileOperationProgressSink
{
    internal const uint TSF_DELETE_RECYCLE_IF_POSSIBLE = 0x00000080;
    private const int E_ABORT = unchecked((int)0x80004004);

    public bool RefusedPermanentDelete { get; private set; }
    public bool PostDeleteSeen { get; private set; }
    public int DeleteResult { get; private set; }
    public bool NewItemMissing { get; private set; }

    public int PreDeleteItem(uint flags, IntPtr item)
    {
        if ((flags & TSF_DELETE_RECYCLE_IF_POSSIBLE) == 0)
        {
            RefusedPermanentDelete = true;
            return E_ABORT;
        }
        return 0;
    }

    public int PostDeleteItem(uint flags, IntPtr item, int hrDelete, IntPtr newlyCreated)
    {
        PostDeleteSeen = true;
        DeleteResult = hrDelete;
        NewItemMissing = newlyCreated == IntPtr.Zero;
        return 0;
    }

    public int StartOperations() => 0;
    public int FinishOperations(int hrResult) => 0;
    public int PreRenameItem(uint flags, IntPtr item, IntPtr newName) => 0;
    public int PostRenameItem(uint flags, IntPtr item, IntPtr newName, int hrRename, IntPtr newlyCreated) => 0;
    public int PreMoveItem(uint flags, IntPtr item, IntPtr destination, IntPtr newName) => 0;
    public int PostMoveItem(uint flags, IntPtr item, IntPtr destination, IntPtr newName, int hrMove, IntPtr newlyCreated) => 0;
    public int PreCopyItem(uint flags, IntPtr item, IntPtr destination, IntPtr newName) => 0;
    public int PostCopyItem(uint flags, IntPtr item, IntPtr destination, IntPtr newName, int hrCopy, IntPtr newlyCreated) => 0;
    public int PreNewItem(uint flags, IntPtr destination, IntPtr newName) => 0;
    public int PostNewItem(uint flags, IntPtr destination, IntPtr newName, IntPtr templateName, uint attributes, int hrNew, IntPtr newItem) => 0;
    public int UpdateProgress(uint workTotal, uint workSoFar) => 0;
    public int ResetTimer() => 0;
    public int PauseTimer() => 0;
    public int ResumeTimer() => 0;
}

/// <summary>IFileOperation in shobjidl.h vtable order.</summary>
[ComImport]
[Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFileOperation
{
    [PreserveSig] int Advise(IFileOperationProgressSink sink, out uint cookie);
    [PreserveSig] int Unadvise(uint cookie);
    [PreserveSig] int SetOperationFlags(uint flags);
    [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
    [PreserveSig] int SetProgressDialog(IntPtr dialog);
    [PreserveSig] int SetProperties(IntPtr properties);
    [PreserveSig] int SetOwnerWindow(IntPtr owner);
    [PreserveSig] int ApplyPropertiesToItem(IntPtr item);
    [PreserveSig] int ApplyPropertiesToItems(IntPtr items);
    [PreserveSig] int RenameItem(IntPtr item, [MarshalAs(UnmanagedType.LPWStr)] string newName, IntPtr sink);
    [PreserveSig] int RenameItems(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string newName);
    [PreserveSig] int MoveItem(IntPtr item, IntPtr destination, [MarshalAs(UnmanagedType.LPWStr)] string? newName, IntPtr sink);
    [PreserveSig] int MoveItems(IntPtr items, IntPtr destination);
    [PreserveSig] int CopyItem(IntPtr item, IntPtr destination, [MarshalAs(UnmanagedType.LPWStr)] string? copyName, IntPtr sink);
    [PreserveSig] int CopyItems(IntPtr items, IntPtr destination);
    [PreserveSig] int DeleteItem(IntPtr item, IFileOperationProgressSink? sink);
    [PreserveSig] int DeleteItems(IntPtr items);
    [PreserveSig] int NewItem(IntPtr destination, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string? templateName, IntPtr sink);
    [PreserveSig] int PerformOperations();
    [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
}

/// <summary>IFileOperationProgressSink in shobjidl.h vtable order.</summary>
[ComImport]
[Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFileOperationProgressSink
{
    [PreserveSig] int StartOperations();
    [PreserveSig] int FinishOperations(int hrResult);
    [PreserveSig] int PreRenameItem(uint flags, IntPtr item, IntPtr newName);
    [PreserveSig] int PostRenameItem(uint flags, IntPtr item, IntPtr newName, int hrRename, IntPtr newlyCreated);
    [PreserveSig] int PreMoveItem(uint flags, IntPtr item, IntPtr destination, IntPtr newName);
    [PreserveSig] int PostMoveItem(uint flags, IntPtr item, IntPtr destination, IntPtr newName, int hrMove, IntPtr newlyCreated);
    [PreserveSig] int PreCopyItem(uint flags, IntPtr item, IntPtr destination, IntPtr newName);
    [PreserveSig] int PostCopyItem(uint flags, IntPtr item, IntPtr destination, IntPtr newName, int hrCopy, IntPtr newlyCreated);
    [PreserveSig] int PreDeleteItem(uint flags, IntPtr item);
    [PreserveSig] int PostDeleteItem(uint flags, IntPtr item, int hrDelete, IntPtr newlyCreated);
    [PreserveSig] int PreNewItem(uint flags, IntPtr destination, IntPtr newName);
    [PreserveSig] int PostNewItem(uint flags, IntPtr destination, IntPtr newName, IntPtr templateName, uint attributes, int hrNew, IntPtr newItem);
    [PreserveSig] int UpdateProgress(uint workTotal, uint workSoFar);
    [PreserveSig] int ResetTimer();
    [PreserveSig] int PauseTimer();
    [PreserveSig] int ResumeTimer();
}
