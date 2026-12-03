using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SqlXmlAnalyzer.UiTests;

/// <summary>Kill-on-close job contains only our worker and its children, including the application's crash helper.</summary>
public sealed class OwnedProcess : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] private struct BasicLimits
    { public long PerProcessTime, PerJobTime; public uint Flags; public nuint MinWorkingSet, MaxWorkingSet; public uint ActiveProcessLimit; public nuint Affinity; public uint Priority, Scheduling; }
    [StructLayout(LayoutKind.Sequential)] private struct IoCounters
    { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
    [StructLayout(LayoutKind.Sequential)] private struct ExtendedLimits
    { public BasicLimits Basic; public IoCounters Io; public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateJobObject(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(nint job, int infoClass, ref ExtendedLimits info, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AssignProcessToJobObject(nint job, nint process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool IsProcessInJob(nint process, nint job, out bool result);
    private nint _job;

    public OwnedProcess(Process process)
    {
        _job = CreateJobObject(0, null);
        if (_job == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        var limits = new ExtendedLimits { Basic = new() { Flags = 0x2000 } };
        if (!SetInformationJobObject(_job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()) || !AssignProcessToJobObject(_job, process.Handle))
        { int error = Marshal.GetLastWin32Error(); Dispose(); throw new Win32Exception(error, "Cannot contain worker in owned process job; no app launch authorized by worker gate"); }
    }

    public void Dispose()
    {
        if (_job == 0) return;
        NativeDesktop.CloseHandle(_job);
        _job = 0;
    }

    public bool Contains(int processId)
    {
        if (_job == 0) throw new ObjectDisposedException(nameof(OwnedProcess));
        using var process = Process.GetProcessById(processId);
        if (!IsProcessInJob(process.Handle, _job, out bool result)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return result;
    }
}
