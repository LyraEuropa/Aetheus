// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Back.Data.Entities;

/// <summary>Recette R-80: a comment on a container of a server, kept by the container's name. The heartbeat
/// replaces the <see cref="DockerContainer"/> rows of a server; it never touches this table, so the note
/// survives both the heartbeats and the container being recreated under a new id.</summary>
public class DockerContainerNote
{
    public int Id { get; set; }
    public int ServerId { get; set; }
    [MaxLength(DockerContainerNoteLimits.ContainerNameMaxLength)]
    public string ContainerName { get; set; } = string.Empty;
    [MaxLength(DockerContainerNoteLimits.CommentMaxLength)]
    public string Comment { get; set; } = string.Empty;
    [MaxLength(DockerContainerNoteLimits.UpdatedByMaxLength)]
    public string UpdatedBy { get; set; } = string.Empty;
    public DateTime UpdatedAt { get; set; }

    // Navigation
    public Server Server { get; set; } = null!;
}
