// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Docker;

/// <summary>Recette R-80: the comments kept on a server's containers that can reach the host. Reading them takes
/// Server.Read like the container list; writing one takes Server.Admin like the other Docker admin actions
/// (prune, exec, compose file, image delete).</summary>
[ApiController]
[Route("api/servers/{serverId:int}/docker/container-notes")]
[Authorize]
[ServiceFilter(typeof(ValidateServerExistsFilter))]
public class DockerContainerNotesController(IDockerContainerNoteService notes, IResourceAuthorizationService authz) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<List<DockerContainerNoteDto>>> GetNotes(int serverId, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, ResourceType.Server, serverId, Permission.Read, ct))
            return Forbid();
        return Ok(await notes.GetNotesAsync(serverId, ct));
    }

    /// <summary>Creates or replaces the note of a container; a blank comment deletes it (204).</summary>
    [HttpPut]
    public async Task<ActionResult<DockerContainerNoteDto>> SaveNote(int serverId, [FromBody] DockerContainerNoteSaveRequest request, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, ResourceType.Server, serverId, Permission.Admin, ct))
            return Forbid();
        var saved = await notes.SaveNoteAsync(serverId, request, User.Identity?.Name ?? "unknown", ct);
        return saved is null ? NoContent() : Ok(saved);
    }
}
