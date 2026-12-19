// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>The setup wizard's second surface: bringing the pipelines it generated earlier in line with its new choices.</summary>
[ApiController]
[Route("api/pipelines/setup/reconcile")]
[Authorize]
[ProducesResponseType(StatusCodes.Status200OK)]
[ProducesResponseType(StatusCodes.Status400BadRequest)]
public sealed class PipelineSetupReconcileController(
    IPipelineSetupReconcileService reconcile,
    IPipelineOwnerAuthorization ownerAuthz,
    IResourceAuthorizationService authz) : ControllerBase
{
    /// <summary>Merges the choices of the wizard into the candidate (and the nightly) the project already holds, as the
    /// pipeline editor's save would, or, on a dry run, says what would be merged and writes nothing. The rights are those of
    /// <c>PUT api/pipelines/{id}</c> on each pipeline (write on the pipeline, creation of pipelines in its project,
    /// ownership of its owner), plus Write on the project, as the wizard's creation needs. A pipeline the caller may not
    /// change is answered as a bare Forbidden skip, whatever the merge made of it (unchanged, another template, a layout it
    /// cannot keep): nothing about it is told before it is authorized. The others are still updated.</summary>
    [HttpPost]
    public async Task<ActionResult<PipelineSetupReconcileResultDto>> Reconcile(
        [FromBody] PipelineSetupReconcileRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await authz.HasPermissionAsync(User, ResourceType.Project, request.ProjectId, Permission.Write, ct))
            return Forbid();

        var items = new List<PipelineSetupReconcileItemDto>();
        foreach (var plan in await reconcile.PlanAsync(request, ct))
        {
            if (plan.Pipeline is { } pipeline && !await CanUpdateAsync(pipeline, plan.ServerRecord, ct))
                items.Add(plan.Item with
                {
                    Outcome = PipelineSetupReconcileOutcome.Skipped,
                    SkipReason = PipelineSetupReconcileSkipReason.Forbidden,
                    Detail = null,
                    Changes = []
                });
            else
                items.Add(request.DryRun ? plan.Item : await reconcile.ApplyAsync(plan, ct));
        }

        return Ok(new PipelineSetupReconcileResultDto { Items = items });
    }

    /// <summary>R-24: a plan that also records the production server in the library <c>&lt;slug&gt;.prod</c> needs Write on that
    /// library too, as its editor does.</summary>
    private async Task<bool> CanUpdateAsync(PipelineDto pipeline, PipelineSetupReconcileServerRecord? record, CancellationToken ct) =>
        await authz.HasPermissionAsync(User, ResourceType.Pipeline, pipeline.Id, Permission.Write, ct)
        && await authz.CanCreateInProjectAsync(User, ResourceType.Pipeline, pipeline.ProjectId, ct)
        && await ownerAuthz.CanOwnAsync(User, pipeline.ProjectId, pipeline.EnvironmentId, pipeline.ProjectServerId, ct)
        && (record is null || await authz.HasPermissionAsync(User, ResourceType.VariableLibrary, record.LibraryId, Permission.Write, ct));
}
