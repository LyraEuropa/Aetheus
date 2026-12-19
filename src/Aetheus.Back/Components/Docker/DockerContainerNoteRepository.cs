// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Docker;

internal sealed class DockerContainerNoteRepository(AppDbContext db) : IDockerContainerNoteRepository
{
    public async Task<List<DockerContainerNote>> GetNotesAsync(int serverId, CancellationToken ct = default) =>
        await db.DockerContainerNotes
            .AsNoTracking()
            .Where(n => n.ServerId == serverId)
            .OrderBy(n => n.ContainerName)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    public Task<DockerContainerNote?> FindNoteAsync(int serverId, string containerName, CancellationToken ct = default) =>
        db.DockerContainerNotes
            .FirstOrDefaultAsync(n => n.ServerId == serverId && n.ContainerName == containerName, ct);

    public void Add(DockerContainerNote note) => db.DockerContainerNotes.Add(note);

    public void Remove(DockerContainerNote note) => db.DockerContainerNotes.Remove(note);

    public Task SaveChangesAsync(CancellationToken ct = default) => db.SaveChangesAsync(ct);
}
