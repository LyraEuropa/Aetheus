// SPDX-License-Identifier: EUPL-1.2
using System.Runtime.InteropServices;
using Aetheus.Agent.Core.Collectors;
using Aetheus.Agent.Core.Services;

namespace Aetheus.Agent.Windows.Collectors;

public sealed class WindowsMetricsCollector(ILogger<WindowsMetricsCollector> logger) : BaseMetricsCollector, IHostMemoryReader
{
    // A reading that fails is absent (null), never 0: 0 would be stored, charted and alerted on as a
    // real reading (recette R-21). The failure is logged once per outage, not at every heartbeat.
    private readonly MetricReadFailureLog _failures = new(logger);

    // GetSystemTimes replaces the previous Process.GetProcesses() sweep, which cost O(number
    // of processes) and leaked process handles on every heartbeat.
    private ulong _previousIdle;
    private ulong _previousKernel;
    private ulong _previousUser;
    private bool _cpuInitialized;

    protected override MetricReadFailureLog DiskReadFailures => _failures;

    protected override double? GetCpuPercent()
    {
        try
        {
            if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
                return _failures.Failed("CPU percent", "GetSystemTimes failed");

            var idle = ToUInt64(idleFt);
            var kernel = ToUInt64(kernelFt);
            var user = ToUInt64(userFt);

            if (!_cpuInitialized)
            {
                // The first sample has no predecessor: there is no interval to measure yet, not a failure.
                (_previousIdle, _previousKernel, _previousUser) = (idle, kernel, user);
                _cpuInitialized = true;
                return null;
            }

            var idleDelta = idle - _previousIdle;
            // Kernel time includes idle time, so kernel+user is the total.
            var totalDelta = (kernel - _previousKernel) + (user - _previousUser);
            (_previousIdle, _previousKernel, _previousUser) = (idle, kernel, user);

            if (totalDelta == 0) return null;
            var result = Math.Round((1.0 - (double)idleDelta / totalDelta) * 100, 1);
            return _failures.Succeeded("CPU percent", Math.Clamp(result, 0, 100));
        }
        catch (Exception ex)
        {
            return _failures.Failed("CPU percent", "the processor times are unreadable", ex);
        }
    }

    private static ulong ToUInt64(System.Runtime.InteropServices.ComTypes.FILETIME ft) =>
        ((ulong)(uint)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;

    protected override double? GetMemoryUsedMb()
    {
        try
        {
            var memoryStatus = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref memoryStatus))
                return _failures.Succeeded("memory used", Math.Round((memoryStatus.TotalPhysical - memoryStatus.AvailablePhysical) / 1024.0 / 1024.0, 0));
            return _failures.Failed("memory used", "GlobalMemoryStatusEx failed");
        }
        catch (Exception ex)
        {
            return _failures.Failed("memory used", "the memory status is unreadable", ex);
        }
    }

    protected override double? GetMemoryTotalMb()
    {
        try
        {
            var memoryStatus = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref memoryStatus))
                return _failures.Succeeded("total memory", Math.Round(memoryStatus.TotalPhysical / 1024.0 / 1024.0, 0));
            return _failures.Failed("total memory", "GlobalMemoryStatusEx failed");
        }
        catch (Exception ex)
        {
            return _failures.Failed("total memory", "the memory status is unreadable", ex);
        }
    }

    /// <summary>The admission check before each task: total and available physical memory.</summary>
    public HostMemorySnapshot? ReadMemory()
    {
        var memoryStatus = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref memoryStatus)
            ? new HostMemorySnapshot(checked((long)memoryStatus.TotalPhysical), checked((long)memoryStatus.AvailablePhysical))
            : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(
        out System.Runtime.InteropServices.ComTypes.FILETIME lpIdleTime,
        out System.Runtime.InteropServices.ComTypes.FILETIME lpKernelTime,
        out System.Runtime.InteropServices.ComTypes.FILETIME lpUserTime);
}
