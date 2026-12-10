using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PokeQuad.Resources;

/// <summary>Read-only counters obtained with PROCESS_QUERY_LIMITED_INFORMATION.</summary>
public sealed class Win32ProcessCounterReader : IProcessCounterReader
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    public static int SystemLogicalProcessorCount
    {
        get
        {
            uint count = GetActiveProcessorCount(ushort.MaxValue);
            return count is > 0 and <= int.MaxValue ? (int)count : Environment.ProcessorCount;
        }
    }

    public ProcessCounters? TryRead(int processId)
    {
        using SafeProcessHandle handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (handle.IsInvalid) return null;

        // An older implementation may accept the larger buffer and write only the EX prefix.
        var extended = new ProcessMemoryCountersEx2
        {
            Counters = new() { Size = (uint)Marshal.SizeOf<ProcessMemoryCountersEx2>(), PrivateUsage = UIntPtr.MaxValue },
            PrivateWorkingSetSize = UIntPtr.MaxValue
        };
        var basic = new ProcessMemoryCountersEx
        {
            Size = (uint)Marshal.SizeOf<ProcessMemoryCountersEx>(), PrivateUsage = UIntPtr.MaxValue
        };
        var memory = ReadMemory(
            () => K32GetProcessMemoryInfo(handle, ref extended, extended.Counters.Size)
                ? (Bytes(extended.Counters.PrivateUsage), Bytes(extended.PrivateWorkingSetSize)) : null,
            () => K32GetProcessMemoryInfo(handle, ref basic, basic.Size) ? Bytes(basic.PrivateUsage) : null);

        if (!GetProcessTimes(handle, out long creation, out long exit, out long kernel, out long user) || exit != 0)
            return null;

        return new ProcessCounters(memory.Commit, memory.WorkingSet, creation, TimeSpan.FromTicks(kernel + user));
    }

    internal static (long? Commit, long? WorkingSet) ReadMemory(
        Func<(long? Commit, long? WorkingSet)?> extended, Func<long?> basic) =>
        extended() ?? (basic(), null);

    private static long? Bytes(UIntPtr value) => value != UIntPtr.MaxValue && value.ToUInt64() <= long.MaxValue
        ? (long)value.ToUInt64() : null;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx
    {
        public uint Size;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivateUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx2
    {
        public ProcessMemoryCountersEx Counters;
        public UIntPtr PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetActiveProcessorCount(ushort groupNumber);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool K32GetProcessMemoryInfo(SafeProcessHandle process, ref ProcessMemoryCountersEx2 counters, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool K32GetProcessMemoryInfo(SafeProcessHandle process, ref ProcessMemoryCountersEx counters, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
}

public sealed class Win32SystemMemoryReader : ISystemMemoryReader, IDisposable
{
    private const int LowMemoryResourceNotification = 0;
    private readonly SafeWaitHandle _lowMemory = CreateMemoryResourceNotification(LowMemoryResourceNotification);

    public SystemMemoryInfo? TryRead()
    {
        var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        bool physical = GlobalMemoryStatusEx(ref status) && status.ullTotalPhys is > 0 and <= long.MaxValue
            && status.ullAvailPhys <= status.ullTotalPhys && status.dwMemoryLoad <= 100;

        var performance = new PerformanceInformation { Size = (uint)Marshal.SizeOf<PerformanceInformation>() };
        bool commit = K32GetPerformanceInfo(ref performance, performance.Size)
            && performance.PageSize.ToUInt64() > 0 && performance.CommitLimit.ToUInt64() > 0;
        long charge = 0, limit = 0;
        if (commit)
        {
            ulong pageSize = performance.PageSize.ToUInt64();
            ulong chargePages = performance.CommitTotal.ToUInt64();
            ulong limitPages = performance.CommitLimit.ToUInt64();
            commit = chargePages <= long.MaxValue / pageSize && limitPages <= long.MaxValue / pageSize;
            if (commit)
            {
                charge = (long)(chargePages * pageSize);
                limit = (long)(limitPages * pageSize);
            }
        }

        bool low = false, lowAvailable = false;
        try
        {
            lowAvailable = !_lowMemory.IsInvalid && QueryMemoryResourceNotification(_lowMemory, out low);
        }
        catch (ObjectDisposedException) { /* Window closed between native reads. */ }

        return physical || commit || lowAvailable
            ? new SystemMemoryInfo(physical ? (long)status.ullTotalPhys : 0, physical ? (long)status.ullAvailPhys : 0,
                charge, limit, physical ? (int)status.dwMemoryLoad : 0, lowAvailable && low, physical, commit, lowAvailable)
            : null;
    }

    public void Dispose() => _lowMemory.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        public uint Size;
        public UIntPtr CommitTotal;
        public UIntPtr CommitLimit;
        public UIntPtr CommitPeak;
        public UIntPtr PhysicalTotal;
        public UIntPtr PhysicalAvailable;
        public UIntPtr SystemCache;
        public UIntPtr KernelTotal;
        public UIntPtr KernelPaged;
        public UIntPtr KernelNonpaged;
        public UIntPtr PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool K32GetPerformanceInfo(ref PerformanceInformation buffer, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeWaitHandle CreateMemoryResourceNotification(int type);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryMemoryResourceNotification(SafeWaitHandle handle, out bool state);
}

/// <summary>
/// Read-only Toolhelp32 process snapshot, filtered inside the reader to WebView2 runtime processes
/// (<c>msedgewebview2.exe</c>). No process handle is opened and no other process's identity leaves this method.
/// Runs on the sampler's worker thread, never on the UI thread.
/// </summary>
public sealed class Win32ProcessTreeReader : IProcessTreeReader
{
    private const uint SnapProcess = 0x00000002;
    internal const string WebView2Image = "msedgewebview2.exe";

    public IReadOnlyList<ProcessTreeEntry>? TryReadTree()
    {
        using SafeFileHandle snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot.IsInvalid) return null;
        var entries = new List<ProcessTreeEntry>();
        var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
        for (bool ok = Process32FirstW(snapshot, ref entry); ok; ok = Process32NextW(snapshot, ref entry))
        {
            if (string.Equals(entry.ExeFile, WebView2Image, StringComparison.OrdinalIgnoreCase) && entry.ProcessId is > 0 and <= int.MaxValue)
                entries.Add(new((int)entry.ProcessId, entry.ParentProcessId <= int.MaxValue ? (int)entry.ParentProcessId : 0));
        }
        return Marshal.GetLastWin32Error() == 18 /* ERROR_NO_MORE_FILES */ ? entries : null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public UIntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry32 entry);
}
