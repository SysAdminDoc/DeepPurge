using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DeepPurge.Core.Schedule;
using Microsoft.Win32.SafeHandles;

namespace DeepPurge.Core.Safety;

/// <param name="Verified">Every listed DLL matched and loaded.</param>
/// <param name="ManifestPresent">False in a development build, which carries no hashes.</param>
public sealed record NativeLibraryCheck(bool Verified, bool ManifestPresent, string Message);

/// <summary>
/// Checks the native DLLs beside this executable against the hashes it was
/// published with, then loads them while handles that refuse writers and
/// deleters are still open, so the files that load are the files that were
/// checked. Run it before anything touches SQLite or WPF.
/// </summary>
public static class NativeLibraryGuard
{
    private const uint GenericRead = 0x80000000;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint LoadLibrarySearchApplicationDir = 0x00000200;
    private const uint LoadLibrarySearchSystem32 = 0x00000800;

    /// <summary>
    /// Limits DLL search for this process to the application folder and
    /// System32, dropping the current directory and PATH.
    /// </summary>
    public static bool RestrictDllSearchPath()
    {
        try { return SetDefaultDllDirectories(LoadLibrarySearchApplicationDir | LoadLibrarySearchSystem32); }
        catch { return false; }
    }

    public static NativeLibraryCheck VerifyAndPreload()
        => VerifyAndPreload(
            AppContext.BaseDirectory,
            CompanionManifest.OwnNatives.Natives,
            load: true);

    internal static NativeLibraryCheck VerifyAndPreload(
        string directory,
        IReadOnlyDictionary<string, string> natives,
        bool load)
    {
        if (natives.Count == 0)
            return new(false, false, "This build carries no native DLL hashes (development build).");

        var held = new List<SafeFileHandle>();
        try
        {
            var folder = Path.GetFullPath(directory);
            // The folder handle withholds delete sharing so the folder can't be
            // renamed away and replaced while the checked files load.
            var folderHandle = Open(folder, FileShare.ReadWrite, FileFlagBackupSemantics);
            held.Add(folderHandle);
            if (folderHandle.IsInvalid)
                return Fail($"The program folder could not be opened: {LastError()}");

            var paths = new List<string>();
            foreach (var (name, expected) in natives.OrderBy(n => n.Key, StringComparer.OrdinalIgnoreCase))
            {
                var path = Path.Combine(folder, name);
                var handle = Open(path, FileShare.Read, FileFlagOpenReparsePoint);
                held.Add(handle);
                if (handle.IsInvalid)
                    return Fail($"{name} could not be opened: {LastError()}");
                if ((File.GetAttributes(handle) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    return Fail($"{name} is a link or folder, not the DLL this build shipped with.");
                if (!Hash(handle).Equals(expected, StringComparison.OrdinalIgnoreCase))
                    return Fail($"{name} doesn't match the copy this DeepPurge build shipped with. Reinstall DeepPurge from a release download.");
                paths.Add(path);
            }

            if (load)
            {
                foreach (var path in paths)
                {
                    if (!NativeLibrary.TryLoad(path, out _))
                        return Fail($"{Path.GetFileName(path)} matched but could not be loaded.");
                }
            }

            return new(true, true, $"{DeepPurge.Core.Diagnostics.Plural.Of(paths.Count, "native DLL")} matched this build.");
        }
        catch (Exception ex)
        {
            return Fail($"Native DLL check failed: {ex.Message}");
        }
        finally
        {
            foreach (var handle in held) handle.Dispose();
        }
    }

    private static NativeLibraryCheck Fail(string message) => new(false, true, message);

    private static string LastError() => new Win32Exception(Marshal.GetLastWin32Error()).Message;

    private static SafeFileHandle Open(string path, FileShare share, uint flags)
        => CreateFileW(path, GenericRead, share, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);

    private static string Hash(SafeFileHandle handle)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long offset = 0;
        int read;
        while ((read = RandomAccess.Read(handle, buffer, offset)) > 0)
        {
            sha.AppendData(buffer, 0, read);
            offset += read;
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        FileShare shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDefaultDllDirectories(uint directoryFlags);
}
