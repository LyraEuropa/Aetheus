// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Inventory;

/// <summary>The revision read apart from the default branches, and the origin it is stored under.</summary>
internal sealed record ShippedRevision(ProjectInventoryOrigin Origin, string Commit);

/// <summary>
/// Which commit stands for what a project runs or would ship, besides its default branches (user decision 2026-12-13).
/// A project is <b>deployed</b> when one of its releases carries <see cref="ReleaseStatus.Deployed"/> (set by
/// <c>MarkDeployedAsync</c> at the end of a successful deploy task: the J9 signal the project status and the deployed grade
/// read). It is <b>exposed</b> when, not deployed, its Server inventory lists at least one image: a server linked to this
/// project alone lists it, so it runs there whatever Aetheus deployed. A project that is neither is <b>not deployed</b>: it is
/// watched, and so graded, on its latest candidate, never on the inventory of a release that runs nowhere.
/// </summary>
internal static class ProjectDeploymentState
{
    /// <summary>
    /// Deployed: the deployed release, as before. Exposed: the last published release, as before (it is the best statement
    /// of what the server runs). Not deployed: the commit of the latest candidate run. Null when there is nothing to read.
    /// </summary>
    public static ShippedRevision? Choose(ProjectInventoryTarget target, bool serverListsImages)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!string.IsNullOrEmpty(target.DeployedReleaseCommit))
            return new ShippedRevision(ProjectInventoryOrigin.ReleaseCommit, target.DeployedReleaseCommit);
        if (serverListsImages)
            return string.IsNullOrEmpty(target.PublishedReleaseCommit)
                ? null
                : new ShippedRevision(ProjectInventoryOrigin.ReleaseCommit, target.PublishedReleaseCommit);
        return string.IsNullOrEmpty(target.CandidateCommit) ? null : new ShippedRevision(ProjectInventoryOrigin.Candidate, target.CandidateCommit);
    }

    /// <summary>
    /// The candidate pipeline among a project's pipelines, by the rule the dependency updates follow
    /// (<c>DependencyUpdateRoles.Candidate</c>): the first one extending the template <c>application-candidate</c>, else the
    /// first one with no template whose name ends with <c>-candidate</c>. Pipelines come ordered by id.
    /// </summary>
    public static int? CandidatePipelineId(IEnumerable<(int Id, string Name, string? TemplateReferenceName)> pipelines)
    {
        var list = pipelines.ToList();
        var byTemplate = list.FirstOrDefault(pipeline => DeliveryTemplateNames.Is(pipeline.TemplateReferenceName, DeliveryTemplateNames.Candidate));
        if (byTemplate != default) return byTemplate.Id;
        var byName = list.FirstOrDefault(pipeline => string.IsNullOrWhiteSpace(pipeline.TemplateReferenceName)
            && pipeline.Name.EndsWith("-candidate", StringComparison.OrdinalIgnoreCase));
        return byName == default ? null : byName.Id;
    }
}
