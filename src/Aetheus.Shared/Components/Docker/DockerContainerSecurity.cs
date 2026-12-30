// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Shared.Components.Docker;

/// <summary>Container settings that give a container a way out to the host (PLAN-010 lot 1).</summary>
[Flags]
public enum DockerContainerRisks
{
    None = 0,
    /// <summary><c>HostConfig.Privileged</c>: every device and capability of the host.</summary>
    Privileged = 1,
    /// <summary>The host Docker socket (or its directory) is bind-mounted: root on the host.</summary>
    DockerSocket = 2,
    /// <summary><c>PidMode: host</c>: the host's processes are visible and signalable.</summary>
    HostPid = 4,
    /// <summary><c>NetworkMode: host</c>: the host's network stack, loopback services included.</summary>
    HostNetwork = 8,
    /// <summary><c>CapAdd</c> holds a capability that escapes the container (see
    /// <see cref="DockerContainerSecurity.DangerousCapabilityNames"/>).</summary>
    DangerousCapabilities = 16,
    // The flags below came after the first contract: see DockerContainerSecurity.FirstContractRisks.
    /// <summary>The root of the host is bind-mounted, read-only or not: every file of the host, its keys included.</summary>
    HostRootMount = 32,
    /// <summary>The host's <c>/proc</c> or <c>/sys</c>, or a path under them, is bind-mounted writable: kernel settings
    /// such as <c>kernel.core_pattern</c> run a program on the host.</summary>
    HostSystemMount = 64,
    /// <summary>The same mount, read-only: the host's processes, kernel and hardware are readable.</summary>
    HostSystemMountReadOnly = 128,
    /// <summary><c>--device</c> (a CDI name included) or a device cgroup rule: a host device is open to the container. A disk gives every file
    /// of the host and Docker does not say what the device is, so it counts as one.</summary>
    HostDevice = 256,
    /// <summary><c>systempaths=unconfined</c>: the kernel files Docker hides or makes read-only
    /// (<c>/proc/sys</c>, <c>/proc/sysrq-trigger</c>, <c>/proc/kcore</c>) are open.</summary>
    UnmaskedSystemPaths = 512,
    /// <summary><c>seccomp=unconfined</c>: no system call is filtered.</summary>
    SeccompUnconfined = 1024,
    /// <summary><c>apparmor=unconfined</c>: no AppArmor profile applies.</summary>
    AppArmorUnconfined = 2048,
    /// <summary><c>--gpus</c>: the graphics cards of the host are open to the container. They give no file of the host, only
    /// a large kernel driver to attack, hence not <see cref="HostDevice"/>.</summary>
    HostGpu = 4096,
    /// <summary><c>label=disable</c>: SELinux does not separate the container from the host. Not reported when Docker wrote
    /// it itself, for the host PID or IPC namespace.</summary>
    SelinuxDisabled = 8192
}

/// <summary>A container Aetheus itself starts and that needs some of the <see cref="DockerContainerRisks"/>.
/// Recognised by the agent and named in the interface; never a reason to hide the flags.</summary>
public enum AetheusContainerRole
{
    None = 0,
    /// <summary>A Buildx BuildKit container (<c>buildx_buildkit_{builder}N</c>, any builder): privileged by
    /// the docker-container driver.</summary>
    BuildKitBuilder = 1,
    /// <summary>The browser smoke run (label <c>io.aetheus.role=browser-smoke</c>): host network.</summary>
    BrowserSmoke = 2,
    /// <summary>The local VPS simulator test harness (compose service <c>vpssim</c>): privileged for systemd
    /// and the nested Docker daemon.</summary>
    VpsSimulator = 3,
    /// <summary>Ryuk, the Testcontainers reaper a pipeline step's tests start (R-33): privileged with the Docker
    /// socket by design. Recognised by the agent only for the exact <c>testcontainers/ryuk</c> image, the
    /// Testcontainers label and the <c>testcontainers-ryuk-{session}</c> name, created while one of its own
    /// pipeline tasks ran and no longer than shortly after that task; a look-alike outside a run stays
    /// flagged. User decision 2026-12-11: on a server an admin declared a development workstation, the back
    /// also gives this role to a container with the same identity marks created outside any task
    /// (<see cref="DockerContainerDto.TestcontainersReaperIdentity"/>), for the test suites run locally.</summary>
    TestcontainersReaper = 4,
    /// <summary>The browser tests the generic QA pipeline template runs in its browser image (label
    /// <c>pipeline.role=qa-browser-tests</c>): host network, to reach the disposable stack on the runner's
    /// loopback. Recognised by the agent only while one of its own pipeline tasks ran, like
    /// <see cref="TestcontainersReaper"/>; the label outside a run stays flagged.</summary>
    QaBrowserTests = 5
}

public static class DockerContainerSecurity
{
    /// <summary>The flags every server reads in <see cref="DockerContainerDto.Risks"/>. Enums travel by name, so a server
    /// older than a flag would refuse the whole heartbeat that names it: the agent sends the later flags apart, in
    /// <see cref="DockerContainerDto.ExtendedRisks"/>, which an older server ignores.</summary>
    public const DockerContainerRisks FirstContractRisks =
        DockerContainerRisks.Privileged | DockerContainerRisks.DockerSocket | DockerContainerRisks.HostPid
        | DockerContainerRisks.HostNetwork | DockerContainerRisks.DangerousCapabilities;

    /// <summary>The flags that are root on the host by themselves.</summary>
    private const DockerContainerRisks CriticalRisks =
        DockerContainerRisks.Privileged | DockerContainerRisks.DockerSocket | DockerContainerRisks.HostPid
        | DockerContainerRisks.HostRootMount | DockerContainerRisks.HostSystemMount | DockerContainerRisks.HostDevice
        | DockerContainerRisks.UnmaskedSystemPaths;

    /// <summary>Capabilities whose addition is reported (Docker may prefix them with <c>CAP_</c>).</summary>
    public static readonly IReadOnlyList<string> DangerousCapabilityNames =
        ["ALL", "SYS_ADMIN", "NET_ADMIN", "SYS_MODULE", "SYS_PTRACE", "SYS_RAWIO", "DAC_READ_SEARCH"];

    /// <summary>What the Aetheus role needs; anything beyond it is reported as for any other container.</summary>
    public static DockerContainerRisks ExpectedRisks(AetheusContainerRole role) => role switch
    {
        AetheusContainerRole.BuildKitBuilder => DockerContainerRisks.Privileged,
        AetheusContainerRole.BrowserSmoke => DockerContainerRisks.HostNetwork,
        AetheusContainerRole.VpsSimulator => DockerContainerRisks.Privileged,
        AetheusContainerRole.TestcontainersReaper => DockerContainerRisks.Privileged | DockerContainerRisks.DockerSocket,
        AetheusContainerRole.QaBrowserTests => DockerContainerRisks.HostNetwork,
        _ => DockerContainerRisks.None
    };

    /// <summary>The flags of <paramref name="container"/> its Aetheus role does not explain.</summary>
    public static DockerContainerRisks UnexpectedRisks(DockerContainerDto container)
    {
        ArgumentNullException.ThrowIfNull(container);
        return container.Risks & ~ExpectedRisks(container.AetheusRole);
    }

    /// <summary>Recette R-80: a container the Docker page warns about, that can reach the host. Its settings were
    /// inspected and carry a flag its Aetheus role does not explain. The warning counts these containers and the
    /// host-access tab lists them, through this one test.</summary>
    public static bool CanReachHost(DockerContainerDto container)
    {
        ArgumentNullException.ThrowIfNull(container);
        return container.SecurityInspected && UnexpectedRisks(container) != DockerContainerRisks.None;
    }

    /// <summary>Privileged, the socket, the host PID namespace, the host's root, a writable <c>/proc</c> or <c>/sys</c>, a
    /// device, unmasked system paths, ALL or SYS_ADMIN are root on the host; the host network, a read-only <c>/proc</c> or
    /// <c>/sys</c>, a graphics card, a missing seccomp, AppArmor or SELinux protection or another capability alone is a warning.</summary>
    public static bool IsCritical(DockerContainerRisks unexpected, string dangerousCapabilities)
    {
        if ((unexpected & CriticalRisks) != DockerContainerRisks.None)
            return true;
        if ((unexpected & DockerContainerRisks.DangerousCapabilities) == DockerContainerRisks.None)
            return false;
        var caps = (dangerousCapabilities ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return caps.Contains("ALL", StringComparer.Ordinal) || caps.Contains("SYS_ADMIN", StringComparer.Ordinal);
    }
}
