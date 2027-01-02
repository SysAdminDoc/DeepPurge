using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace DeepPurge.Core.Safety;

/// <summary>One running program, identified by its image path and version resource.</summary>
public sealed record RunningProcessInfo(
    int ProcessId,
    string ImagePath,
    string ProductName,
    string CompanyName)
{
    public string Folder => Path.GetDirectoryName(ImagePath) ?? string.Empty;
    public string ExeName => Path.GetFileNameWithoutExtension(ImagePath);
    public string Label => string.IsNullOrWhiteSpace(ProductName) ? Path.GetFileName(ImagePath) : ProductName.Trim();
}

/// <summary>
/// The programs running right now, one entry per image path. Taken once per
/// leftover scan so a running app's install and data folders count as in use.
/// Processes under the Windows folder are left out: their files are protected
/// paths already.
/// </summary>
public static class RunningProcessSnapshot
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    public static IReadOnlyList<RunningProcessInfo> Capture()
    {
        var windows = Path.TrimEndingDirectorySeparator(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows)) + Path.DirectorySeparatorChar;
        var byPath = new Dictionary<string, RunningProcessInfo>(StringComparer.OrdinalIgnoreCase);
        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch { return Array.Empty<RunningProcessInfo>(); }

        foreach (var process in processes)
        {
            try
            {
                if (process.Id <= 4) continue;
                var image = ImagePathOf(process.Id);
                if (string.IsNullOrEmpty(image) ||
                    image.StartsWith(windows, StringComparison.OrdinalIgnoreCase) ||
                    byPath.ContainsKey(image))
                    continue;
                var (product, company) = VersionNamesOf(image);
                byPath[image] = new RunningProcessInfo(process.Id, image, product, company);
            }
            catch { /* exited or access denied between enumeration and query */ }
            finally { process.Dispose(); }
        }
        return byPath.Values.ToList();
    }

    private static string ImagePathOf(int processId)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero) return string.Empty;
        try
        {
            var buffer = new StringBuilder(1024);
            var size = buffer.Capacity;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString(0, size) : string.Empty;
        }
        finally { CloseHandle(handle); }
    }

    private static (string Product, string Company) VersionNamesOf(string image)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(image);
            return (info.ProductName ?? string.Empty, info.CompanyName ?? string.Empty);
        }
        catch { return (string.Empty, string.Empty); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "QueryFullProcessImageNameW")]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder exeName, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
