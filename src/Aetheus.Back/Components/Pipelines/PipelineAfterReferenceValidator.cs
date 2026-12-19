// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Recette R-40: the <c>after:</c> reference of a definition about to be saved names a pipeline of the saving pipeline's
/// own organization. The lookup is bounded by that organization, so a pipeline of another organization and a pipeline
/// that does not exist get the same refusal, word for word: the message never tells whether a name exists elsewhere.
/// Without a repository (a construction that did not provide one) the reference cannot be checked and is refused.
/// </summary>
internal sealed class PipelineAfterReferenceValidator(IPipelineAfterTriggerRepository? repository)
{
    /// <summary>The reason the reference is refused, or null when it resolves (or when the definition declares none).</summary>
    public async Task<string?> ValidateAsync(
        PipelineYamlDefinition definition, int organizationId, int? projectId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (!PipelineAfterTriggers.IsAfterTrigger(definition.Trigger)
            || definition.After is not { } after || string.IsNullOrWhiteSpace(after.Pipeline))
            return null;
        if (repository is null)
            return "The pipeline named by after: cannot be checked here, so the definition is refused.";

        var ownProject = projectId is { } id ? await repository.GetProjectNameAsync(id, ct).ConfigureAwait(false) : null;
        var projectName = PipelineAfterTriggers.ProjectOf(after, ownProject);
        if (string.IsNullOrWhiteSpace(projectName))
            return "after.project is required for a pipeline that belongs to no project.";

        var pipelineName = after.Pipeline.Trim();
        var upstream = await repository.FindInOrganizationAsync(organizationId, projectName, pipelineName, ct).ConfigureAwait(false);
        if (upstream is null)
            return $"after: no pipeline '{pipelineName}' of project '{projectName}' exists in this organization.";
        return upstream.ProjectId == projectId && string.Equals(upstream.PipelineName, definition.Name.Trim(), StringComparison.Ordinal)
            ? PipelineAfterTriggerValidator.SelfReferenceError
            : null;
    }
}
