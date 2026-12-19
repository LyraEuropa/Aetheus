// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.IntegrationTests;

public sealed class AgentTaskSessionLeaseIntegrationTests(PostgresFixture fixture) : RelationalTestBase(fixture)
{
    [Fact]
    public async Task ConcurrentSessions_OnlyOneClaims_AndSupersededTokenCannotMutate()
    {
        await ResetAndMigrateAsync();
        int serverId;

        await using (var seed = NewContext())
        {
            var organization = new Organization
            {
                Name = "Lease test",
                Slug = $"lease-{Guid.NewGuid():N}"
            };
            seed.Organizations.Add(organization);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);

            var server = new Server
            {
                Name = "lease-server",
                Hostname = "lease-host",
                OrganizationId = organization.Id,
                Status = ServerStatus.Online,
                AgentProtocolVersion = AgentProtocol.CurrentVersion,
                AgentCapabilitiesJson = "[\"shell.execute\"]"
            };
            seed.Servers.Add(server);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
            serverId = server.Id;

            seed.Tasks.AddRange(Enumerable.Range(1, 3).Select(index => new ServerTask
            {
                ServerId = server.Id,
                Name = $"task-{index}",
                Command = "echo",
                Status = TaskExecutionStatus.Pending
            }));
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        const string sessionA = "11111111111111111111111111111111";
        const string sessionB = "22222222222222222222222222222222";
        await using var dbA = new AppDbContext(BuildOptions());
        await using var dbB = new AppDbContext(BuildOptions());
        var repositoryA = new TaskRepository(dbA, TimeProvider.System);
        var repositoryB = new TaskRepository(dbB, TimeProvider.System);

        var claims = await Task.WhenAll(
            repositoryA.ClaimPendingTasksAsync(
                serverId, 2, sessionA, ct: TestContext.Current.CancellationToken),
            repositoryB.ClaimPendingTasksAsync(
                serverId, 2, sessionB, ct: TestContext.Current.CancellationToken));
        var claimA = claims[0];
        var claimB = claims[1];

        var winningTasks = claimA.Count > 0 ? claimA : claimB;
        var winningRepository = claimA.Count > 0 ? repositoryA : repositoryB;
        var winningSession = claimA.Count > 0 ? sessionA : sessionB;
        var losingRepository = claimA.Count > 0 ? repositoryB : repositoryA;
        var losingSession = claimA.Count > 0 ? sessionB : sessionA;
        Assert.Equal(2, winningTasks.Count);
        Assert.Empty(claimA.Count > 0 ? claimB : claimA);
        Assert.All(winningTasks, task => Assert.Equal(1, task.AssignedAgentSessionFencingToken));

        Assert.True(await winningRepository.TryStartTaskWithLeaseAsync(
            winningTasks[0],
            winningSession,
            1,
            DateTime.UtcNow,
            TestContext.Current.CancellationToken));

        await using (var expire = NewContext())
        {
            await expire.Servers
                .Where(server => server.Id == serverId)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(
                        server => server.AgentSessionLeaseExpiresAt,
                        DateTime.UtcNow.AddMinutes(-1)),
                    TestContext.Current.CancellationToken);
        }
        var replacementTasks = await losingRepository.ClaimPendingTasksAsync(
            serverId, 1, losingSession, ct: TestContext.Current.CancellationToken);
        var replacementTask = Assert.Single(replacementTasks);
        Assert.Equal(2, replacementTask.AssignedAgentSessionFencingToken);

        Assert.False(await winningRepository.TryStartTaskWithLeaseAsync(
            winningTasks[1],
            winningSession,
            1,
            DateTime.UtcNow,
            TestContext.Current.CancellationToken));
        Assert.False(await winningRepository.TryCompleteTaskWithLeaseAsync(
            winningTasks[0],
            winningSession,
            1,
            TaskExecutionStatus.Success,
            0,
            DateTime.UtcNow,
            "{}",
            null,
            TestContext.Current.CancellationToken));
        Assert.False(await winningRepository.HasCurrentAgentLeaseAsync(
            winningTasks[0].Id,
            serverId,
            winningSession,
            1,
            TestContext.Current.CancellationToken));
        Assert.True(await losingRepository.HasCurrentAgentLeaseAsync(
            replacementTask.Id,
            serverId,
            losingSession,
            2,
            TestContext.Current.CancellationToken));

        await using var verification = NewContext();
        var persisted = await verification.Servers.AsNoTracking()
            .SingleAsync(server => server.Id == serverId, TestContext.Current.CancellationToken);
        Assert.Equal(losingSession, persisted.AgentSessionId);
        Assert.Equal(2, persisted.AgentSessionFencingToken);
    }

    /// <summary>Verifies on PostgreSQL that reclaiming an expired lease for the same agent session
    /// preserves its fencing token and running-task ownership.</summary>
    /// <summary>R-2: polling inside a lease that has most of its duration left commits no write (the row version
    /// <c>xmin</c> does not move), and the poll that finds less than 90 s left renews it.</summary>
    [Fact]
    public async Task PollingInsideALiveLease_WritesNothing_AndTheLeaseIsRenewedWhenItRunsLow()
    {
        await ResetAndMigrateAsync();
        int serverId;
        await using (var seed = NewContext())
        {
            var organization = new Organization { Name = "Quiet poll", Slug = $"quiet-{Guid.NewGuid():N}" };
            seed.Organizations.Add(organization);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
            var server = new Server
            {
                Name = "quiet-server",
                Hostname = "quiet-host",
                OrganizationId = organization.Id,
                Status = ServerStatus.Online,
                AgentProtocolVersion = AgentProtocol.CurrentVersion
            };
            seed.Servers.Add(server);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
            serverId = server.Id;
        }

        const string session = "44444444444444444444444444444444";
        await using var db = new AppDbContext(BuildOptions());
        var repository = new TaskRepository(db, TimeProvider.System);
        var ct = TestContext.Current.CancellationToken;

        await repository.ClaimPendingTasksAsync(serverId, 1, session, ct: ct);
        var firstVersion = await RowVersionAsync(serverId);
        for (var poll = 0; poll < 3; poll++)
            await repository.ClaimPendingTasksAsync(serverId, 1, session, ct: ct);

        Assert.Equal(firstVersion, await RowVersionAsync(serverId));

        await using (var running = NewContext())
        {
            await running.Servers.Where(server => server.Id == serverId).ExecuteUpdateAsync(
                setters => setters.SetProperty(
                    server => server.AgentSessionLeaseExpiresAt, DateTime.UtcNow.AddSeconds(60)), ct);
        }
        var lowVersion = await RowVersionAsync(serverId);

        await repository.ClaimPendingTasksAsync(serverId, 1, session, ct: ct);

        Assert.NotEqual(lowVersion, await RowVersionAsync(serverId));
        await using var verification = NewContext();
        var persisted = await verification.Servers.AsNoTracking().SingleAsync(server => server.Id == serverId, ct);
        Assert.True(persisted.AgentSessionLeaseExpiresAt > DateTime.UtcNow.AddSeconds(100));
        Assert.Equal(1, persisted.AgentSessionFencingToken);
    }

    private async Task<string> RowVersionAsync(int serverId)
    {
        await using var db = NewContext();
        return await db.Database
            .SqlQuery<string>($"""SELECT xmin::text AS "Value" FROM "Servers" WHERE "Id" = {serverId}""")
            .SingleAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ReclaimingALapsedLeaseWithTheSameSession_KeepsTheTokenAndTheRunningTask()
    {
        await ResetAndMigrateAsync();
        int serverId;

        await using (var seed = NewContext())
        {
            var organization = new Organization
            {
                Name = "Lapsed lease test",
                Slug = $"lapsed-{Guid.NewGuid():N}"
            };
            seed.Organizations.Add(organization);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);

            var server = new Server
            {
                Name = "lapsed-server",
                Hostname = "lapsed-host",
                OrganizationId = organization.Id,
                Status = ServerStatus.Online,
                AgentProtocolVersion = AgentProtocol.CurrentVersion,
                AgentCapabilitiesJson = "[\"shell.execute\"]"
            };
            seed.Servers.Add(server);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
            serverId = server.Id;

            seed.Tasks.AddRange(
                new ServerTask
                {
                    ServerId = server.Id,
                    Name = "Package the exact validated application",
                    Command = "build",
                    Status = TaskExecutionStatus.Pending
                },
                new ServerTask
                {
                    ServerId = server.Id,
                    Name = "queued behind the build",
                    Command = "echo",
                    Status = TaskExecutionStatus.Pending
                });
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        const string session = "33333333333333333333333333333333";
        await using var db = new AppDbContext(BuildOptions());
        var repository = new TaskRepository(db, TimeProvider.System);

        var claimed = await repository.ClaimPendingTasksAsync(
            serverId, 1, session, ct: TestContext.Current.CancellationToken);
        var buildTask = Assert.Single(claimed);
        Assert.Equal(1, buildTask.AssignedAgentSessionFencingToken);
        Assert.True(await repository.TryStartTaskWithLeaseAsync(
            buildTask, session, 1, DateTime.UtcNow, TestContext.Current.CancellationToken));

        // The build runs long enough that the poll loop misses the two-minute renewal window.
        await using (var expire = NewContext())
        {
            await expire.Servers
                .Where(server => server.Id == serverId)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(
                        server => server.AgentSessionLeaseExpiresAt,
                        DateTime.UtcNow.AddMinutes(-1)),
                    TestContext.Current.CancellationToken);
        }

        // The very same process polls again and reclaims its own lapsed lease.
        await repository.ClaimPendingTasksAsync(
            serverId, 1, session, ct: TestContext.Current.CancellationToken);

        await using (var verification = NewContext())
        {
            var persisted = await verification.Servers.AsNoTracking()
                .SingleAsync(server => server.Id == serverId, TestContext.Current.CancellationToken);
            Assert.Equal(session, persisted.AgentSessionId);
            Assert.Equal(1, persisted.AgentSessionFencingToken);
            Assert.True(persisted.AgentSessionLeaseExpiresAt > DateTime.UtcNow);
        }

        // The running build is not orphaned work, so it never reaches the superseded sweep, its log
        // batches stay authorised and its completion is accepted instead of answered 409.
        Assert.Empty(await repository.GetTasksFromSupersededAgentSessionsAsync(
            TestContext.Current.CancellationToken));
        Assert.True(await repository.HasCurrentAgentLeaseAsync(
            buildTask.Id, serverId, session, 1, TestContext.Current.CancellationToken));
        Assert.True(await repository.TryCompleteTaskWithLeaseAsync(
            buildTask,
            session,
            1,
            TaskExecutionStatus.Success,
            0,
            DateTime.UtcNow,
            "{}",
            null,
            TestContext.Current.CancellationToken));
    }

    // R-30 on PostgreSQL: the candidate projection that reads a host shell step's environment only when the
    // agent's build lease is busy translates, and a container step (which never takes the lease) stays claimable.
    [Fact]
    public async Task ClaimWithTheBuildLeaseBusy_LeavesOnlyTheHostBuildStepPending()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        int serverId;
        int hostBuildId;
        await using (var seed = NewContext())
        {
            var organization = new Organization { Name = "Busy build lease", Slug = $"busy-{Guid.NewGuid():N}" };
            seed.Organizations.Add(organization);
            await seed.SaveChangesAsync(ct);
            var server = new Server
            {
                Name = "busy-server",
                Hostname = "busy-host",
                OrganizationId = organization.Id,
                Status = ServerStatus.Online,
                AgentProtocolVersion = AgentProtocol.CurrentVersion,
                AgentCapabilitiesJson = "[\"shell.execute\"]"
            };
            seed.Servers.Add(server);
            await seed.SaveChangesAsync(ct);
            serverId = server.Id;
            var start = DateTime.UtcNow.AddMinutes(-10);
            var hostBuild = new ServerTask
            {
                ServerId = serverId,
                Name = "Verify the payload carries its three seals",
                Command = "verify",
                Status = TaskExecutionStatus.Pending,
                EnvironmentVariables = "{\"AETHEUS_EXECUTION_ROLE\":\"build\"}",
                CreatedAt = start
            };
            seed.Tasks.AddRange(
                hostBuild,
                new ServerTask
                {
                    ServerId = serverId,
                    Name = "containerised build step",
                    Command = "make",
                    Status = TaskExecutionStatus.Pending,
                    ContainerImage = "mcr.microsoft.com/dotnet/sdk:11.0",
                    EnvironmentVariables = "{\"AETHEUS_EXECUTION_ROLE\":\"build\"}",
                    CreatedAt = start.AddMinutes(1)
                },
                new ServerTask
                {
                    ServerId = serverId,
                    Name = "queued behind the build",
                    Command = "echo",
                    Status = TaskExecutionStatus.Pending,
                    CreatedAt = start.AddMinutes(2)
                });
            await seed.SaveChangesAsync(ct);
            hostBuildId = hostBuild.Id;
        }

        await using var db = new AppDbContext(BuildOptions());
        var claimed = await new TaskRepository(db, TimeProvider.System).ClaimPendingTasksAsync(
            serverId, 2, "44444444444444444444444444444444", excludeBuildWork: true, ct: ct);

        Assert.Equal(["containerised build step", "queued behind the build"], claimed.Select(task => task.Name));
        await using var verification = NewContext();
        Assert.Equal(
            TaskExecutionStatus.Pending,
            (await verification.Tasks.AsNoTracking().SingleAsync(task => task.Id == hostBuildId, ct)).Status);
    }

    // R-57 on PostgreSQL: an agent that does not send excludeBuildWork runs a build-role step; the query that
    // reads the session's active host steps translates, and the free slot goes to the non-build step instead
    // of to the two queued builds that would only wait for the lease.
    [Fact]
    public async Task ClaimWhileTheSessionRunsABuild_GivesTheFreeSlotToTheNonBuildStep()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        const string session = "55555555555555555555555555555555";
        int serverId;
        await using (var seed = NewContext())
        {
            var organization = new Organization { Name = "Old agent build", Slug = $"old-{Guid.NewGuid():N}" };
            seed.Organizations.Add(organization);
            await seed.SaveChangesAsync(ct);
            var server = new Server
            {
                Name = "old-agent-server",
                Hostname = "old-agent-host",
                OrganizationId = organization.Id,
                Status = ServerStatus.Online,
                AgentProtocolVersion = AgentProtocol.CurrentVersion,
                AgentCapabilitiesJson = "[\"shell.execute\"]"
            };
            seed.Servers.Add(server);
            await seed.SaveChangesAsync(ct);
            serverId = server.Id;
            // The context stamps CreatedAt on insert, so the four rows tie: the outcome must not depend on their order.
            const string buildRole = "{\"AETHEUS_EXECUTION_ROLE\":\"build\"}";
            seed.Tasks.AddRange(
                new ServerTask
                {
                    ServerId = serverId,
                    Name = "Run project QA commands",
                    Command = "qa",
                    Status = TaskExecutionStatus.Running,
                    AssignedAgentSessionId = session,
                    StartedAt = DateTime.UtcNow.AddMinutes(-40),
                    EnvironmentVariables = buildRole
                },
                new ServerTask
                {
                    ServerId = serverId,
                    Name = "Look for the SDK manifest",
                    Command = "find",
                    Status = TaskExecutionStatus.Pending,
                    EnvironmentVariables = buildRole
                },
                new ServerTask
                {
                    ServerId = serverId,
                    Name = "Run project CI commands",
                    Command = "ci",
                    Status = TaskExecutionStatus.Pending,
                    EnvironmentVariables = buildRole
                },
                new ServerTask
                {
                    ServerId = serverId,
                    Name = "Clone Repository",
                    Command = "clone",
                    Status = TaskExecutionStatus.Pending
                });
            await seed.SaveChangesAsync(ct);
        }

        await using var db = new AppDbContext(BuildOptions());
        var claimed = await new TaskRepository(db, TimeProvider.System).ClaimPendingTasksAsync(
            serverId, 1, session, ct: ct);

        Assert.Equal("Clone Repository", Assert.Single(claimed).Name);
        await using var verification = NewContext();
        Assert.Equal(2, await verification.Tasks.CountAsync(
            task => task.ServerId == serverId && task.Status == TaskExecutionStatus.Pending, ct));
    }
}
