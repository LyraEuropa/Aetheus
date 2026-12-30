// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text.RegularExpressions;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Servers;

/// <inheritdoc cref="IServerMoveRepository" />
public sealed class ServerMoveRepository(AppDbContext db) : IServerMoveRepository
{
    private IQueryable<Server> ServersIncludingRetired =>
        db.Servers.IgnoreQueryFilters([ServerQueryFilters.ExcludeRetired]);

    // The step of a pipeline carries the same statuses as its task.
    private static readonly TaskExecutionStatus[] Unfinished =
        [TaskExecutionStatus.Pending, TaskExecutionStatus.Assigned, TaskExecutionStatus.Running];

    public Task<Server?> FindAsync(int serverId, CancellationToken ct = default) =>
        ServersIncludingRetired.AsNoTracking()
            .Where(server => server.Id == serverId && !server.MovedAway)
            .Include(server => server.Organization)
            .FirstOrDefaultAsync(ct);

    public Task<string?> FindOrganizationNameAsync(int organizationId, CancellationToken ct = default) =>
        db.Organizations.AsNoTracking()
            .Where(organization => organization.Id == organizationId)
            .Select(organization => (string?)organization.Name)
            .FirstOrDefaultAsync(ct);

    public Task<int> CountTasksAsync(int serverId, CancellationToken ct = default) =>
        db.Tasks.CountAsync(task => task.ServerId == serverId, ct);

    public async Task<List<ServerMoveBlockerDto>> GetBlockersAsync(
        Server server, int targetOrganizationId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        var id = server.Id;
        var blockers = new List<ServerMoveBlockerDto>();

        async Task AddAsync(ServerMoveBlockerKind kind, IQueryable<Found> query)
        {
            foreach (var found in await query.OrderBy(item => item.Name).ToListAsync(ct).ConfigureAwait(false))
                blockers.Add(new ServerMoveBlockerDto { Kind = kind, Name = found.Name, ProjectName = found.Project });
        }

        await AddAsync(ServerMoveBlockerKind.Project, db.ProjectServers
            .Where(link => link.ServerId == id && link.Project.OrganizationId != targetOrganizationId)
            .Select(link => new Found { Name = link.Project.Name }).Distinct()).ConfigureAwait(false);
        // The links of a retired server count too: they come back to life with its next installation.
        await AddAsync(ServerMoveBlockerKind.Environment, db.EnvironmentServers
            .IgnoreQueryFilters([ServerQueryFilters.ExcludeRetired])
            .Where(link => link.ServerId == id && link.Environment.ProjectId != null
                && link.Environment.Project!.OrganizationId != targetOrganizationId)
            .Select(link => new Found { Name = link.Environment.Name, Project = link.Environment.Project!.Name })).ConfigureAwait(false);
        await AddAsync(ServerMoveBlockerKind.AgentPool, db.AgentPoolServers
            .IgnoreQueryFilters([ServerQueryFilters.ExcludeRetired])
            .Where(link => link.ServerId == id && link.AgentPool.OrganizationId != targetOrganizationId)
            .Select(link => new Found { Name = link.AgentPool.Name })).ConfigureAwait(false);
        await AddAsync(ServerMoveBlockerKind.Vault, db.Vaults
            .Where(vault => vault.ProjectServer!.ServerId == id && vault.ProjectServer.Project.OrganizationId != targetOrganizationId)
            .Select(vault => new Found { Name = vault.Name, Project = vault.ProjectServer!.Project.Name })).ConfigureAwait(false);
        await AddAsync(ServerMoveBlockerKind.BackupPolicy, db.BackupPolicies
            .Where(policy => policy.ServerId == id && policy.Project.OrganizationId != targetOrganizationId)
            .Select(policy => new Found { Name = policy.Name, Project = policy.Project.Name })).ConfigureAwait(false);
        await AddAsync(ServerMoveBlockerKind.MonitoredApp, db.MonitoredApps
            .Where(app => app.ServerId == id && app.Project.OrganizationId != targetOrganizationId)
            .Select(app => new Found { Name = app.Name, Project = app.Project.Name })).ConfigureAwait(false);
        // A server's own AI task runs with a profile of the organization.
        await AddAsync(ServerMoveBlockerKind.AiTask, db.AiTaskDefinitions
            .Where(task => task.ServerId == id && task.Profile.OrganizationId != targetOrganizationId)
            .Select(task => new Found { Name = task.Name })).ConfigureAwait(false);
        await AddAsync(ServerMoveBlockerKind.Role, db.Roles
            .Where(role => role.OrganizationId != targetOrganizationId
                && (role.ResourcePermissions.Any(right => right.ResourceType == ResourceType.Server && right.ResourceId == id)
                    || role.PermissionGrants.Any(grant => grant.ResourceId == id && grant.PermissionKey.StartsWith("server."))))
            .Select(role => new Found { Name = role.Name })).ConfigureAwait(false);

        await AddPortReservationsAsync(id, targetOrganizationId, blockers, ct).ConfigureAwait(false);
        await AddVariableLibrariesAsync(server, blockers, ct).ConfigureAwait(false);
        await AddPipelinesAsync(server, blockers, ct).ConfigureAwait(false);
        await AddRunningWorkAsync(id, blockers, ct).ConfigureAwait(false);

        // One row per machine in an organization: a retired one is the row its reinstallation brings back.
        if (await ServersIncludingRetired.Where(other => other.Id != id && !other.MovedAway
                    && other.OrganizationId == targetOrganizationId && other.Hostname == server.Hostname)
                .Select(other => new { other.Name, Retired = other.DeletedAt != null })
                .FirstOrDefaultAsync(ct).ConfigureAwait(false) is { } sameMachine)
            blockers.Add(new ServerMoveBlockerDto
            {
                Kind = sameMachine.Retired ? ServerMoveBlockerKind.SameMachineRetired : ServerMoveBlockerKind.SameMachine,
                Name = sameMachine.Name
            });
        return blockers;
    }

    private async Task AddPortReservationsAsync(int id, int targetOrganizationId, List<ServerMoveBlockerDto> blockers, CancellationToken ct)
    {
        var reservations = await db.ServerPortReservations.AsNoTracking()
            .Where(port => port.ServerId == id && port.ProjectId != null && port.Project!.OrganizationId != targetOrganizationId)
            .OrderBy(port => port.Port)
            .Select(port => new { port.Port, Project = port.Project!.Name })
            .ToListAsync(ct).ConfigureAwait(false);
        blockers.AddRange(reservations.Select(port => new ServerMoveBlockerDto
        {
            Kind = ServerMoveBlockerKind.PortReservation,
            Name = port.Port.ToString(CultureInfo.InvariantCulture),
            ProjectName = port.Project
        }));
    }

    // A library reaches the server through its project server, or by naming it: DEPLOY_SERVER holds the server a deployment
    // runs on, and would silently point to nothing. A hand-written name counts whatever its letter case.
    // A third organization that happens to hold the same word does not use this server.
    private async Task AddVariableLibrariesAsync(Server server, List<ServerMoveBlockerDto> blockers, CancellationToken ct)
    {
        var (name, hostname) = (Lower(server.Name), Lower(server.Hostname));
        var libraries = await db.VariableLibraries.AsNoTracking()
            .Where(library => library.ProjectServer!.ServerId == server.Id
                || library.Entries.Any(entry => entry.Value.Trim().ToLower() == name || entry.Value.Trim().ToLower() == hostname))
            .Where(library => library.Project!.OrganizationId == server.OrganizationId
                || library.Environment!.Project!.OrganizationId == server.OrganizationId
                || library.ProjectServer!.Project.OrganizationId == server.OrganizationId)
            .OrderBy(library => library.Name)
            .Select(library => new
            {
                library.Name,
                Project = library.Project!.Name ?? library.Environment!.Project!.Name ?? library.ProjectServer!.Project.Name
            })
            .ToListAsync(ct).ConfigureAwait(false);
        blockers.AddRange(libraries.Select(library => new ServerMoveBlockerDto
        {
            Kind = ServerMoveBlockerKind.VariableLibrary,
            Name = library.Name,
            ProjectName = library.Project
        }));
    }

    // A pipeline reaches the server through its project server, or by naming it in its YAML ("agent: <name>", or the
    // variable "DEPLOY_SERVER: <name>").
    private async Task AddPipelinesAsync(Server server, List<ServerMoveBlockerDto> blockers, CancellationToken ct)
    {
        var (name, hostname) = (Lower(server.Name), Lower(server.Hostname));
        var candidates = await db.Pipelines.AsNoTracking()
            .Where(pipeline => pipeline.ProjectServer!.ServerId == server.Id
                || pipeline.YamlDefinition.ToLower().Contains(name) || pipeline.YamlDefinition.ToLower().Contains(hostname))
            .Where(pipeline => pipeline.Project!.OrganizationId == server.OrganizationId
                || pipeline.Environment!.Project!.OrganizationId == server.OrganizationId
                || pipeline.ProjectServer!.Project.OrganizationId == server.OrganizationId)
            .OrderBy(pipeline => pipeline.Name)
            .Select(pipeline => new
            {
                pipeline.Name,
                pipeline.YamlDefinition,
                Linked = pipeline.ProjectServer!.ServerId == server.Id,
                Project = pipeline.Project!.Name ?? pipeline.Environment!.Project!.Name ?? pipeline.ProjectServer!.Project.Name
            })
            .ToListAsync(ct).ConfigureAwait(false);
        blockers.AddRange(candidates
            .Where(pipeline => pipeline.Linked || NamesServer(pipeline.YamlDefinition, server.Name, server.Hostname))
            .Select(pipeline => new ServerMoveBlockerDto
            {
                Kind = ServerMoveBlockerKind.Pipeline,
                Name = pipeline.Name,
                ProjectName = pipeline.Project
            }));
    }

    private static string Lower(string name) => name.Trim().ToLowerInvariant();

    /// <summary>True when the YAML gives <paramref name="serverName"/>, whatever the letter case, as an <c>agent</c>, as the
    /// default of the <c>deployServer</c> parameter or as the variable <c>DEPLOY_SERVER</c> (which may also hold the
    /// <paramref name="hostname"/>): on a line of its own, or inside braces.</summary>
    internal static bool NamesServer(string yaml, string serverName, string hostname)
    {
        const string quote = @"[""']?";
        var name = Regex.Escape(serverName.Trim());
        var entry = $"{quote}(((agent|default|deployServer){quote}\\s*:\\s*{quote}{name})"
            + $"|(DEPLOY_SERVER{quote}\\s*:\\s*{quote}({name}|{Regex.Escape(hostname.Trim())}))){quote}\\s*";
        return Regex.IsMatch(yaml,
            $@"^[\s-]*{entry}(#.*)?\r?$|[{{,]\s*{entry}[}},]",
            RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(2));
    }

    private async Task AddRunningWorkAsync(int id, List<ServerMoveBlockerDto> blockers, CancellationToken ct)
    {
        var tasks = await db.Tasks.AsNoTracking()
            .Where(task => task.ServerId == id && Unfinished.Contains(task.Status))
            .OrderBy(task => task.Id)
            .Select(task => task.Name)
            .ToListAsync(ct).ConfigureAwait(false);
        // A step already placed on the server whose task is not written yet.
        var steps = await db.PipelineStepRuns.AsNoTracking()
            .Where(step => step.ServerId == id && step.TaskId == null && Unfinished.Contains(step.Status))
            .OrderBy(step => step.Id)
            .Select(step => step.StepName)
            .ToListAsync(ct).ConfigureAwait(false);
        blockers.AddRange(tasks.Concat(steps).Select(name => new ServerMoveBlockerDto { Kind = ServerMoveBlockerKind.RunningTask, Name = name }));

        blockers.AddRange((await db.AgentUpdateRequests.AsNoTracking()
                .Where(request => request.ServerId == id && request.IsActive)
                .Select(request => request.TargetVersion)
                .ToListAsync(ct).ConfigureAwait(false))
            .Select(version => new ServerMoveBlockerDto { Kind = ServerMoveBlockerKind.AgentUpdate, Name = version }));
    }

    public async Task<ServerMoveOutcome> MoveAsync(
        Server server, int targetOrganizationId, DateTime movedAt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        // The row lock and the transaction are what makes a move safe: there is no version of it without them.
        if (!db.Database.IsRelational())
            throw new InvalidOperationException("Moving a server requires a relational database.");
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        // The UPDATE takes the row lock a new task also needs (ServerTaskNumbering). A second move waits here, then no longer
        // finds the server in the organization it read.
        var moved = await ServersIncludingRetired
            .Where(row => row.Id == server.Id && row.OrganizationId == server.OrganizationId && !row.MovedAway)
            .ExecuteUpdateAsync(set => set
                .SetProperty(row => row.UpdatedAt, movedAt), ct).ConfigureAwait(false);
        if (moved == 0) return ServerMoveOutcome.AlreadyMoved;
        if ((await GetBlockersAsync(server, targetOrganizationId, ct).ConfigureAwait(false)).Count > 0)
            return ServerMoveOutcome.InUse;

        await LeaveHistoryAsync(server, movedAt, ct).ConfigureAwait(false);
        await ServersIncludingRetired.Where(row => row.Id == server.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.OrganizationId, targetOrganizationId), ct).ConfigureAwait(false);
        await transaction.CommitUncancellableAsync(ct).ConfigureAwait(false);
        return ServerMoveOutcome.Moved;
    }

    /// <summary>What the server did for the organization it leaves (its tasks and their logs, the steps of the runs, its
    /// alerts, its agent updates, the token that installed it) stays there, on a retired row that no reinstallation brings
    /// back.</summary>
    private async Task LeaveHistoryAsync(Server server, DateTime movedAt, CancellationToken ct)
    {
        var id = server.Id;
        if (!await HasHistoryAsync(id, ct).ConfigureAwait(false)) return;

        var trace = new Server
        {
            Name = server.Name,
            Hostname = server.Hostname,
            OsDescription = server.OsDescription,
            OsType = server.OsType,
            Type = server.Type,
            Status = ServerStatus.Offline,
            LastHeartbeat = server.LastHeartbeat,
            Tags = server.Tags,
            CreatedAt = server.CreatedAt,
            UpdatedAt = movedAt,
            DeletedAt = movedAt,
            MovedAway = true,
            TaskCounter = server.TaskCounter,
            OrganizationId = server.OrganizationId
        };
        db.Servers.Add(trace);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        // A long history is updated in one statement each.
        if (db.Database.IsRelational()) db.Database.SetCommandTimeout(TimeSpan.FromMinutes(2));
        await db.Tasks.Where(row => row.ServerId == id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.ServerId, trace.Id), ct).ConfigureAwait(false);
        await db.PipelineStepRuns.Where(row => row.ServerId == id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.ServerId, (int?)trace.Id), ct).ConfigureAwait(false);
        // The server's own rules follow it: a past alert keeps the name of its rule, not the link.
        await db.AlertOccurrences.Where(row => row.ServerId == id && row.AlertRule!.ServerId == id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.AlertRuleId, (int?)null), ct).ConfigureAwait(false);
        await db.AlertOccurrences.Where(row => row.ServerId == id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.ServerId, (int?)trace.Id), ct).ConfigureAwait(false);
        await db.AgentUpdateRequests.Where(row => row.ServerId == id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.ServerId, trace.Id), ct).ConfigureAwait(false);
        await db.RegistrationTokens.Where(row => row.UsedByServerId == id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.UsedByServerId, (int?)trace.Id), ct).ConfigureAwait(false);
        // The schedule follows; the tasks it remembers do not.
        await db.ServerRebootSchedules.Where(row => row.ServerId == id)
            .ExecuteUpdateAsync(set => set
                .SetProperty(row => row.LastTaskId, (int?)null)
                .SetProperty(row => row.UpdateTaskId, (int?)null), ct).ConfigureAwait(false);
    }

    private async Task<bool> HasHistoryAsync(int id, CancellationToken ct) =>
        await db.Tasks.AnyAsync(row => row.ServerId == id, ct).ConfigureAwait(false)
        || await db.PipelineStepRuns.AnyAsync(row => row.ServerId == id, ct).ConfigureAwait(false)
        || await db.AlertOccurrences.AnyAsync(row => row.ServerId == id, ct).ConfigureAwait(false)
        || await db.AgentUpdateRequests.AnyAsync(row => row.ServerId == id, ct).ConfigureAwait(false)
        || await db.RegistrationTokens.AnyAsync(row => row.UsedByServerId == id, ct).ConfigureAwait(false);

    private sealed class Found
    {
        public string Name { get; init; } = string.Empty;
        public string? Project { get; init; }
    }
}
