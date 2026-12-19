// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Collectors;
using Aetheus.Agent.Linux.Collectors;

namespace Aetheus.Agent.Core.Tests;

/// <summary>Audit 2026-12-06 L-3: the Linux agent reports every real mounted filesystem (a separate /var,
/// /srv, /opt, /data or /boot included) and none of the pseudo filesystems or container layers. Each table
/// is a /proc/mounts excerpt (device, mount point, type) of the kind of host it names; the filter runs, then
/// DiskSelector keeps one entry per device, as in BaseMetricsCollector.GetDisks.</summary>
public sealed class LinuxDriveFilterTests
{
    private const string VpsWithSeparatePartitions = """
        /dev/vda1 / ext4 rw,relatime 0 0
        /dev/vda2 /boot ext4 rw,relatime 0 0
        /dev/vda15 /boot/efi vfat rw,relatime 0 0
        /dev/vdb1 /var ext4 rw,relatime 0 0
        /dev/vdb1 /var/lib/postgresql ext4 rw,relatime 0 0
        /dev/vdc1 /srv xfs rw,relatime 0 0
        /dev/mapper/vg0-data /data ext4 rw,relatime 0 0
        /dev/vdd1 /opt ext4 rw,relatime 0 0
        /dev/vda1 /home ext4 rw,relatime 0 0
        proc /proc proc rw,nosuid,nodev,noexec,relatime 0 0
        sysfs /sys sysfs rw,nosuid,nodev,noexec,relatime 0 0
        udev /dev devtmpfs rw,nosuid,relatime 0 0
        devpts /dev/pts devpts rw,nosuid,noexec,relatime 0 0
        tmpfs /dev/shm tmpfs rw,nosuid,nodev 0 0
        tmpfs /run tmpfs rw,nosuid,nodev,noexec,relatime 0 0
        tmpfs /run/lock tmpfs rw,nosuid,nodev,noexec,relatime 0 0
        tmpfs /run/user/1000 tmpfs rw,nosuid,nodev,relatime 0 0
        cgroup2 /sys/fs/cgroup cgroup2 rw,nosuid,nodev,noexec,relatime 0 0
        systemd-1 /proc/sys/fs/binfmt_misc autofs rw,relatime 0 0
        mqueue /dev/mqueue mqueue rw,nosuid,nodev,noexec,relatime 0 0
        """;

    private const string DockerAndKubernetesHost = """
        /dev/sda1 / ext4 rw,relatime 0 0
        /dev/sdb1 /var/lib/docker ext4 rw,relatime 0 0
        overlay /var/lib/docker/overlay2/3f1c9e0a7d/merged overlay rw,relatime,lowerdir=/var/lib/docker/overlay2/l/A 0 0
        overlay /var/lib/docker/overlay2/8b2d4f6a1e/merged overlay rw,relatime,lowerdir=/var/lib/docker/overlay2/l/B 0 0
        shm /var/lib/docker/containers/3f1c9e0a7d/mounts/shm tmpfs rw,nosuid,nodev,noexec,relatime,size=65536k 0 0
        nsfs /run/docker/netns/1a2b3c4d nsfs rw 0 0
        overlay /run/containerd/io.containerd.runtime.v2.task/k8s.io/9c8e7d/rootfs overlay rw,relatime 0 0
        shm /run/containerd/io.containerd.grpc.v1.cri/sandboxes/9c8e7d/shm tmpfs rw,nosuid,nodev,noexec 0 0
        /dev/sda1 /var/lib/kubelet/pods/0d5e/volumes/kubernetes.io~empty-dir/cache ext4 rw,relatime 0 0
        tmpfs /var/lib/kubelet/pods/0d5e/volumes/kubernetes.io~projected/token tmpfs rw,relatime 0 0
        overlay /var/lib/containers/storage/overlay/7e6f/merged overlay rw,relatime 0 0
        tmpfs /run tmpfs rw,nosuid,nodev,noexec,relatime 0 0
        proc /proc proc rw,nosuid,nodev,noexec,relatime 0 0
        """;

    private const string SnapDesktopHost = """
        /dev/nvme0n1p2 / ext4 rw,relatime 0 0
        /dev/nvme0n1p1 /boot/efi vfat rw,relatime 0 0
        /dev/loop0 /snap/core22/1380 squashfs ro,nodev,relatime 0 0
        /dev/loop1 /snap/lxd/27037 squashfs ro,nodev,relatime 0 0
        snapfuse /snap/firefox/4173 fuse.snapfuse ro,nodev,relatime 0 0
        lxcfs /var/lib/lxcfs fuse.lxcfs rw,nosuid,nodev,relatime 0 0
        tmpfs /run/snapd/ns tmpfs rw,nosuid,nodev,noexec,relatime 0 0
        nsfs /run/snapd/ns/lxd.mnt nsfs rw 0 0
        gvfsd-fuse /run/user/1000/gvfs fuse.gvfsd-fuse rw,nosuid,nodev,relatime 0 0
        portal /run/user/1000/doc fuse.portal rw,nosuid,nodev,relatime 0 0
        /dev/sdc1 /run/media/alice/BACKUP exfat rw,nosuid,nodev,relatime 0 0
        /dev/sdd1 /media/archive ext4 rw,relatime 0 0
        efivarfs /sys/firmware/efi/efivars efivarfs rw,nosuid,nodev,noexec,relatime 0 0
        """;

    // /proc/mounts lines to the disks the collector reports: filter, then one entry per device. The drive
    // type is Fixed for every row so the decision rests on the type and the mount point alone.
    private static List<string> ReportedDisks(string mountTable) =>
        DiskSelector.Select(
                mountTable.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(line => line.Split(' '))
                    .Where(fields => LinuxDriveFilter.IsReported(fields[1], DriveType.Fixed, fields[2]))
                    .Select(fields => new DiskCandidate(
                        new DiskInfoDto { MountPoint = fields[1], UsedGb = 1, TotalGb = 10, DeviceId = fields[0] },
                        fields[2])))
            .Select(disk => disk.MountPoint)
            .Order(StringComparer.Ordinal)
            .ToList();

    [Fact]
    public void Vps_ReportsItsSeparateVarSrvOptDataAndBootPartitions()
    {
        Assert.Equal(["/", "/boot", "/boot/efi", "/data", "/opt", "/srv", "/var"], ReportedDisks(VpsWithSeparatePartitions));
    }

    [Fact]
    public void DockerHost_ReportsTheContainerStorePartition_NeverTheContainerLayers()
    {
        Assert.Equal(["/", "/var/lib/docker"], ReportedDisks(DockerAndKubernetesHost));
    }

    [Fact]
    public void SnapDesktopHost_ReportsRealDisks_NeverSnapImagesOrFuseViews()
    {
        Assert.Equal(["/", "/boot/efi", "/media/archive", "/run/media/alice/BACKUP"], ReportedDisks(SnapDesktopHost));
    }

    [Fact]
    public void AnOverlayRoot_IsKept_ForAnAgentRunningInAContainer()
    {
        Assert.True(LinuxDriveFilter.IsReported("/", DriveType.Unknown, "overlay"));
        Assert.False(LinuxDriveFilter.IsReported("/srv/app", DriveType.Unknown, "overlay"));
    }

    [Theory]
    [InlineData(DriveType.Ram)]
    [InlineData(DriveType.NoRootDirectory)]
    public void ADriveTheRuntimeClassesAsMemoryOrRootless_IsNeverReported(DriveType driveType)
    {
        Assert.False(LinuxDriveFilter.IsReported("/data", driveType, "ext4"));
    }

    [Theory]
    [InlineData(DriveType.Fixed, "nfs4")]
    [InlineData(DriveType.Network, "cifs")]
    [InlineData(DriveType.Unknown, "zfs")]
    [InlineData(DriveType.Fixed, "btrfs")]
    public void ARealFilesystemOfAnyKind_IsReported(DriveType driveType, string fileSystem)
    {
        Assert.True(LinuxDriveFilter.IsReported("/data", driveType, fileSystem));
    }
}
