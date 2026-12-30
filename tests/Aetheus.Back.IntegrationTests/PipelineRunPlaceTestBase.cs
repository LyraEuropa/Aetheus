// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Aetheus.Back.IntegrationTests;

/// <summary>A server limited to one pipeline run at a time, on a real PostgreSQL, and the runs, steps and approvals that
/// compete for it (D21-27). The times are those of a fake clock.</summary>
public abstract class PipelineRunPlaceTestBase(PostgresFixture fixture) : RelationalTestBase(fixture)
{
    private const string Session = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly DateTime Start = new(2026, 12, 21, 1, 0, 0, DateTimeKind.Utc);

    private int _projectId;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected FakeTimeProvider Clock { get; } = new(new DateTimeOffset(Start, TimeSpan.Zero));

    /// <summary>The server whose agent claims and on which the steps are queued.</summary>
    protected int ServerId { get; set; }

    protected DateTime Now => Clock.GetUtcNow().UtcDateTime;

    protected async Task<TriggeredChildStart?> ChildStartAsync(int childRunId)
    {
        await using var db = NewContext();
        return await Repository(db).GetTriggeredChildStartAsync(childRunId, Now, Ct);
    }

    protected PipelineRepository Repository(AppDbContext db) => new(
        db, Clock, NullLogger<PipelineRepository>.Instance, new PipelineTaskLifecycleRepository(db, Clock),
        new PipelineRunLineageRepository(db));

    protected async Task SeedServerAsync()
    {
        await ResetAndMigrateAsync();
        await using var db = NewContext();
        var organization = new Organization { Name = "Places", Slug = $"places-{Guid.NewGuid():N}" };
        db.Organizations.Add(organization);
        await db.SaveChangesAsync(Ct);
        var project = new Project { Name = "aetheus", OrganizationId = organization.Id };
        var server = new Server
        {
            OrganizationId = organization.Id,
            Name = "vps-01",
            Hostname = "vps-01.local",
            OsType = OsType.Linux,
            Status = ServerStatus.Online,
            MaxConcurrentPipelineRuns = 1,
            AgentProtocolVersion = AgentProtocol.MaximumSupportedVersion,
            AgentCapabilitiesJson = JsonSerializer.Serialize(Enum.GetValues<OperationKind>()
                .Select(AgentCapabilities.RequiredFor).OfType<string>().Distinct())
        };
        db.Projects.Add(project);
        db.Servers.Add(server);
        await db.SaveChangesAsync(Ct);
        (_projectId, ServerId) = (project.Id, server.Id);
    }

    protected async Task<int> AddServerAsync(string name)
    {
        await using var db = NewContext();
        var first = await db.Servers.AsNoTracking().SingleAsync(server => server.Id == ServerId, Ct);
        var server = new Server
        {
            OrganizationId = first.OrganizationId,
            Name = name,
            Hostname = name,
            OsType = OsType.Linux,
            Status = ServerStatus.Online,
            MaxConcurrentPipelineRuns = 1,
            AgentProtocolVersion = first.AgentProtocolVersion,
            AgentCapabilitiesJson = first.AgentCapabilitiesJson
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync(Ct);
        return server.Id;
    }

    /// <summary>A step of a stage as its dispatch records it.</summary>
    protected Task<int> StageAsync(int runId, PipelineStageDefinition stage, TaskExecutionStatus status) =>
        StepAsync(
            runId, stage.Name, status, deploys: PipelineDeploymentStages.Deploys(stage),
            changesHost: PipelineDeploymentStages.ChangesHost(stage));

    /// <summary>The collection of the artifacts of a step already executed: a task of the run without a step of its own.</summary>
    protected async Task<int> CollectionAsync(int runId)
    {
        await using var db = NewContext();
        var task = new ServerTask
        {
            ServerId = ServerId,
            Name = "Collect artifacts",
            Operation = OperationKind.PipelineCollectArtifacts,
            Status = TaskExecutionStatus.Pending,
            CreatedAt = Now,
            PipelineRunId = runId
        };
        return await QueueAsync(db, task);
    }

    protected async Task<int> RunAsync(string pipeline, int minutesAgo, PipelineStatus status = PipelineStatus.Running)
    {
        await using var db = NewContext();
        var run = new PipelineRun
        {
            Status = status,
            StartedAt = Now.AddMinutes(-minutesAgo),
            BuildNumber = 7,
            Pipeline = new Pipeline { Name = pipeline, ProjectId = _projectId, YamlDefinition = $"name: {pipeline}" }
        };
        db.PipelineRuns.Add(run);
        await db.SaveChangesAsync(Ct);
        return run.Id;
    }

    protected async Task<int> StepAsync(
        int runId, string stage, TaskExecutionStatus status, bool? deploys = false,
        OperationKind operation = OperationKind.None, string? environment = null, bool system = false, bool? changesHost = null)
    {
        await using var db = NewContext();
        var handed = status == TaskExecutionStatus.Pending ? (DateTime?)null : Now;
        var task = new ServerTask
        {
            ServerId = ServerId,
            Name = $"{stage} - step",
            Operation = operation,
            Status = status,
            CreatedAt = Now,
            AssignedAt = handed,
            StartedAt = handed,
            CompletedAt = status == TaskExecutionStatus.Success ? handed : null,
            AssignedAgentSessionId = handed is null ? null : Session,
            EnvironmentVariables = environment ?? "{}",
            PipelineRunId = runId,
            PipelineStepRun = new PipelineStepRun
            {
                PipelineRunId = runId,
                StageName = stage,
                StepName = "step",
                Status = status,
                ServerId = ServerId,
                IsDeployment = deploys,
                ChangesHost = changesHost,
                IsSystem = system
            }
        };
        return await QueueAsync(db, task);
    }

    protected async Task TriggerAsync(int parentRunId, string stage, int childRunId)
    {
        await using var db = NewContext();
        db.PipelineStepRuns.Add(new PipelineStepRun
        {
            PipelineRunId = parentRunId,
            StageName = stage,
            StepName = "trigger",
            Status = TaskExecutionStatus.Running,
            StartedAt = Now,
            TriggeredRunId = childRunId
        });
        await db.SaveChangesAsync(Ct);
    }

    protected async Task ApprovalAsync(int runId, string stage, int timeoutMinutes, bool resolved = false)
    {
        await using var db = NewContext();
        db.PipelineApprovals.Add(new PipelineApproval
        {
            PipelineRunId = runId,
            StageName = stage,
            Scope = ApprovalScope.Pipeline,
            RequestedAt = Now,
            TimeoutMinutes = timeoutMinutes,
            Status = resolved ? ApprovalStatus.Approved : ApprovalStatus.Pending,
            ResolvedAt = resolved ? Now : null
        });
        await db.SaveChangesAsync(Ct);
    }

    protected async Task<List<int>> ClaimAsync(int take = 4)
    {
        await using var db = new AppDbContext(BuildOptions());
        var claimed = await new TaskRepository(db, Clock).ClaimPendingTasksAsync(ServerId, take, Session, ct: Ct);
        return [.. claimed.Select(task => task.Id).Order()];
    }

    protected async Task CompleteAsync(int taskId)
    {
        await using var db = NewContext();
        var now = Now;
        await db.Tasks.Where(task => task.Id == taskId).ExecuteUpdateAsync(
            setters => setters
                .SetProperty(task => task.Status, TaskExecutionStatus.Success)
                .SetProperty(task => task.CompletedAt, now), Ct);
    }

    protected async Task EndRunAsync(int runId, PipelineStatus status)
    {
        await using var db = NewContext();
        await db.PipelineRuns.Where(run => run.Id == runId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(run => run.Status, status), Ct);
    }

    protected async Task<TaskExecutionStatus> StatusAsync(int taskId)
    {
        await using var db = NewContext();
        return await db.Tasks.Where(task => task.Id == taskId).Select(task => task.Status).SingleAsync(Ct);
    }

    protected async Task<(string? Reason, DateTime? Since)> WaitAsync(int runId)
    {
        await using var db = NewContext();
        var run = await db.PipelineRuns.AsNoTracking().SingleAsync(row => row.Id == runId, Ct);
        return (run.WaitingReason, run.WaitingSince);
    }

    // The context stamps CreatedAt from the machine's clock: put back the instant of the fake one, which the waits count from.
    private async Task<int> QueueAsync(AppDbContext db, ServerTask task)
    {
        db.Tasks.Add(task);
        await db.SaveChangesAsync(Ct);
        var queuedAt = Now;
        await db.Tasks.Where(row => row.Id == task.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.CreatedAt, queuedAt), Ct);
        return task.Id;
    }
}
