// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Shared.Components.Docker;

/// <summary>Recette R-80: why a container that can reach the host is wanted. Keyed by the container's name on its
/// server, not its id, so the note outlives the container being recreated and every heartbeat.</summary>
public sealed record DockerContainerNoteDto
{
    [Required, StringLength(DockerContainerNoteLimits.ContainerNameMaxLength)]
    public string ContainerName { get; init; } = string.Empty;
    [Required, StringLength(DockerContainerNoteLimits.CommentMaxLength)]
    public string Comment { get; init; } = string.Empty;
    [Required(AllowEmptyStrings = true), StringLength(DockerContainerNoteLimits.UpdatedByMaxLength)]
    public string UpdatedBy { get; init; } = string.Empty;
    public DateTime UpdatedAt { get; init; }
}

/// <summary>Saves the note of a container; an empty or blank comment deletes it.</summary>
public sealed record DockerContainerNoteSaveRequest
{
    [Required, StringLength(DockerContainerNoteLimits.ContainerNameMaxLength)]
    public string ContainerName { get; init; } = string.Empty;
    [Required(AllowEmptyStrings = true), StringLength(DockerContainerNoteLimits.CommentMaxLength)]
    public string Comment { get; init; } = string.Empty;
}

public static class DockerContainerNoteLimits
{
    /// <summary>A Docker container name the back accepts (<c>DockerIdValidator.IsValidName</c>) is at most 200 characters.</summary>
    public const int ContainerNameMaxLength = 200;
    public const int CommentMaxLength = 1000;
    public const int UpdatedByMaxLength = 256;
}
