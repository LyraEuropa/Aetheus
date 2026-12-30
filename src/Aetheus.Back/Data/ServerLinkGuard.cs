// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Aetheus.Back.Data;

/// <summary>
/// ORG25-3: a server is linked only to things of its own organization. The endpoints check it when they read the request, and
/// the server can move before the link is written. So the save itself takes the server's row lock, the one a move holds, then
/// reads the organization again: the link is either committed before the move, which then sees it and is refused, or it waits
/// for the move and is refused itself. One place for the seven kinds of link, whichever service builds them.
/// </summary>
internal static class ServerLinkGuard
{
    /// <summary>True for a link added, or given to another server or owner.</summary>
    internal static bool IsNewLink(EntityEntry entry) =>
        entry.Entity is ProjectServer or EnvironmentServer or AgentPoolServer or BackupPolicy or MonitoredApp or AiTaskDefinition or ServerPortReservation
        && (entry.State == EntityState.Added
            || (entry.State == EntityState.Modified && entry.Metadata.GetForeignKeys()
                .SelectMany(key => key.Properties)
                .Any(property => entry.Property(property).IsModified)));

    /// <summary>Locks the servers of <paramref name="links"/>, in ascending order so that two saves cannot deadlock each
    /// other, and refuses the save when one of them is no longer in the organization of what uses it. The caller holds the
    /// transaction.</summary>
    internal static async Task RequireSameOrganizationAsync(DbContext db, IReadOnlyCollection<EntityEntry> links, CancellationToken ct)
    {
        // InMemory (unit tests) has no row lock, hence nothing to wait for.
        if (links.Count == 0 || !db.Database.IsRelational()) return;
        foreach (var server in links.GroupBy(ServerId).Where(group => group.Key is > 0).OrderBy(group => group.Key))
        {
            var row = ServerTaskNumbering.AllServers(db).Where(item => item.Id == server.Key);
            // The UPDATE takes the row lock; the read-back after it sees what a move has just committed.
            await row.ExecuteUpdateAsync(set => set.SetProperty(item => item.UpdatedAt, item => item.UpdatedAt), ct).ConfigureAwait(false);
            var organizationId = await row.Select(item => (int?)item.OrganizationId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (organizationId is null) continue;
            foreach (var link in server)
            {
                if (await OwnerOrganizationIdAsync(db, link.Entity, ct).ConfigureAwait(false) is { } owner && owner != organizationId)
                    throw new ConflictException(
                        $"Server {server.Key} is not in the organization of what would use it.", ServerMoveRefusalCodes.AlreadyMoved);
            }
        }
    }

    private static int? ServerId(EntityEntry link) => (int?)link.Property(nameof(ProjectServer.ServerId)).CurrentValue;

    /// <summary>The organization of what uses the server; null when it has none (an environment or a port of no project).</summary>
    private static Task<int?> OwnerOrganizationIdAsync(DbContext db, object link, CancellationToken ct) => link switch
    {
        ProjectServer item => OfProjectAsync(db, item.ProjectId, item.Project, ct),
        BackupPolicy item => OfProjectAsync(db, item.ProjectId, item.Project, ct),
        MonitoredApp item => OfProjectAsync(db, item.ProjectId, item.Project, ct),
        ServerPortReservation item => OfProjectAsync(db, item.ProjectId, item.Project, ct),
        // An owner saved together with its link has no row yet: it is read from the entity.
        EnvironmentServer { Environment: { } environment } => OfProjectAsync(db, environment.ProjectId, environment.Project, ct),
        EnvironmentServer item => db.Set<Entities.Environment>().Where(row => row.Id == item.EnvironmentId)
            .Select(row => row.ProjectId == null ? null : (int?)row.Project!.OrganizationId).FirstOrDefaultAsync(ct),
        AgentPoolServer { AgentPool: { } pool } => Task.FromResult<int?>(pool.OrganizationId),
        AgentPoolServer item => db.Set<AgentPool>().Where(row => row.Id == item.AgentPoolId)
            .Select(row => (int?)row.OrganizationId).FirstOrDefaultAsync(ct),
        AiTaskDefinition { Profile: { } profile } => Task.FromResult<int?>(profile.OrganizationId),
        AiTaskDefinition item => db.Set<AiRunnerProfile>().Where(row => row.Id == item.ProfileId)
            .Select(row => (int?)row.OrganizationId).FirstOrDefaultAsync(ct),
        _ => Task.FromResult<int?>(null)
    };

    private static Task<int?> OfProjectAsync(DbContext db, int? projectId, Project? project, CancellationToken ct) =>
        project is not null ? Task.FromResult<int?>(project.OrganizationId)
        : projectId is null ? Task.FromResult<int?>(null)
        : db.Set<Project>().Where(row => row.Id == projectId).Select(row => (int?)row.OrganizationId).FirstOrDefaultAsync(ct);
}
