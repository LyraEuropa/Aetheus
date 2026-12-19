// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Docker;

/// <summary>Recette R-80: the comment a server administrator leaves on a container that can reach the host.</summary>
public interface IDockerContainerNoteService
{
    Task<List<DockerContainerNoteDto>> GetNotesAsync(int serverId, CancellationToken ct = default);

    /// <summary>Creates or replaces the note of the named container; a blank comment deletes it and returns null.</summary>
    Task<DockerContainerNoteDto?> SaveNoteAsync(int serverId, DockerContainerNoteSaveRequest request, string actor, CancellationToken ct = default);
}
