// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// O-36 on a real PostgreSQL: a runner whose system updates run (an open update order, or the agent saying the update
/// unit still runs) is left out of a free runner choice, so the stage goes to another runner, while a stage bound to it
/// still finds it and waits there. The in-memory tests exercise the decision; this one proves Npgsql translates the
/// negated predicate (a column and a correlated EXISTS on the server's tasks) and that the migration adds the column.
/// </summary>
public sealed class PipelineRunnerSystemUpdateIntegrationTests(PostgresFixture fixture) : RelationalTestBase(fixture)
{
    [Fact]
    public async Task AFreeChoice_SkipsTheRunnersWhoseSystemUpdatesRun_ABoundStageStillFindsThem()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;

        int organizationId, ordered, unitRunning, free;
        await using (var seed = NewContext())
        {
            var organization = new Organization { Name = "Fleet", Slug = $"fleet-{Guid.NewGuid():N}"[..20] };
            seed.Organizations.Add(organization);
            await seed.SaveChangesAsync(ct);
            var orderedHost = NewServer(organization.Id, "a-ordered", systemUpdateRunning: false);
            var runningHost = NewServer(organization.Id, "b-unit-running", systemUpdateRunning: true);
            var freeHost = NewServer(organization.Id, "c-free", systemUpdateRunning: false);
            seed.Servers.AddRange(orderedHost, runningHost, freeHost);
            await seed.SaveChangesAsync(ct);
            seed.Tasks.Add(new ServerTask
            {
                ServerId = orderedHost.Id,
                Name = ServerTaskNames.SystemUpdateBeforeReboot,
                Operation = OperationKind.SystemUpdateBeforeReboot,
                Status = TaskExecutionStatus.Running
            });
            // An update order that ended long ago, and ordinary work, do not count.
            seed.Tasks.Add(new ServerTask
            {
                ServerId = freeHost.Id,
                Name = ServerTaskNames.SystemUpdateBeforeReboot,
                Operation = OperationKind.SystemUpdateBeforeReboot,
                Status = TaskExecutionStatus.Success
            });
            seed.Tasks.Add(new ServerTask
            {
                ServerId = freeHost.Id,
                Name = "build",
                Operation = OperationKind.PipelineDeploy,
                Status = TaskExecutionStatus.Running
            });
            await seed.SaveChangesAsync(ct);
            (organizationId, ordered, unitRunning, free) = (organization.Id, orderedHost.Id, runningHost.Id, freeHost.Id);
        }

        await using var db = NewContext();
        var resolver = new PipelineServerResolver(db);
        var needs = new RunnerPlacementNeeds(OsType.Unknown, false, false, false);

        Assert.Equal(free, (await resolver.FindAnyOnlineRunnerAsync(organizationId, ct: ct))?.Id);
        Assert.Equal(free, (await resolver.FindOnlineRunnerAmongAsync([ordered, unitRunning, free], needs, ct))?.Id);
        Assert.Equal([free], await resolver.FilterAvailableRunnerIdsAsync([ordered, unitRunning, free], needs, ct));
        Assert.True(await resolver.IsUnderMaintenanceAsync(ordered, ct));
        Assert.True(await resolver.IsUnderMaintenanceAsync(unitRunning, ct));
        Assert.False(await resolver.IsUnderMaintenanceAsync(free, ct));
        Assert.Equal(ordered, (await resolver.FindOnlineServerByIdAsync(ordered, ct: ct))?.Id);
        // The dispatch reads a bound runner with its maintenance state in one statement: the same rule, translated by
        // PostgreSQL.
        Assert.Equal((ordered, true), await RunnerStateAsync(resolver, ordered, ct));
        Assert.Equal((unitRunning, true), await RunnerStateAsync(resolver, unitRunning, ct));
        Assert.Equal((free, false), await RunnerStateAsync(resolver, free, ct));
    }

    private static async Task<(int? Id, bool? UnderMaintenance)> RunnerStateAsync(
        PipelineServerResolver resolver, int serverId, CancellationToken ct) =>
        await resolver.FindOnlineRunnerByIdAsync(serverId, ct: ct) is { } runner
            ? (runner.Server.Id, runner.UnderMaintenance)
            : (null, null);

    private static Server NewServer(int organizationId, string name, bool systemUpdateRunning) => new()
    {
        OrganizationId = organizationId,
        Name = name,
        Hostname = $"{name}.local",
        Status = ServerStatus.Online,
        PipelineRunnerEnabled = true,
        SystemUpdateRunning = systemUpdateRunning,
        AgentProtocolVersion = AgentProtocol.MaximumSupportedVersion,
        AgentCapabilitiesJson = $"[\"{AgentCapabilities.PipelineBuild}\"]",
    };
}
