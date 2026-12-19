// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Agent.Core.Services;

/// <summary>The host's physical memory at one instant, in bytes. <c>Available</c> is what the kernel can hand out
/// without swapping (Linux MemAvailable, Windows ullAvailPhys). On Linux the agent's own cgroup v2 is read too:
/// <c>CgroupLimitBytes</c> is its <c>memory.max</c> (null when it is <c>max</c> or unreadable) and
/// <c>CgroupUsageBytes</c> its working set (<c>memory.current</c> less the reclaimable <c>inactive_file</c> of
/// <c>memory.stat</c>), because a step cannot use more than the unit's MemoryMax however free the host is.</summary>
public sealed record HostMemorySnapshot(
    long TotalBytes, long AvailableBytes, long? CgroupLimitBytes = null, long? CgroupUsageBytes = null);

/// <summary>Reads the host's memory for the admission check run before each task starts.</summary>
public interface IHostMemoryReader
{
    /// <summary>The current reading, or null when the platform source cannot be read.</summary>
    HostMemorySnapshot? ReadMemory();
}
