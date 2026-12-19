// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Agent.Core.Collectors;

public abstract class BaseMetricsCollector : IMetricsCollector
{
    public ServerHeartbeatDto Collect()
    {
        return new ServerHeartbeatDto
        {
            CpuPercent = GetCpuPercent(),
            MemoryUsedMb = GetMemoryUsedMb(),
            MemoryTotalMb = GetMemoryTotalMb(),
            Disks = GetDisks(),
            Services = [],
            OomKills = GetOomKills(),
            ZombieProcesses = GetZombieProcesses()
        };
    }

    /// <summary>CPU use in percent, or null when it cannot be read (or has no previous sample yet): never 0 for a failed reading.</summary>
    protected abstract double? GetCpuPercent();

    /// <summary>Memory in use in Mo, or null when it cannot be read: never 0 for a failed reading.</summary>
    protected abstract double? GetMemoryUsedMb();

    /// <summary>Installed memory in Mo, or null when it cannot be read: never 0 for a failed reading.</summary>
    protected abstract double? GetMemoryTotalMb();

    /// <summary>
    /// Out-of-memory kills since boot, or null when the platform has no such counter (the default,
    /// Windows): the backend then stays silent rather than reading "no kill".
    /// </summary>
    protected virtual OomKillReportDto? GetOomKills() => null;

    /// <summary>
    /// O-37: the zombie processes unreaped for at least a minute, or null when the platform has no <c>/proc</c> to read
    /// (the default, Windows): unknown, never "no zombie".
    /// </summary>
    protected virtual ZombieProcessReportDto? GetZombieProcesses() => null;

    /// <summary>
    /// Where an unreadable drive list or drive is said, once per outage: the heartbeat then carries no
    /// such disk, which the backend stores as an absent disk figure, never as a 0 Go disk.
    /// </summary>
    protected abstract MetricReadFailureLog DiskReadFailures { get; }

    protected List<DiskInfoDto> GetDisks()
    {
        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiskReadFailures.Failed(DriveListMetric, "the list of drives is unreadable", ex);
            return [];
        }
        DiskReadFailures.Succeeded(DriveListMetric, null);

        var candidates = new List<DiskCandidate>();
        foreach (var drive in drives)
        {
            try
            {
                if (!drive.IsReady || !ShouldIncludeDrive(drive))
                    continue;

                var totalGb = Math.Round(drive.TotalSize / 1073741824.0, 1);
                if (totalGb <= 0)
                    continue;

                var inodes = GetInodeUsage(drive.Name);
                var deviceKey = GetDeviceKey(drive.Name);
                candidates.Add(new DiskCandidate(
                    new DiskInfoDto
                    {
                        MountPoint = drive.Name,
                        UsedGb = Math.Round((drive.TotalSize - drive.AvailableFreeSpace) / 1073741824.0, 1),
                        TotalGb = totalGb,
                        InodesTotal = inodes?.Total,
                        InodesUsed = inodes?.Used,
                        DeviceId = deviceKey
                    },
                    drive.DriveFormat));
                DiskReadFailures.Succeeded(DriveMetric(drive.Name), null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Disconnected, locked or denied: the drive is left out of this heartbeat, said once per outage.
                DiskReadFailures.Failed(DriveMetric(drive.Name), "the drive is disconnected, locked or denied", ex);
            }
        }
        // One entry per device and no pseudo filesystem: the sum of the report is then the real capacity.
        return DiskSelector.Select(candidates);
    }

    private const string DriveListMetric = "disks";

    private static string DriveMetric(string mountPoint) => $"drive {mountPoint}";

    protected virtual bool ShouldIncludeDrive(DriveInfo drive) => true;

    /// <summary>
    /// Identity of the device behind the filesystem mounted at <paramref name="mountPoint"/>: two
    /// mounts with the same key are the same storage seen twice (bind mount, subvolume) and count once.
    /// Null when the platform cannot tell (the default): the mount then counts on its own.
    /// </summary>
    protected virtual string? GetDeviceKey(string mountPoint) => null;

    /// <summary>
    /// Inode counts of the filesystem mounted at <paramref name="mountPoint"/>, or null when the
    /// platform has no inode table to read (the default): the backend then shows it as unknown.
    /// </summary>
    protected virtual InodeUsage? GetInodeUsage(string mountPoint) => null;
}
