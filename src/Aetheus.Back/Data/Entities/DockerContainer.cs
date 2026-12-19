// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Data.Entities;

public class DockerContainer
{
    public int Id { get; set; }
    public int ServerId { get; set; }
    public string ContainerId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Image { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Ports { get; set; } = string.Empty;
    public double CpuPercent { get; set; }
    public double MemoryUsageMb { get; set; }
    public double MemoryLimitMb { get; set; }
    public DateTime Created { get; set; }
    public DateTime LastUpdated { get; set; }
    /// <summary>The compose project the agent reports (label, else inferred from the name); empty when none.
    /// Stored so the first read of the page groups the containers as the heartbeats do.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(500)]
    public string Project { get; set; } = string.Empty;
    /// <summary>False when the agent did not read the container's settings: risks unknown, not clean.</summary>
    public bool SecurityInspected { get; set; }
    public DockerContainerRisks Risks { get; set; }
    [System.ComponentModel.DataAnnotations.MaxLength(500)]
    public string DangerousCapabilities { get; set; } = string.Empty;
    public AetheusContainerRole AetheusRole { get; set; }

    // Navigation
    public Server Server { get; set; } = null!;
}
