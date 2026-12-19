// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Agent.Linux.Collectors;

/// <summary>
/// Which Linux mounts the metrics collector reports as disks: every real mounted filesystem, wherever it
/// is mounted (<c>/var</c>, <c>/srv</c>, <c>/opt</c>, <c>/data</c>, <c>/boot</c>...), and none of the
/// mounts that are not storage of their own. The memory and kernel filesystems (tmpfs, proc, sysfs,
/// squashfs...) are dropped by DiskSelector (Aetheus.Agent.Core), which then keeps one entry per device.
/// Pure (no file system access) so a mount table of any host can be checked on any platform.
/// </summary>
internal static class LinuxDriveFilter
{
    // Filesystems that are not capacity the operator fills, beyond the ones DiskSelector already drops:
    // container layers (one per container, all on the disk that holds the container store) and the FUSE
    // views of the kernel or of a desktop session.
    private static readonly HashSet<string> NotStorage = new(StringComparer.OrdinalIgnoreCase)
    {
        "overlay", "aufs", "fuse-overlayfs", "fuse.fuse-overlayfs", "fuse.lxcfs", "fuse.snapfuse",
        "fuse.gvfsd-fuse", "fuse.portal", "fuse.squashfuse"
    };

    // Subtrees where the container engines mount the root of each container and their own state. The
    // store itself may be a partition of its own (/var/lib/docker mounted alone): only what is mounted
    // below it is excluded, never the store's own mount point.
    private static readonly string[] ContainerSubtrees =
    [
        "/var/lib/docker/", "/var/lib/containerd/", "/var/lib/containers/", "/var/lib/kubelet/pods/",
        "/run/containerd/", "/run/docker/", "/run/containers/", "/run/netns/", "/run/snapd/ns/"
    ];

    // Kernel trees: nothing below them is storage, whatever type a mount there reports.
    private static readonly string[] KernelSubtrees = ["/proc", "/sys", "/dev"];

    /// <summary>True when the filesystem mounted at <paramref name="mountPoint"/> is reported as a disk.
    /// <paramref name="fileSystem"/> is the type field of /proc/mounts (<see cref="DriveInfo.DriveFormat"/>).
    /// An overlay root ("/") is kept: it is the only view of storage an agent running in a container has.</summary>
    internal static bool IsReported(string mountPoint, DriveType driveType, string? fileSystem)
    {
        ArgumentNullException.ThrowIfNull(mountPoint);
        if (driveType is DriveType.Ram or DriveType.NoRootDirectory) return false;
        if (KernelSubtrees.Any(root => IsAtOrBelow(mountPoint, root))) return false;
        if (ContainerSubtrees.Any(prefix => mountPoint.StartsWith(prefix, StringComparison.Ordinal))) return false;
        return mountPoint == "/" || fileSystem is null || !NotStorage.Contains(fileSystem);
    }

    private static bool IsAtOrBelow(string mountPoint, string root) =>
        mountPoint == root || mountPoint.StartsWith(root + "/", StringComparison.Ordinal);
}
