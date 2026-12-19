// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Agent.Core.Collectors;
using Aetheus.Agent.Core.Collectors.Zombies;
using Aetheus.Agent.Core.Services;

namespace Aetheus.Agent.Linux.Collectors;

public sealed class LinuxMetricsCollector : BaseMetricsCollector, IHostMemoryReader
{
    private readonly OomKillTracker _oomKills = new(
        () => ReadProcText("/proc/vmstat"),
        () => ReadProcText("/proc/sys/kernel/random/boot_id"),
        LinuxKernelLog.ReadRecords);
    private readonly Func<string, string[]> _readAllLines;
    private readonly AgentCgroupMemory _cgroup;
    private readonly MetricReadFailureLog _failures;
    private readonly ZombieProcessSampler _zombies;
    private long _previousIdle;
    private long _previousTotal;
    private bool _cpuInitialized;

    public LinuxMetricsCollector(ILogger<LinuxMetricsCollector> logger)
        : this(logger, File.ReadAllLines)
    {
    }

    /// <summary>The /proc reader is a parameter so a test can make a read fail.</summary>
    internal LinuxMetricsCollector(ILogger<LinuxMetricsCollector> logger, Func<string, string[]> readAllLines)
    {
        _readAllLines = readAllLines;
        _cgroup = new AgentCgroupMemory(readAllLines);
        _failures = new MetricReadFailureLog(logger);
        _zombies = new ZombieProcessSampler(logger);
    }

    protected override MetricReadFailureLog DiskReadFailures => _failures;

    // A /proc read that fails is absent (null), never 0 %: 0 is indistinguishable from a healthy idle
    // system and would be stored, charted and alerted on as a real reading (F-ENG-06, recette R-21).
    protected override double? GetCpuPercent()
    {
        try
        {
            var cpuLine = _readAllLines("/proc/stat")
                .First(l => l.StartsWith("cpu "));
            var (idle, total) = ParseCpuTimes(cpuLine);

            if (!_cpuInitialized)
            {
                // The first sample has no predecessor: there is no interval to measure yet, not a failure.
                _previousIdle = idle;
                _previousTotal = total;
                _cpuInitialized = true;
                return null;
            }

            var deltaTotal = total - _previousTotal;
            var deltaIdle = idle - _previousIdle;

            _previousIdle = idle;
            _previousTotal = total;

            if (deltaTotal <= 0) return null;
            return _failures.Succeeded("CPU percent", Math.Round((1.0 - (double)deltaIdle / deltaTotal) * 100, 1));
        }
        catch (Exception ex)
        {
            return _failures.Failed("CPU percent", "/proc/stat is unreadable", ex);
        }
    }

    /// <summary>
    /// Idle and total jiffies of a /proc/stat <c>cpu</c> line. Only user, nice, system, idle, iowait,
    /// irq, softirq and steal are summed: the kernel already counts guest and guest_nice inside user
    /// and nice, so adding them again overstates the busy share on a virtualization host.
    /// </summary>
    internal static (long Idle, long Total) ParseCpuTimes(string cpuLine)
    {
        var values = cpuLine.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
            .Take(8)
            .Select(long.Parse)
            .ToArray();
        var idle = values[3] + (values.Length > 4 ? values[4] : 0); // idle + iowait
        return (idle, values.Sum());
    }

    protected override double? GetMemoryUsedMb()
    {
        try
        {
            var memInfo = _readAllLines("/proc/meminfo");
            var total = ParseMemInfoLine(memInfo.First(l => l.StartsWith("MemTotal:")));
            var available = ParseMemInfoLine(memInfo.First(l => l.StartsWith("MemAvailable:")));
            return _failures.Succeeded("memory used", Math.Round((total - available) / 1024.0, 0));
        }
        catch (Exception ex)
        {
            return _failures.Failed("memory used", "/proc/meminfo is unreadable", ex);
        }
    }

    protected override double? GetMemoryTotalMb()
    {
        try
        {
            var memInfo = _readAllLines("/proc/meminfo");
            var total = ParseMemInfoLine(memInfo.First(l => l.StartsWith("MemTotal:")));
            return _failures.Succeeded("total memory", Math.Round(total / 1024.0, 0));
        }
        catch (Exception ex)
        {
            return _failures.Failed("total memory", "/proc/meminfo is unreadable", ex);
        }
    }

    /// <summary>The admission check before each task: MemTotal and MemAvailable of /proc/meminfo, with the
    /// agent's own cgroup limit and working set, or null when the file or one of the two lines is missing or
    /// malformed. An unreadable cgroup leaves the host reading alone.</summary>
    public HostMemorySnapshot? ReadMemory()
    {
        string[] memInfo;
        try
        {
            memInfo = _readAllLines("/proc/meminfo");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (MemInfoKiB(memInfo, "MemTotal:") is not { } totalKiB || MemInfoKiB(memInfo, "MemAvailable:") is not { } availableKiB)
            return null;
        var (limit, usage) = _cgroup.ReadUsage();
        return new HostMemorySnapshot(totalKiB * 1024, availableKiB * 1024, limit, usage);
    }

    // "MemTotal:       16384000 kB": null when the line is absent or its value is not a whole number of kB.
    private static long? MemInfoKiB(string[] memInfo, string key)
    {
        var line = memInfo.FirstOrDefault(l => l.StartsWith(key, StringComparison.Ordinal));
        var parts = line?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts is [_, var value, ..]
            && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var kib)
            && kib <= long.MaxValue / 1024
                ? kib
                : null;
    }

    protected override OomKillReportDto? GetOomKills() => _oomKills.Read();

    protected override ZombieProcessReportDto? GetZombieProcesses() => _zombies.Sample();

    // Null when unreadable: the OOM report is then unknown, never "no kill".
    private static string? ReadProcText(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Every real mounted filesystem (a separate /var, /srv, /opt, /data or /boot included), never a
    // pseudo filesystem or a container layer (audit 2026-12-06 L-3).
    protected override bool ShouldIncludeDrive(DriveInfo drive) =>
        LinuxDriveFilter.IsReported(drive.Name, drive.DriveType, drive.DriveFormat);

    protected override string? GetDeviceKey(string mountPoint) => LinuxMountInfo.DeviceKeyOf(mountPoint);

    protected override InodeUsage? GetInodeUsage(string mountPoint) => LinuxStatvfs.Read(mountPoint);

    private static double ParseMemInfoLine(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return double.Parse(parts[1]); // value in kB
    }
}
