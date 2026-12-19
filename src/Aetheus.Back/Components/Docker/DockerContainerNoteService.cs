// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Docker;

/// <summary>Recette R-80: keeps, by container name, why a container that can reach the host is wanted. The
/// container rows the heartbeat replaces are never read or written here: the note outlives them.</summary>
internal sealed class DockerContainerNoteService(
    IDockerContainerNoteRepository repo, IAuditService audit) : IDockerContainerNoteService
{
    public async Task<List<DockerContainerNoteDto>> GetNotesAsync(int serverId, CancellationToken ct = default)
    {
        var notes = await repo.GetNotesAsync(serverId, ct).ConfigureAwait(false);
        return [.. notes.Select(ToDto)];
    }

    public async Task<DockerContainerNoteDto?> SaveNoteAsync(
        int serverId, DockerContainerNoteSaveRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var name = request.ContainerName?.Trim() ?? string.Empty;
        if (!DockerIdValidator.IsValidName(name))
            throw new BadRequestException("Invalid container name.");
        var comment = request.Comment?.Trim() ?? string.Empty;
        if (comment.Length > DockerContainerNoteLimits.CommentMaxLength)
            throw new BadRequestException($"The comment is limited to {DockerContainerNoteLimits.CommentMaxLength} characters.");

        var note = await repo.FindNoteAsync(serverId, name, ct).ConfigureAwait(false);
        if (comment.Length == 0)
        {
            if (note is null) return null;
            repo.Remove(note);
            await repo.SaveChangesAsync(ct).ConfigureAwait(false);
            await audit.LogAsync("DockerContainerNoteDeleted", "Server", serverId, name, ct).ConfigureAwait(false);
            return null;
        }

        if (note is null)
        {
            note = new DockerContainerNote { ServerId = serverId, ContainerName = name };
            repo.Add(note);
        }
        note.Comment = comment;
        note.UpdatedBy = Truncate(actor, DockerContainerNoteLimits.UpdatedByMaxLength);
        // UpdatedAt is stamped by AppDbContext.SaveChangesAsync (F-009), from its TimeProvider.
        await repo.SaveChangesAsync(ct).ConfigureAwait(false);
        await audit.LogAsync("DockerContainerNoteSaved", "Server", serverId, name, ct).ConfigureAwait(false);
        return ToDto(note);
    }

    private static string Truncate(string value, int max) =>
        string.IsNullOrEmpty(value) ? string.Empty : value[..Math.Min(max, value.Length)];

    private static DockerContainerNoteDto ToDto(DockerContainerNote note) => new()
    {
        ContainerName = note.ContainerName,
        Comment = note.Comment,
        UpdatedBy = note.UpdatedBy,
        UpdatedAt = note.UpdatedAt
    };
}
