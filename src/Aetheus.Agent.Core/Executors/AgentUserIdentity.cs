// SPDX-License-Identifier: EUPL-1.2
using System.Runtime.InteropServices;

namespace Aetheus.Agent.Core.Executors;

/// <summary>
/// S-TECH-72: the identity passed to <c>docker run --user</c> by the toolchain containers and the OpenGrep sandbox so
/// they never run as root. A Linux agent gives its real uid/gid, so the container's output is owned by the agent; a
/// Windows agent has no uid (libc is absent there) and gives the fixed non-root
/// <see cref="WindowsContainerUid"/>:<see cref="WindowsContainerGid"/> to the Linux engine of Docker Desktop (ADR-065).
/// </summary>
internal static class AgentUserIdentity
{
    /// <summary>The non-root uid a container started by a Windows agent runs as.</summary>
    internal const uint WindowsContainerUid = 65532;

    /// <summary>The non-root gid a container started by a Windows agent runs as.</summary>
    internal const uint WindowsContainerGid = 65532;

    internal static uint Uid => getuid();

    internal static uint Gid => getgid();

    /// <summary>The <c>uid:gid</c> value of <c>docker run --user</c> on this kind of host: the fixed Windows identity
    /// on a Windows host (libc is not called), the agent's own identity otherwise.</summary>
    internal static string ContainerUser(bool isWindowsHost) =>
        isWindowsHost ? $"{WindowsContainerUid}:{WindowsContainerGid}" : $"{Uid}:{Gid}";

    // SafeDirectories satisfies CA5392. On Linux the loader only reads the AssemblyDirectory flag, which this
    // value leaves out: libc is no longer looked for in the application directory first and still resolves
    // through the system loader as before (the published agent ships no libc of its own).
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", SetLastError = false)]
    private static extern uint getuid();

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", SetLastError = false)]
    private static extern uint getgid();
}
