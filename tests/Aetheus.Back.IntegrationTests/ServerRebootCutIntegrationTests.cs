// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Shared;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Aetheus.Shared.Components.Servers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Environment = Aetheus.Back.Data.Entities.Environment;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// User decision of 2026-12-23, end to end in the backend: two pipeline steps run at the hour of the reboot, their runs are cut
/// and the order leaves in the same pass; what is left of a cut run is handed out only once the host is back.
///
/// Real: the whole backend host with its own services, clock and PostgreSQL (scheduler pass, cutter, run cancellation, claim,
/// confirmation, run reconciliation). Simulated: the agent (the test claims, reports and says that the host rebooted) and the
/// loop that calls the scheduler every minute, removed so that the test decides when a pass runs. Nothing is rebooted.
/// </summary>
public sealed class ServerRebootCutIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private const string AgentSession = "0123456789abcdef0123456789abcdef";
    private const string NextSession = "fedcba9876543210fedcba9876543210";
    private const long FencingToken = 7;
    private const string CleanupStage = "System:Cleanup";

    private const string Yaml = """
        name: cut-by-reboot
        trigger: manual
        stages:
          - name: build
            agent: default
            steps:
              - name: work
                shell: sleep 600
          - name: test
            agent: default
            steps:
              - name: check
                shell: echo done
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TwoRunningSteps_AreCutAtTheHour_TheOrderLeavesAtOnce_AndTheRestWaitsForTheHost()
    {
        await using var root = new AetheusWebApplicationFactory(fixture.ConnectionString);
        await using var factory = root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            var loop = services.Single(service => service.ServiceType == typeof(IHostedService)
                && service.ImplementationType == typeof(ServerRebootSchedulerService));
            services.Remove(loop);
        }));
        var serverId = await SeedServerAsync(factory);
        var (firstRun, firstTask) = await SeedRunAsync(factory, serverId, "build", TaskExecutionStatus.Running);
        var (secondRun, secondTask) = await SeedRunAsync(factory, serverId, "build", TaskExecutionStatus.Running);

        // Less than 5 minutes before the hour: a queued build stays queued, the next step of a started production deployment leaves.
        await ScheduleAsync(factory, serverId, DateTime.UtcNow.AddMinutes(4));
        var (_, queued) = await SeedRunAsync(factory, serverId, "build", TaskExecutionStatus.Pending);
        var (deployment, confirm) = await SeedRunAsync(factory, serverId, "confirm", TaskExecutionStatus.Pending, production: true);
        Assert.Equal([confirm], await ClaimAsync(factory, serverId, AgentSession));
        await PassAsync(factory);
        Assert.Equal(TaskExecutionStatus.Running, (await TaskAsync(factory, firstTask)).Status);

        // The deployment is over; the hour strikes.
        await EndDeploymentAsync(factory, deployment, confirm);
        await ScheduleAsync(factory, serverId, DateTime.UtcNow);
        await PassAsync(factory);

        Assert.Equal(TaskExecutionStatus.Cancelled, (await TaskAsync(factory, firstTask)).Status);
        Assert.Equal(TaskExecutionStatus.Cancelled, (await TaskAsync(factory, secondTask)).Status);
        var schedule = await ReadAsync(factory, db => db.ServerRebootSchedules.AsNoTracking().SingleAsync(Ct));
        Assert.Equal(RebootScheduleOutcome.Ordered, schedule.LastOutcome);
        var order = schedule.LastTaskId!.Value;
        foreach (var runId in new[] { firstRun, secondRun })
        {
            var run = await DtoAsync(factory, runId);
            Assert.Equal(("system", $"Cut by the scheduled reboot of server '{await ServerNameAsync(factory, serverId)}'"),
                (run.CancelledBy, run.CancellationReason));
            Assert.NotEqual(PipelineStatus.Success, run.Status);
        }

        Assert.Equal(2, await ReadAsync(factory, db => db.AuditLogs.CountAsync(log => log.Action == "ServerRebootTaskCut" && log.EntityId == serverId, Ct)));

        // The agent is handed the order alone, and its confirmation is given: nothing runs any more for Aetheus.
        Assert.Equal([order], await ClaimAsync(factory, serverId, AgentSession));
        await using (var scope = factory.Services.CreateAsyncScope())
            Assert.Equal(RebootOrderRefusal.None, (await scope.ServiceProvider.GetRequiredService<IServerRebootScheduleService>()
                .ConfirmOrderAsync(serverId, order, Ct)).Refusal);

        // The agent says it killed the step: the cleanup of the cut run could start, but the host is going down.
        Assert.True(await ReportAsync(factory, firstTask, TaskExecutionStatus.Cancelled));
        await ReconcileAsync(factory, firstRun);
        Assert.Empty(await ClaimAsync(factory, serverId, AgentSession));
        Assert.Equal(TaskExecutionStatus.Pending, (await TaskAsync(factory, queued)).Status);

        // The host is back under a new agent process; the session of the one that went down has lapsed.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Servers.Where(server => server.Id == serverId)
                .ExecuteUpdateAsync(set => set.SetProperty(server => server.AgentSessionLeaseExpiresAt, DateTime.UtcNow.AddSeconds(-1)), Ct);
            await scope.ServiceProvider.GetRequiredService<IServerHeartbeatRepository>()
                .SettleScheduledRebootAsync(serverId, HostRebootVerdict.Yes, NextSession, DateTime.UtcNow, Ct);
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().SaveChangesAsync(Ct);
        }

        Assert.Equal(RebootScheduleOutcome.Rebooted, (await ReadAsync(factory, db => db.ServerRebootSchedules.AsNoTracking().SingleAsync(Ct))).LastOutcome);
        await ReconcileAsync(factory, firstRun);
        var handedOut = await ClaimAsync(factory, serverId, NextSession);
        var cleanup = await ReadAsync(factory, db => db.Tasks.AsNoTracking()
            .Where(task => task.PipelineRunId == firstRun && task.PipelineStepRun!.StageName == CleanupStage).Select(task => task.Id).SingleAsync(Ct));
        // The cut run frees its place on the runner first (one pipeline run at a time, D21-27), then the queued build starts.
        Assert.Equal([cleanup], handedOut);

        await using (var scope = factory.Services.CreateAsyncScope())
            Assert.True(await scope.ServiceProvider.GetRequiredService<ITaskService>().StartTaskAsync(cleanup, Ct));
        Assert.True(await ReportAsync(factory, cleanup, TaskExecutionStatus.Success, NextSession));
        await ReconcileAsync(factory, firstRun);
        Assert.Equal(PipelineStatus.Cancelled, (await RunAsync(factory, firstRun)).Status);
        Assert.False(await ReadAsync(factory, db => db.Tasks.AnyAsync(task =>
            task.PipelineRunId == firstRun && task.PipelineStepRun!.StageName == "test", Ct)), "the rest of a cut run never starts");
        Assert.Contains(queued, await ClaimAsync(factory, serverId, NextSession));
    }

    private static async Task<T> ReadAsync<T>(WebApplicationFactory<Program> factory, Func<AppDbContext, Task<T>> read)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private static Task<ServerTask> TaskAsync(WebApplicationFactory<Program> factory, int id) =>
        ReadAsync(factory, db => db.Tasks.AsNoTracking().SingleAsync(task => task.Id == id, Ct));

    private static Task<PipelineRun> RunAsync(WebApplicationFactory<Program> factory, int id) =>
        ReadAsync(factory, db => db.PipelineRuns.AsNoTracking().SingleAsync(run => run.Id == id, Ct));

    /// <summary>The run as the run page reads it.</summary>
    private static async Task<PipelineRunDto> DtoAsync(WebApplicationFactory<Program> factory, int id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IPipelineRunService>().GetRunAsync(id, Ct))!;
    }

    private static Task<string> ServerNameAsync(WebApplicationFactory<Program> factory, int id) =>
        ReadAsync(factory, db => db.Servers.Where(server => server.Id == id).Select(server => server.Name).SingleAsync(Ct));

    private static async Task PassAsync(WebApplicationFactory<Program> factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ServerRebootScheduler>().RunOnceAsync(Ct);
    }

    private static async Task ReconcileAsync(WebApplicationFactory<Program> factory, int runId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IPipelineRunService>().ReconcileRunAsync(runId, Ct);
    }

    private static async Task<List<int>> ClaimAsync(WebApplicationFactory<Program> factory, int serverId, string session)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var claimed = await scope.ServiceProvider.GetRequiredService<ITaskRepository>().ClaimPendingTasksAsync(serverId, 10, session, ct: Ct);
        return claimed.ConvertAll(task => task.Id);
    }

    private static async Task<bool> ReportAsync(
        WebApplicationFactory<Program> factory, int taskId, TaskExecutionStatus status, string session = AgentSession)
    {
        var fencingToken = (await TaskAsync(factory, taskId)).AssignedAgentSessionFencingToken;
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ITaskService>().CompleteTaskAsync(taskId, new TaskResultDto
        {
            TaskId = taskId,
            Status = status,
            ExitCode = status == TaskExecutionStatus.Success ? 0 : -1,
            AgentSessionId = session,
            AgentSessionFencingToken = fencingToken
        }, Ct);
    }

    /// <summary>The daily schedule of the server, due at the minute of <paramref name="at"/> (UTC).</summary>
    private static async Task ScheduleAsync(WebApplicationFactory<Program> factory, int serverId, DateTime at)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var schedule = await db.ServerRebootSchedules.SingleOrDefaultAsync(Ct);
        if (schedule is null)
        {
            schedule = new ServerRebootSchedule { ServerId = serverId, Enabled = true, TimeZoneId = "UTC", UpdatedBy = "admin" };
            db.ServerRebootSchedules.Add(schedule);
        }

        (schedule.Hour, schedule.Minute, schedule.UpdatedAtUtc) = (at.Hour, at.Minute, at.AddHours(-3));
        await db.SaveChangesAsync(Ct);
    }

    private static async Task EndDeploymentAsync(WebApplicationFactory<Program> factory, int runId, int taskId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Tasks.Where(task => task.Id == taskId).ExecuteUpdateAsync(set => set
            .SetProperty(task => task.Status, TaskExecutionStatus.Success).SetProperty(task => task.CompletedAt, DateTime.UtcNow), Ct);
        await db.PipelineStepRuns.Where(step => step.PipelineRunId == runId)
            .ExecuteUpdateAsync(set => set.SetProperty(step => step.Status, TaskExecutionStatus.Success), Ct);
        await db.PipelineRuns.Where(run => run.Id == runId)
            .ExecuteUpdateAsync(set => set.SetProperty(run => run.Status, PipelineStatus.Success), Ct);
    }

    private static async Task<int> SeedServerAsync(WebApplicationFactory<Program> factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var server = new Server
        {
            Name = $"zz-runner-{Guid.NewGuid():N}",
            Hostname = "test",
            OsType = OsType.Linux,
            Status = ServerStatus.Online,
            PipelineRunnerEnabled = true,
            LastHeartbeat = now,
            OrganizationId = await db.Set<Organization>().OrderBy(item => item.Id).Select(item => item.Id).FirstAsync(Ct),
            AgentProtocolVersion = AgentProtocol.CurrentVersion,
            AgentCapabilitiesJson = JsonSerializer.Serialize(Enum.GetValues<OperationKind>()
                .Select(AgentCapabilities.RequiredFor).OfType<string>().Append(AgentCapabilities.PipelineBuild).Distinct()),
            AgentSessionId = AgentSession,
            AgentSessionFencingToken = FencingToken,
            AgentSessionLeaseExpiresAt = now.AddHours(1),
            MachineRebootJson = JsonSerializer.Serialize(new MachineRebootDataDto { Collected = true, CollectedAtUtc = now, ReceivedAtUtc = now })
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync(Ct);
        return server.Id;
    }

    /// <summary>A run as the engine leaves it mid-flight: prepared on the server, one step with its task, the cleanup waiting.</summary>
    private static async Task<(int RunId, int TaskId)> SeedRunAsync(
        WebApplicationFactory<Program> factory, int serverId, string stage, TaskExecutionStatus status, bool production = false)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        DateTime? started = status == TaskExecutionStatus.Running ? now : null;
        var run = new PipelineRun
        {
            Pipeline = new Pipeline { Name = $"cut-{Guid.NewGuid():N}", YamlDefinition = Yaml },
            Status = PipelineStatus.Running,
            StartedAt = now,
            AdditionalVariablesJson = "{}"
        };
        db.PipelineRuns.Add(run);
        await db.SaveChangesAsync(Ct);
        if (production)
        {
            var environment = new Environment { Name = "prod", Type = EnvironmentType.Production };
            db.Environments.Add(environment);
            db.Tasks.Add(new ServerTask
            {
                ServerId = serverId,
                PipelineRunId = run.Id,
                Name = "up",
                Status = TaskExecutionStatus.Success,
                StartedAt = now,
                CompletedAt = now,
                PipelineStepRun = new PipelineStepRun
                {
                    PipelineRunId = run.Id,
                    StageName = "up",
                    StepName = "up",
                    ServerId = serverId,
                    Status = TaskExecutionStatus.Success,
                    StartedAt = now,
                    IsDeployment = true
                }
            });
            await db.SaveChangesAsync(Ct);
            Assert.Null(await new PipelineResourceLockRepository(db, TimeProvider.System)
                .TryAcquireAsync(run.Id, [PipelineEnvironmentLockGate.Key(environment.Id)], Ct));
        }

        var work = new PipelineStepRun
        {
            PipelineRunId = run.Id,
            StageName = stage,
            StepName = "work",
            Order = 1,
            ServerId = serverId,
            Status = status,
            StartedAt = started,
            IsDeployment = production
        };
        db.PipelineStepRuns.AddRange(
            new PipelineStepRun
            {
                PipelineRunId = run.Id,
                StageName = "System:Prepare",
                StepName = "prepare",
                ServerId = serverId,
                Status = TaskExecutionStatus.Success,
                IsSystem = true
            },
            work,
            new PipelineStepRun { PipelineRunId = run.Id, StageName = "test", StepName = "check", Order = 2 },
            new PipelineStepRun { PipelineRunId = run.Id, StageName = CleanupStage, StepName = "Cleanup", Order = 3, IsSystem = true });
        var task = new ServerTask
        {
            ServerId = serverId,
            PipelineRunId = run.Id,
            PipelineStepRun = work,
            Name = "work",
            Command = "sleep 600",
            Operation = OperationKind.PipelineDeploy,
            Status = status,
            AssignedAt = started,
            StartedAt = started,
            AssignedAgentSessionId = started is null ? null : AgentSession,
            AssignedAgentSessionFencingToken = started is null ? 0 : FencingToken
        };
        db.Tasks.Add(task);
        await db.SaveChangesAsync(Ct);
        return (run.Id, task.Id);
    }
}
