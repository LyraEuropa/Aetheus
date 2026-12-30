// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>Queries of <see cref="IPipelineEnvironmentReader"/>, moved unchanged from
/// <c>PipelineCoreRepository</c>; the <see cref="IPipelineRepository"/> facade delegates to them.</summary>
internal sealed class PipelineEnvironmentRepository(AppDbContext db) : IPipelineEnvironmentReader
{
    public async Task<Data.Entities.Environment?> FindEnvironmentByNameAsync(
        string name, int? projectId, CancellationToken ct = default)
    {
        // AsSplitQuery: two collection Includes on one query is a cartesian product (servers x checks).
        // AsNoTracking: every caller reads this environment to decide something, none of them mutates
        // it, and tracking an environment with its whole server list is the expensive half of the call.
        // BACK-018: a name is unique per project only, so the run's project's own environment comes
        // first, then a shared one (no project), never another project's; the order makes it deterministic.
        return await db.Environments
            .AsNoTracking()
            .Where(e => e.Name == name && (e.ProjectId == null || e.ProjectId == projectId))
            .Include(e => e.Servers).ThenInclude(es => es.Server)
            .Include(e => e.Checks)
            .AsSplitQuery()
            .OrderBy(e => e.ProjectId == null)
            .ThenBy(e => e.Id)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    private static readonly string[] ProductionNames = ["prod", "production"];

    public Task<List<Data.Entities.Environment>> FindProductionEnvironmentsAsync(int projectId, CancellationToken ct = default) =>
        db.Environments
            .AsNoTracking()
            .Where(environment => environment.ProjectId == projectId && ProductionNames.Contains(environment.Name.ToLower()))
            .OrderBy(environment => environment.Id)
            .ToListAsync(ct);

    public async Task<List<EnvironmentCheck>> GetEnvironmentChecksAsync(int environmentId, CancellationToken ct = default)
    {
        return await db.EnvironmentChecks
            .AsNoTracking()
            .Where(c => c.EnvironmentId == environmentId)
            .OrderBy(c => c.Name)
            .ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<string?> FindRecordedProductionServerAsync(int projectId, CancellationToken ct = default)
    {
        var projectName = await db.Projects
            .AsNoTracking()
            .Where(project => project.Id == projectId)
            .Select(project => project.Name)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (projectName is null) return null;
        // The library the production setup writes (PipelineProductionSetupService), owned by the project itself; its name is
        // compared without case, as the setup finds it.
        var library = (ProjectResourceNames.Slug(projectName, projectId) + PipelineProductionServerDefault.ProdLibrarySuffix)
            .ToLowerInvariant();
        var values = await db.VariableLibraryEntries
            .AsNoTracking()
            .Where(entry => entry.VariableLibrary.ProjectId == projectId
                && entry.VariableLibrary.Name.ToLower() == library
                && entry.Key == PipelineProductionServerDefault.LibraryEntryKey)
            .OrderBy(entry => entry.Id)
            .Select(entry => entry.Value)
            .ToListAsync(ct).ConfigureAwait(false);
        return values.Select(value => value.Trim()).FirstOrDefault(value => value.Length > 0);
    }
}
