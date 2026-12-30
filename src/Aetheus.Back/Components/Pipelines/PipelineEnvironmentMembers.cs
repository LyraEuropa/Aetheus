// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Environment membership query shared by <see cref="PipelineServerResolver"/> and
/// <see cref="PipelineDisabledRunnerRepository"/>; a third type so neither depends on the other.
/// </summary>
internal static class PipelineEnvironmentMembers
{
    /// <summary>
    /// Neighbour of BACK-018: the servers of the environment a stage of <paramref name="projectId"/> means
    /// by <paramref name="environmentName"/>. A name is unique per project only, so it is the project's own
    /// environment first, then a shared one (no project), never another project's homonym, which the
    /// organization filter alone let through. The same rule the approval, check and lock gates read
    /// (<see cref="IPipelineEnvironmentReader.FindEnvironmentByNameAsync"/>); a null project sees shared ones only.
    /// </summary>
    internal static IQueryable<Server> Of(AppDbContext db, string environmentName, int? projectId)
    {
        var environmentId = db.Environments
            .Where(environment => environment.Name == environmentName
                && (environment.ProjectId == null || environment.ProjectId == projectId))
            .OrderBy(environment => environment.ProjectId == null)
            .ThenBy(environment => environment.Id)
            .Select(environment => environment.Id)
            .Take(1);
        return db.EnvironmentServers
            .Where(item => environmentId.Contains(item.EnvironmentId))
            .Select(item => item.Server);
    }
}
