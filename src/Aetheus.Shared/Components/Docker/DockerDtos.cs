// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Shared.Components.Docker;

// --- Containers ---

public sealed record DockerContainerDto
{
    [StringLength(64)]
    public string ContainerId { get; init; } = string.Empty;
    [StringLength(500)]
    public string Name { get; init; } = string.Empty;
    [StringLength(500)]
    public string Image { get; init; } = string.Empty;
    [StringLength(64)]
    public string State { get; init; } = string.Empty;
    [StringLength(500)]
    public string Status { get; init; } = string.Empty;
    [StringLength(2000)]
    public string Ports { get; init; } = string.Empty;
    public DateTime Created { get; init; }
    public double CpuPercent { get; init; }
    public double MemoryUsageMb { get; init; }
    public double MemoryLimitMb { get; init; }
    [StringLength(500)]
    public string Project { get; init; } = string.Empty;
    /// <summary>False when the agent did not read the container's settings (older agent, inspect
    /// failed): <see cref="Risks"/> is then unknown, not clean.</summary>
    public bool SecurityInspected { get; init; }
    public DockerContainerRisks Risks { get; init; }
    /// <summary>The flags beyond <see cref="DockerContainerSecurity.FirstContractRisks"/>, on the agent's wire only: the
    /// server moves them into <see cref="Risks"/> as it receives the heartbeat. None from an older agent.</summary>
    public DockerContainerRisks ExtendedRisks { get; init; }
    /// <summary>The content identifier of the image the container runs (<c>sha256:...</c>), which a tag moved to another
    /// image does not keep. Empty from an older agent.</summary>
    [StringLength(128)]
    public string ImageId { get; init; } = string.Empty;
    /// <summary>SHA-256 of the process the container starts (entrypoint and command). The command itself may hold a secret
    /// and never leaves the agent. Empty from an older agent.</summary>
    [StringLength(64)]
    public string CommandHash { get; init; } = string.Empty;
    /// <summary>Comma-separated added capabilities among <see cref="DockerContainerSecurity.DangerousCapabilityNames"/>.</summary>
    [StringLength(500)]
    public string DangerousCapabilities { get; init; } = string.Empty;
    public AetheusContainerRole AetheusRole { get; init; }
    /// <summary>User decision 2026-12-11: the agent found every identity mark of Ryuk, the Testcontainers reaper (the
    /// exact <c>testcontainers/ryuk</c> image, the Testcontainers label, the <c>testcontainers-ryuk-{session}</c> name and
    /// the image's own process) on a container created less than six hours ago (a real Ryuk ends with its test
    /// session), whether or not one of its pipeline tasks created it. Not a role: alone it explains
    /// nothing; the back explains such a container only on a server an admin declared a development workstation
    /// (<c>Server.DevelopmentWorkstation</c>). False from an older agent. Meaningful only when
    /// <see cref="SecurityInspected"/>.</summary>
    public bool TestcontainersReaperIdentity { get; init; }
    /// <summary>The memory limit Docker enforces on the container (<c>HostConfig.Memory</c>), in bytes; 0 when it
    /// has none (<see cref="MemoryLimitMb"/> then shows the host's memory). Read by the same inspect as
    /// <see cref="Risks"/>: meaningful only when <see cref="SecurityInspected"/>.</summary>
    public long ConfiguredMemoryLimitBytes { get; init; }
    /// <summary>True when the kernel killed the container's process for want of memory (<c>State.OOMKilled</c>),
    /// until the container starts again. Meaningful only when <see cref="SecurityInspected"/>.</summary>
    public bool OomKilled { get; init; }
}

public sealed record DockerImageDto
{
    [StringLength(128)]
    public string ImageId { get; init; } = string.Empty;
    [StringLength(500)]
    public string Repository { get; init; } = string.Empty;
    [StringLength(200)]
    public string Tag { get; init; } = string.Empty;
    [StringLength(50)]
    public string Size { get; init; } = string.Empty;
    public DateTime Created { get; init; }
    [StringLength(500)]
    public string Project { get; init; } = string.Empty;
}

public sealed record DockerActionRequest
{
    [Required]
    [StringLength(64)]
    public string ContainerId { get; init; } = string.Empty;

    public DockerContainerAction Action { get; init; }
}

public sealed record DockerContainerLogsRequest
{
    /// <summary>Lines read when the caller does not say: enough for a container's whole log since it was created
    /// (its startup included) in normal operation, bounded so a chatty container cannot flood the task log.</summary>
    public const int DefaultTail = 5000;

    /// <summary>The most lines one read may ask for.</summary>
    public const int MaxTail = 10000;

    /// <summary>The container's id (12 to 64 hex characters) or its name.</summary>
    [Required]
    [StringLength(64)]
    public string ContainerId { get; init; } = string.Empty;

    /// <summary>The last lines to read: the whole log when it is shorter.</summary>
    [Range(1, MaxTail)]
    public int Tail { get; init; } = DefaultTail;
}

// --- Images ---

public sealed record DockerPullImageRequest
{
    [Required]
    [StringLength(200)]
    public string Image { get; init; } = string.Empty;
}

// --- Compose ---

public sealed record DockerComposeStackDto
{
    /// <summary>Longest <see cref="ConfigFile"/> accepted; the agent fits the `docker compose ls` list to it.</summary>
    public const int MaxConfigFileLength = 500;

    [StringLength(200)]
    public string Name { get; init; } = string.Empty;
    [StringLength(100)]
    public string Status { get; init; } = string.Empty;
    /// <summary>The stack's compose files as `docker compose ls` lists them (comma-separated), fitted to
    /// <see cref="MaxConfigFileLength"/> by the agent and, for older agents, by the backend.</summary>
    [StringLength(MaxConfigFileLength)]
    public string ConfigFile { get; init; } = string.Empty;
    public int RunningCount { get; init; }
    public int TotalCount { get; init; }
}

public sealed record DockerComposeActionRequest
{
    [Required]
    [StringLength(200)]
    public string StackName { get; init; } = string.Empty;

    public DockerComposeAction Action { get; init; }
}

// --- Networks ---

public sealed record DockerNetworkDto
{
    [StringLength(128)]
    public string NetworkId { get; init; } = string.Empty;
    [StringLength(200)]
    public string Name { get; init; } = string.Empty;
    [StringLength(64)]
    public string Driver { get; init; } = string.Empty;
    [StringLength(64)]
    public string Scope { get; init; } = string.Empty;
    [StringLength(500)]
    public string Project { get; init; } = string.Empty;
}

// --- Volumes ---

public sealed record DockerVolumeDto
{
    [StringLength(200)]
    public string Name { get; init; } = string.Empty;
    [StringLength(64)]
    public string Driver { get; init; } = string.Empty;
    [StringLength(500)]
    public string Mountpoint { get; init; } = string.Empty;
    [StringLength(500)]
    public string Project { get; init; } = string.Empty;
}

// --- Full heartbeat data ---

public sealed record DockerDataDto
{
    public List<DockerContainerDto> Containers { get; init; } = [];
    public List<DockerImageDto> Images { get; init; } = [];
    public List<DockerComposeStackDto> ComposeStacks { get; init; } = [];
    public List<DockerNetworkDto> Networks { get; init; } = [];
    public List<DockerVolumeDto> Volumes { get; init; } = [];
}

// --- Prune ---

public sealed record DockerPruneRequest
{
    public bool Containers { get; init; }
    public bool Images { get; init; }
    public bool Volumes { get; init; }
}

// --- Resource limits ---

public sealed record DockerResourceLimitsRequest
{
    [Required]
    [StringLength(64)]
    public string ContainerId { get; init; } = string.Empty;

    [Range(0, 1024)]
    public double CpuLimit { get; init; }

    [Range(0, 1048576)]
    public long MemoryLimitMb { get; init; }
}

// --- Compose file ---

public sealed record DockerComposeFileDto
{
    [StringLength(200)]
    public string StackName { get; init; } = string.Empty;
    [StringLength(50000)]
    public string Content { get; init; } = string.Empty;
}

public sealed record DockerComposeFileSaveRequest
{
    [Required]
    [StringLength(200)]
    public string StackName { get; init; } = string.Empty;

    [Required]
    [StringLength(50000)]
    public string Content { get; init; } = string.Empty;
}

// --- Shell ---

public sealed record DockerShellRequest
{
    [Required]
    [StringLength(64)]
    public string ContainerId { get; init; } = string.Empty;

    [StringLength(100)]
    public string Shell { get; init; } = "/bin/sh";
}

// --- Exec (single command) ---

public sealed record DockerExecRequest
{
    [Required]
    [StringLength(64)]
    public string ContainerId { get; init; } = string.Empty;

    [Required]
    [StringLength(1000)]
    public string Command { get; init; } = string.Empty;
}

// --- Environment Variables ---

public sealed record DockerEnvVarDto
{
    [StringLength(200)]
    public string Key { get; init; } = string.Empty;
    [StringLength(2000)]
    public string Value { get; init; } = string.Empty;
}

// --- File Browser ---

public sealed record DockerFileEntryDto
{
    [StringLength(500)]
    public string Name { get; init; } = string.Empty;
    [StringLength(32)]
    public string Type { get; init; } = string.Empty;
    [StringLength(50)]
    public string Size { get; init; } = string.Empty;
    [StringLength(32)]
    public string Permissions { get; init; } = string.Empty;
}

public sealed record DockerBrowseRequest
{
    [Required]
    [StringLength(64)]
    public string ContainerId { get; init; } = string.Empty;

    [Required]
    [StringLength(500)]
    public string Path { get; init; } = "/";
}

// --- Image Build ---

public sealed record DockerBuildRequest
{
    [Required]
    [StringLength(200)]
    public string ImageTag { get; init; } = string.Empty;

    [Required]
    [StringLength(100000)]
    public string DockerfileContent { get; init; } = string.Empty;
}
