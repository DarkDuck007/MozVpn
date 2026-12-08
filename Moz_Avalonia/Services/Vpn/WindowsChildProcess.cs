using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

namespace Moz_Avalonia.Services.Vpn;

/// <summary>
/// Lifetime management for helper processes (sing-box) on Windows.
/// <list type="bullet">
/// <item>Every helper is placed in a kill-on-close Job Object, so it dies with MozVPN even if MozVPN crashes.
/// An orphaned TUN sing-box would otherwise keep all routes pointing at a dead SOCKS port.</item>
/// <item>Helpers start in their own process group and are stopped with CTRL_BREAK sent to that group only.
/// Sending CTRL_C to group 0 (the old approach) also hit MozVPN itself and killed it with STATUS_CONTROL_C_EXIT.</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
public static class WindowsChildProcess
{
    private const uint CTRL_BREAK_EVENT = 1;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    private static readonly object ConsoleGate = new();
    private static readonly Lazy<nint> Job = new(CreateKillOnCloseJob, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Call before Process.Start: puts the helper in its own process group so CTRL_BREAK can target it alone.</summary>
    public static void Prepare(ProcessStartInfo startInfo)
    {
        startInfo.CreateNewProcessGroup = true;
        // Never hand the helper MozVPN's own standard handles (a GUI process may hold none, or stale ones).
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
    }

    /// <summary>Call right after Process.Start: ties the helper's lifetime to this process.</summary>
    public static void TieLifetimeToCurrentProcess(Process process)
    {
        try
        {
            nint job = Job.Value;
            if (job == 0) return;
            if (!AssignProcessToJobObject(job, process.Handle))
                MozUtil.Logger.Log($"[WinProc] AssignProcessToJobObject failed for pid {process.Id}: {new Win32Exception().Message}");
        }
        catch (Exception ex)
        {
            MozUtil.Logger.Log($"[WinProc] Could not tie pid {process.Id} to MozVPN's lifetime: {ex.Message}");
        }
    }

    /// <summary>
    /// Asks the helper to shut down cleanly (sing-box restores routes and DNS on interrupt), then kills it if it
    /// has not exited within <paramref name="gracePeriod"/>. Returns true if it exited gracefully.
    /// </summary>
    public static async Task<bool> StopAsync(Process process, TimeSpan gracePeriod)
    {
        if (process.HasExited) return true;

        if (TrySendCtrlBreak(process.Id))
        {
            using var cts = new CancellationTokenSource(gracePeriod);
            try
            {
                await process.WaitForExitAsync(cts.Token);
                return true;
            }
            catch (OperationCanceledException) { }
        }

        if (!process.HasExited)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            using var killCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await process.WaitForExitAsync(killCts.Token); } catch (OperationCanceledException) { }
        }
        return false;
    }

    private static bool TrySendCtrlBreak(int pid)
    {
        // AttachConsole is process-wide state: serialize so concurrent stops (TUN + VoM) cannot interleave.
        lock (ConsoleGate)
        {
            try
            {
                // A GUI process normally has no console. If one is attached (e.g. started from a terminal), leave it
                // alone and fall back to kill rather than detaching the user's console.
                if (GetConsoleWindow() != 0)
                    return false;

                // A GUI process launched from Explorer has NULL standard handles. AttachConsole fills them in with the
                // helper's console handles and FreeConsole closes those, leaving stdin/stdout/stderr dangling: the next
                // Process.Start then failed with "The handle is invalid" (tunnel could not be started again after a
                // stop) and Console writes threw. Save and restore them around the attach.
                nint stdIn = GetStdHandle(STD_INPUT_HANDLE);
                nint stdOut = GetStdHandle(STD_OUTPUT_HANDLE);
                nint stdErr = GetStdHandle(STD_ERROR_HANDLE);
                if (!AttachConsole((uint)pid))
                    return false;
                try
                {
                    // Group id == helper pid because it was started with CreateNewProcessGroup; MozVPN is not in it.
                    return GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT, (uint)pid);
                }
                finally
                {
                    FreeConsole();
                    SetStdHandle(STD_INPUT_HANDLE, stdIn);
                    SetStdHandle(STD_OUTPUT_HANDLE, stdOut);
                    SetStdHandle(STD_ERROR_HANDLE, stdErr);
                }
            }
            catch (Exception ex)
            {
                MozUtil.Logger.Log($"[WinProc] CTRL_BREAK to pid {pid} failed: {ex.Message}");
                return false;
            }
        }
    }

    private static nint CreateKillOnCloseJob()
    {
        nint job = CreateJobObject(0, null);
        if (job == 0)
        {
            MozUtil.Logger.Log($"[WinProc] CreateJobObject failed: {new Win32Exception().Message}");
            return 0;
        }

        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        nint ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ptr, (uint)size))
            {
                MozUtil.Logger.Log($"[WinProc] SetInformationJobObject failed: {new Win32Exception().Message}");
                CloseHandle(job);
                return 0;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }

        // Intentionally never closed: the handle closes when MozVPN exits (normally or by crash), killing the helpers.
        return job;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateJobObject(nint lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(nint hJob, int infoClass, nint lpInfo, uint cbInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(nint hJob, nint hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll")]
    private static extern nint GetConsoleWindow();

    private const int STD_INPUT_HANDLE = -10;
    private const int STD_OUTPUT_HANDLE = -11;
    private const int STD_ERROR_HANDLE = -12;

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetStdHandle(int nStdHandle, nint hHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GenerateConsoleCtrlEvent(uint dwCtrlEvent, uint dwProcessGroupId);
}
