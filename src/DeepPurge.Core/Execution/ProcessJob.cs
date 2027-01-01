using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DeepPurge.Core.Execution;

/// <summary>
/// A job object that follows every process an uninstaller starts. NSIS
/// uninstallers copy themselves to %TEMP%, start the copy and exit, so
/// waiting on the launched process alone ends before the real work does.
/// Children join their parent's job automatically, and Windows 8 and later
/// nest jobs, so this works even when DeepPurge itself runs inside one.
/// </summary>
public sealed class ProcessJob : IDisposable
{
    private const int JobObjectBasicAccountingInformation = 1;
    private readonly SafeFileHandle _handle;

    public ProcessJob()
    {
        var handle = CreateJobObjectW(IntPtr.Zero, null);
        if (handle == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObject failed.");
        _handle = new SafeFileHandle(handle, ownsHandle: true);
    }

    /// <summary>Creates a job, or returns null (logged) when Windows refuses one.</summary>
    public static ProcessJob? TryCreate()
    {
        try { return new ProcessJob(); }
        catch (Win32Exception ex)
        {
            Diagnostics.Log.Warn($"No job object for the uninstaller; only the launched process is waited on: {ex.Message}");
            return null;
        }
    }

    public bool TryAssign(Process process, out string reason)
    {
        try { return TryAssign(process.Handle, out reason); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            reason = ex.Message;
            return false;
        }
    }

    public bool TryAssign(IntPtr processHandle, out string reason)
    {
        if (AssignProcessToJobObject(_handle, processHandle))
        {
            reason = "";
            return true;
        }
        var error = Marshal.GetLastWin32Error();
        reason = $"AssignProcessToJobObject failed (Win32 {error}: {new Win32Exception(error).Message}).";
        return false;
    }

    /// <summary>Processes in the job that haven't exited yet.</summary>
    public int ActiveProcessCount
    {
        get
        {
            if (!QueryInformationJobObject(
                    _handle,
                    JobObjectBasicAccountingInformation,
                    out BasicAccountingInformation info,
                    (uint)Marshal.SizeOf<BasicAccountingInformation>(),
                    IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "QueryInformationJobObject failed.");
            return checked((int)info.ActiveProcesses);
        }
    }

    /// <summary>Waits until every process in the job has exited. False when the time ran out.</summary>
    public async Task<bool> WaitUntilEmptyAsync(TimeSpan timeout, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (ActiveProcessCount > 0)
        {
            if (clock.Elapsed >= timeout) return false;
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
        }
        return true;
    }

    /// <summary>Ends every process still in the job.</summary>
    public void Terminate()
    {
        if (!TerminateJobObject(_handle, 1))
            Diagnostics.Log.Warn($"TerminateJobObject failed (Win32 {Marshal.GetLastWin32Error()}).");
    }

    public void Dispose() => _handle.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicAccountingInformation
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(
        SafeFileHandle job,
        int infoClass,
        out BasicAccountingInformation info,
        uint length,
        IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
}
