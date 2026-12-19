// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Docker;

/// <summary>Recette R-80: the comments kept on a server's containers, by container name.</summary>
public interface IDockerContainerNoteRepository
{
    Task<List<DockerContainerNote>> GetNotesAsync(int serverId, CancellationToken ct = default);
    /// <summary>The tracked note of <paramref name="containerName"/> on the server, for an update or a removal.</summary>
    Task<DockerContainerNote?> FindNoteAsync(int serverId, string containerName, CancellationToken ct = default);
    void Add(DockerContainerNote note);
    void Remove(DockerContainerNote note);
    Task SaveChangesAsync(CancellationToken ct = default);
}
