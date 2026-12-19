// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

[ApiController]
[Route("api/pipelines")]
[Authorize]
public sealed class PipelineScheduleWriteController(
    IPipelineService pipelineService,
    IPipelineScheduleWriter writer,
    IPipelineOwnerAuthorization ownerAuthz,
    IResourceAuthorizationService authz) : ControllerBase
{
    /// <summary>Moves, enables or disables the pipeline's schedule, in its YAML. The same rights as
    /// <c>PUT api/pipelines/{id}</c>, which writes that same YAML: write on the pipeline, write on pipelines
    /// in the organization of its project, the rights over its owner, and the run right when the schedule is turned on. The caller's rights are checked
    /// here; the owner of the pipeline stays (<see cref="PipelineScheduleOnlyEdit"/>).</summary>
    [HttpPut("{id:int}/schedule")]
    public async Task<ActionResult<PipelineDto>> UpdateSchedule(
        int id, [FromBody] UpdatePipelineScheduleRequest request, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, ResourceType.Pipeline, id, Permission.Write, ct))
            return Forbid();

        var existing = await pipelineService.GetPipelineAsync(id, ct);
        if (existing is null) return NotFound();
        if (!await authz.CanCreateInProjectAsync(User, ResourceType.Pipeline, existing.ProjectId, ct))
            return Forbid();
        if (!await ownerAuthz.CanOwnAsync(User, existing.ProjectId, existing.EnvironmentId, existing.ProjectServerId, ct))
            return Forbid();

        // Turning a schedule on starts runs on its own: it takes the right to run the pipeline. Same rule as
        // PUT api/pipelines/{id}. Moving an enabled schedule or disabling it takes write only.
        var change = PipelineScheduleWriter.Prepare(existing, request);
        if (PipelineScheduleOnlyEdit.TurnsScheduleOn(existing.YamlDefinition, change.Yaml)
            && !await authz.HasPermissionAsync(User, PermissionKeys.PipelineRun, id, ct))
            return Forbid();

        return Ok(await writer.ApplyAsync(existing, change, request.Enabled, ct));
    }

    /// <summary>Recette R-40: the pipeline starts after another pipeline instead of at a fixed time. The rights of
    /// <see cref="UpdateSchedule"/> on this pipeline, plus the run right (it then starts on its own), plus the read right on
    /// the pipeline to follow, which must belong to a project of this pipeline's organization. A pipeline the caller may
    /// not read, one of another organization and one that does not exist get the same answer, so the endpoint never tells
    /// whether a pipeline exists.</summary>
    [HttpPut("{id:int}/after")]
    public async Task<ActionResult<PipelineDto>> UpdateAfter(
        int id, [FromBody] UpdatePipelineAfterRequest request, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, ResourceType.Pipeline, id, Permission.Write, ct))
            return Forbid();

        var existing = await pipelineService.GetPipelineAsync(id, ct);
        if (existing is null) return NotFound();
        if (!await authz.CanCreateInProjectAsync(User, ResourceType.Pipeline, existing.ProjectId, ct))
            return Forbid();
        if (!await ownerAuthz.CanOwnAsync(User, existing.ProjectId, existing.EnvironmentId, existing.ProjectServerId, ct))
            return Forbid();
        if (!await authz.HasPermissionAsync(User, PermissionKeys.PipelineRun, id, ct))
            return Forbid();

        const string UpstreamNotFound = "The pipeline to start after was not found among the pipelines you can read in this organization.";
        if (!await authz.HasPermissionAsync(User, ResourceType.Pipeline, request.UpstreamPipelineId, Permission.Read, ct))
            return BadRequest(UpstreamNotFound);
        var upstream = await writer.FindUpstreamAsync(id, request.UpstreamPipelineId, ct);
        if (upstream is null) return BadRequest(UpstreamNotFound);

        var yaml = PipelineScheduleWriter.PrepareAfter(existing, upstream, request);
        return Ok(await writer.ApplyAfterAsync(existing, yaml, upstream, ct));
    }

    /// <summary>Moves the branch the pipeline's definition is read on (recette R-5, user decision 2026-11-09), the planner's
    /// selector. The rights of <see cref="UpdateSchedule"/>, plus the run right: the definition on the other branch is adopted
    /// and may carry a schedule that starts runs on its own, which the file read here does not tell beforehand.</summary>
    [HttpPut("{id:int}/source-branch")]
    public async Task<ActionResult<PipelineDto>> UpdateSourceBranch(
        int id, [FromBody] UpdatePipelineSourceBranchRequest request, CancellationToken ct)
    {
        if (!await authz.HasPermissionAsync(User, ResourceType.Pipeline, id, Permission.Write, ct))
            return Forbid();

        var existing = await pipelineService.GetPipelineAsync(id, ct);
        if (existing is null) return NotFound();
        if (!await authz.CanCreateInProjectAsync(User, ResourceType.Pipeline, existing.ProjectId, ct))
            return Forbid();
        if (!await ownerAuthz.CanOwnAsync(User, existing.ProjectId, existing.EnvironmentId, existing.ProjectServerId, ct))
            return Forbid();
        if (!await authz.HasPermissionAsync(User, PermissionKeys.PipelineRun, id, ct))
            return Forbid();

        return Ok(await writer.ChangeSourceBranchAsync(existing, request.Branch, request.ExpectedBranch, ct));
    }
}
