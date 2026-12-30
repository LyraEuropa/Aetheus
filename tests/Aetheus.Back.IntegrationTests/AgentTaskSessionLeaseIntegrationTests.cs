// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Artifacts;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Logs;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Components.Tasks.Events;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services;
using Aetheus.Back.Services.DomainEvents;
using Aetheus.Back.Tests;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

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

    // A29-4 on PostgreSQL: of two old claims of the same session, the one the agent does not hold is queued and claimed
    // again by the same poll, under its token; the one it holds and the one it started are left alone.
    [Fact]
    public async Task ClaimNamingTheHeldTasks_HandsOutAgainOnlyTheClaimTheAgentNeverReceived()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        const string session = "66666666666666666666666666666666";
        int serverId;
        await using (var seed = NewContext())
        {
            var organization = new Organization { Name = "Lost claim", Slug = $"lost-{Guid.NewGuid():N}" };
            seed.Organizations.Add(organization);
            await seed.SaveChangesAsync(ct);
            var server = new Server
            {
                Name = "lost-claim-server",
                Hostname = "lost-claim-host",
                OrganizationId = organization.Id,
                Status = ServerStatus.Online,
                AgentProtocolVersion = AgentProtocol.CurrentVersion,
                AgentCapabilitiesJson = "[\"shell.execute\"]"
            };
            seed.Servers.Add(server);
            await seed.SaveChangesAsync(ct);
            serverId = server.Id;
            seed.Tasks.AddRange(new[] { "lost", "held", "started" }.Select(name => new ServerTask
            {
                ServerId = serverId,
                Name = name,
                Command = "echo",
                Status = TaskExecutionStatus.Pending
            }));
            await seed.SaveChangesAsync(ct);
        }

        await using var db = new AppDbContext(BuildOptions());
        var repository = new TaskRepository(db, TimeProvider.System);
        var first = await repository.ClaimPendingTasksAsync(serverId, 3, session, heldTaskIds: [], ct: ct);
        Assert.Equal(3, first.Count);
        Assert.True(await repository.TryStartTaskWithLeaseAsync(
            first.Single(task => task.Name == "started"), session, 1, DateTime.UtcNow, ct));
        await using (var age = NewContext())
            await age.Tasks.ExecuteUpdateAsync(
                setters => setters.SetProperty(task => task.AssignedAt, DateTime.UtcNow.AddSeconds(-31)), ct);
        var heldId = first.Single(task => task.Name == "held").Id;
        db.ChangeTracker.Clear();

        var second = await repository.ClaimPendingTasksAsync(serverId, 1, session, heldTaskIds: [heldId], ct: ct);

        var recovered = Assert.Single(second);
        Assert.Equal("lost", recovered.Name);
        Assert.Equal(1, recovered.AssignedAgentSessionFencingToken);
        Assert.True(recovered.AssignedAt > DateTime.UtcNow.AddSeconds(-20));
        await using var verification = NewContext();
        Assert.Equal(recovered.Id, Assert.Single(await verification.TaskLogs.AsNoTracking().ToListAsync(ct)).TaskId);
        var states = await verification.Tasks.AsNoTracking().ToDictionaryAsync(task => task.Name, task => task.Status, ct);
        Assert.Equal(TaskExecutionStatus.Assigned, states["held"]);
        Assert.Equal(TaskExecutionStatus.Running, states["started"]);
    }

    // A29-4 on PostgreSQL, with the real watchdog: a claim whose answer is lost every time must not go back to the queue for
    // ever. The agent polls every 10 s, never holds the task, and the task still ends by itself.
    [Fact]
    public async Task AClaimLostEveryTime_EndsInTimeout_InABoundedTime()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        var serverId = await SeedPollingServerAsync("always-lost");
        await using (var seed = NewContext())
        {
            seed.Tasks.Add(new ServerTask { ServerId = serverId, Name = "always lost", Command = "echo" });
            await seed.SaveChangesAsync(ct);
        }
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var services = new ServiceCollection()
            .AddScoped(_ => NewContext())
            .AddScoped<ITaskRepository>(scope => new TaskRepository(scope.GetRequiredService<AppDbContext>(), clock))
            .BuildServiceProvider();
        var watchdog = new TaskTimeoutService(
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TaskTimeoutService>.Instance,
            Options.Create(new BackgroundServicesOptions()), HubDouble<ServerHub>(), clock, LeaderLeaseDouble.Leader());

        var status = TaskExecutionStatus.Pending;
        var elapsed = TimeSpan.Zero;
        for (; elapsed < TimeSpan.FromMinutes(20) && status != TaskExecutionStatus.Timeout; elapsed += TimeSpan.FromSeconds(10))
        {
            await using (var db = NewContext())
                await new TaskRepository(db, clock).ClaimPendingTasksAsync(
                    serverId, 1, "77777777777777777777777777777777", heldTaskIds: [], ct: ct);
            await watchdog.CheckStaleTasksAsync(ct);
            clock.Advance(TimeSpan.FromSeconds(10));
            await using var read = NewContext();
            status = await read.Tasks.Select(task => task.Status).SingleAsync(ct);
        }

        Assert.Equal(TaskExecutionStatus.Timeout, status);
        Assert.InRange(elapsed, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));
        await using var verification = NewContext();
        var lines = await verification.TaskLogs.AsNoTracking().OrderBy(log => log.Id).Select(log => log.Message).ToListAsync(ct);
        Assert.Equal(4, lines.Count);
        Assert.All(lines.Take(3), line => Assert.StartsWith("[claim] ", line, StringComparison.Ordinal));
        Assert.StartsWith("[timeout] ", lines[3], StringComparison.Ordinal);
    }

    // The environment of one task cannot be decrypted: every claim of the server answered 500, so the tasks beside it were
    // lost with it. A host step is read while the tasks are chosen, a container step only once it is assigned.
    [Theory]
    [InlineData(null)]
    [InlineData("alpine:3.22")]
    public async Task AnUnreadableEnvironment_FailsItsOwnStep_AndTheOtherTaskIsHandedOut(string? containerImage)
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        var serverId = await SeedPollingServerAsync("unreadable");
        int runId;
        await using (var seed = NewContext())
        {
            var organizationId = await seed.Servers.Where(server => server.Id == serverId).Select(server => server.OrganizationId).SingleAsync(ct);
            var pipeline = new Pipeline
            {
                Name = "pipeline",
                Project = new Project { Name = "Project", OrganizationId = organizationId },
                YamlDefinition = "name: pipeline\nstages: []"
            };
            var run = new PipelineRun { Pipeline = pipeline, Status = PipelineStatus.Running, AdditionalVariablesJson = "{}" };
            var step = new PipelineStepRun
            {
                PipelineRun = run,
                StageName = "work",
                StepName = "unreadable",
                Status = TaskExecutionStatus.Assigned,
                ServerId = serverId
            };
            seed.PipelineStepRuns.Add(step);
            await seed.SaveChangesAsync(ct);
            runId = run.Id;
            seed.Tasks.AddRange(
                new ServerTask
                {
                    ServerId = serverId,
                    Name = "unreadable",
                    Command = "echo",
                    ContainerImage = containerImage,
                    EnvironmentVariables = Encryption("another-key-than-the-one-in-use!!").EncryptValue("{\"A\":\"1\"}"),
                    PipelineRunId = runId,
                    PipelineStepRunId = step.Id
                },
                new ServerTask { ServerId = serverId, Name = "readable", Command = "echo" });
            await seed.SaveChangesAsync(ct);
        }
        var encryption = Encryption("the-key-in-use-by-the-control-plane");
        var events = Substitute.For<IDomainEventDispatcher>();
        var logs = Substitute.For<ILogService>();
        logs.GetTaskOutputVariableLinesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        await using var db = NewContext();
        var service = new TaskService(
            new TaskRepository(db, TimeProvider.System, encryption), logs, HubDouble<PipelineHub>(), HubDouble<ServerHub>(),
            Substitute.For<IAuditService>(), TimeProvider.System, encryption, Substitute.For<IArtifactService>(),
            Substitute.For<ITaskQueueNotifier>(), NullLogger<TaskService>.Instance, events);

        var handedOut = await service.GetPendingTasksAsync(
            serverId, 5, "88888888888888888888888888888888", heldTaskIds: [], ct: ct);

        Assert.Equal("readable", Assert.Single(handedOut).Name);
        await using var verification = NewContext();
        var tasks = await verification.Tasks.AsNoTracking().ToDictionaryAsync(task => task.Name, ct);
        Assert.Equal(TaskExecutionStatus.Assigned, tasks["readable"].Status);
        Assert.Equal(TaskExecutionStatus.Failed, tasks["unreadable"].Status);
        Assert.Null(tasks["unreadable"].StartedAt);
        Assert.Contains("could not be decrypted", tasks["unreadable"].FailureReason, StringComparison.Ordinal);
        Assert.Equal(TaskExecutionStatus.Failed, (await verification.PipelineStepRuns.AsNoTracking().SingleAsync(ct)).Status);
        await events.Received(1).DispatchStrictAsync(
            Arg.Is<PipelineStepTaskCompletedEvent>(e => e.PipelineRunId == runId && e.TaskStatus == TaskExecutionStatus.Failed),
            Arg.Any<CancellationToken>());
    }

    private async Task<int> SeedPollingServerAsync(string name)
    {
        await using var seed = NewContext();
        var organization = new Organization { Name = name, Slug = $"{name}-{Guid.NewGuid():N}" };
        seed.Organizations.Add(organization);
        await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        var server = new Server
        {
            Name = name,
            Hostname = name,
            OrganizationId = organization.Id,
            Status = ServerStatus.Online,
            AgentProtocolVersion = AgentProtocol.CurrentVersion,
            AgentCapabilitiesJson = "[\"shell.execute\"]"
        };
        seed.Servers.Add(server);
        await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        return server.Id;
    }

    private static IHubContext<THub> HubDouble<THub>() where THub : Hub
    {
        var hub = Substitute.For<IHubContext<THub>>();
        hub.Clients.Returns(Substitute.For<IHubClients>());
        return hub;
    }

    private static EncryptionService Encryption(string key)
    {
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName = Environments.Development;
        return new EncryptionService(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Auth:EncryptionKey"] = key })
                .Build(),
            environment);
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
