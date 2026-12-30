// SPDX-License-Identifier: EUPL-1.2
using System.Net.Http.Json;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Environment = Aetheus.Back.Data.Entities.Environment;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// DEPLOY-29: two production deployments of one application ran together (runs 6325 and 6327) because the deployment
/// templates name no environment by default, and a run without one took no lock. Real: the backend host, the engine and
/// PostgreSQL. Simulated: the agent, whose start and completion reports the test sends.
/// </summary>
public sealed class PipelineDeploymentExclusionIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private const string Check = "Check";
    private const string Deploy = "Deploy";
    private const string Rollback = "Rollback";
    private const string AgentSession = "0123456789abcdef0123456789abcdef";
    private const long FencingToken = 7;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(TaskExecutionStatus.Success)]
    [InlineData(TaskExecutionStatus.Failed)]
    [InlineData(TaskExecutionStatus.Cancelled)]
    public async Task TwoSimultaneousLaunches_NeverDeployTogether_AndTheSecondGoesOnceTheFirstEnded(TaskExecutionStatus end)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var client = await AdminClientAsync(factory);
        var app = await ApplicationAsync(factory, client);
        var pipeline = await PipelineAsync(client, app, "deploy-prod");

        var runs = await Task.WhenAll(LaunchAsync(factory, pipeline), LaunchAsync(factory, pipeline));
        await Task.WhenAll(runs.Select(run => PrepareAsync(factory, run)));

        var first = Assert.Single(await DeployingAsync(factory, runs));
        var second = runs.Single(run => run != first);
        Assert.Contains($"waits for environment 'production', held by {app.Prefix}-deploy-prod #", await WaitingReasonAsync(factory, second));

        // Between two passes nothing changes: the wait is not a delay that runs out.
        await ReconcileAsync(factory, second);
        Assert.Equal([first], await DeployingAsync(factory, runs));

        if (end == TaskExecutionStatus.Cancelled)
        {
            var taskId = await StartOnAgentAsync(factory, first, Deploy);
            await using (var scope = factory.Services.CreateAsyncScope())
                Assert.True(await scope.ServiceProvider.GetRequiredService<IPipelineRunService>()
                    .CancelRunAsync(first, PipelineRunCancellation.ByUser("tester"), Ct));

            // The agent is still killing the cancelled deployment: the slot is not free yet.
            await ReconcileAsync(factory, second);
            Assert.Equal(0, await OpenTasksAsync(factory, second, Deploy));
            await using var stopped = factory.Services.CreateAsyncScope();
            Assert.True(await stopped.ServiceProvider.GetRequiredService<ITaskService>().CompleteTaskAsync(
                taskId,
                new TaskResultDto
                {
                    TaskId = taskId,
                    Status = TaskExecutionStatus.Cancelled,
                    ExitCode = -1,
                    AgentSessionId = AgentSession,
                    AgentSessionFencingToken = FencingToken
                },
                Ct));
        }
        else
        {
            await FinishStageAsync(factory, first, Deploy, end);
        }

        if (end != TaskExecutionStatus.Success)
        {
            // The rollback is part of the deployment: the other run stays out until it is over.
            Assert.Equal(1, await OpenTasksAsync(factory, first, Rollback));
            await ReconcileAsync(factory, second);
            Assert.Equal(0, await OpenTasksAsync(factory, second, Deploy));
            await FinishStageAsync(factory, first, Rollback, TaskExecutionStatus.Success);
        }

        await FinishStageAsync(factory, first, PipelineRunHelpers.SystemCleanupStage, TaskExecutionStatus.Success);
        Assert.True((await RunAsync(factory, first)).Status.IsTerminal());

        await ReconcileAsync(factory, second);
        Assert.Equal([second], await DeployingAsync(factory, runs));
        Assert.Null((await RunAsync(factory, second)).WaitingReason);
    }

    [Fact]
    public async Task ARestart_KeepsTheSlotOfARunInProgress_AndFreesTheOneOfARunThatEndedWithoutReleasingIt()
    {
        int[] runs;
        int first;
        await using (var before = new AetheusWebApplicationFactory(fixture.ConnectionString))
        {
            using var client = await AdminClientAsync(before);
            var pipeline = await PipelineAsync(client, await ApplicationAsync(before, client), "deploy-prod");
            runs = [await LaunchAsync(before, pipeline), await LaunchAsync(before, pipeline)];
            foreach (var run in runs) await PrepareAsync(before, run);
            first = Assert.Single(await DeployingAsync(before, runs));
        }

        await using var after = new AetheusWebApplicationFactory(fixture.ConnectionString, resetSchema: false);
        var second = runs.Single(run => run != first);
        await ReconcileAsync(after, second);
        Assert.Equal([first], await DeployingAsync(after, runs));

        // The server stopped between the end of the run and the release: the row stays, the run is over.
        await using (var scope = after.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.PipelineRuns.Where(run => run.Id == first)
                .ExecuteUpdateAsync(set => set.SetProperty(run => run.Status, PipelineStatus.Failed), Ct);
            Assert.Equal(first, (await db.PipelineResourceLocks.AsNoTracking().SingleAsync(Ct)).PipelineRunId);
        }

        await ReconcileAsync(after, second);
        Assert.Equal(1, await OpenTasksAsync(after, second, Deploy));
    }

    [Fact]
    public async Task AnotherApplication_AndAnotherEnvironment_DeployAtTheSameTime()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var client = await AdminClientAsync(factory);
        var app = await ApplicationAsync(factory, client, "prod", "qa");
        var other = await ApplicationAsync(factory, client);
        int[] runs =
        [
            await LaunchAsync(factory, await PipelineAsync(client, app, "deploy-prod")),
            await LaunchAsync(factory, await PipelineAsync(client, app, "deploy-qa", environment: "qa")),
            await LaunchAsync(factory, await PipelineAsync(client, other, "deploy-prod"))
        ];

        await Task.WhenAll(runs.Select(run => PrepareAsync(factory, run)));

        Assert.Equal(runs, await DeployingAsync(factory, runs));
    }

    [Theory]
    [InlineData("prod")]
    [InlineData("PROD")]
    [InlineData("Production")]
    public async Task AnUnnamedDeployment_AndOneThatNamesTheProductionEnvironment_ShareTheSlot(string production)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var client = await AdminClientAsync(factory);
        var app = await ApplicationAsync(factory, client, production);
        var named = await LaunchAsync(factory, await PipelineAsync(client, app, "release-fast", environment: production));
        await PrepareAsync(factory, named);
        var unnamed = await LaunchAsync(factory, await PipelineAsync(client, app, "deploy-prod"));
        await PrepareAsync(factory, unnamed);

        Assert.Equal([named], await DeployingAsync(factory, [named, unnamed]));
        Assert.Contains($"waits for environment '{production}', held by {app.Prefix}-release-fast #", await WaitingReasonAsync(factory, unnamed));
    }

    /// <summary>What a run checks on the live version is only worth something if nobody deploys between that check and its
    /// own deployment: a run that names its environment holds it from its first stage.</summary>
    [Fact]
    public async Task ANamedDeployment_RunsNoCheckWhileAnotherDeploys()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var client = await AdminClientAsync(factory);
        var app = await ApplicationAsync(factory, client, "prod");
        var pipeline = await PipelineAsync(client, app, "deploy-prod", "prod", check: true);
        var first = await LaunchAsync(factory, pipeline);
        await PrepareAsync(factory, first);
        await FinishStageAsync(factory, first, Check, TaskExecutionStatus.Success);
        Assert.Equal(1, await OpenTasksAsync(factory, first, Deploy));

        var second = await LaunchAsync(factory, pipeline);
        await PrepareAsync(factory, second);

        Assert.Equal(0, await OpenTasksAsync(factory, second, Check));
        Assert.Contains($"Stage 'Check' waits for environment 'prod', held by {app.Prefix}-deploy-prod #", await WaitingReasonAsync(factory, second));

        await PipelineLaunchScenario.CompleteRunAsync(factory, first);
        await ReconcileAsync(factory, second);
        Assert.Equal(1, await OpenTasksAsync(factory, second, Check));
    }

    [Fact]
    public async Task AnUnnamedDeploymentThatWaitsForItsApproval_HoldsNobodyOut_AndWaitsItsTurnOnceApproved()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var client = await AdminClientAsync(factory);
        var app = await ApplicationAsync(factory, client, "prod");
        var asking = await LaunchAsync(factory, await PipelineAsync(client, app, "deploy-prod", approval: true));
        await PrepareAsync(factory, asking);
        await FinishStageAsync(factory, asking, Check, TaskExecutionStatus.Success);
        Assert.Equal(PipelineStatus.WaitingForApproval, (await RunAsync(factory, asking)).Status);

        var direct = await LaunchAsync(factory, await PipelineAsync(client, app, "release-fast"));
        await PrepareAsync(factory, direct);
        Assert.Equal([direct], await DeployingAsync(factory, [asking, direct]));

        await ApproveAsync(factory, client, asking);
        Assert.Equal([direct], await DeployingAsync(factory, [asking, direct]));
        Assert.Contains("-release-fast #", await WaitingReasonAsync(factory, asking));

        await PipelineLaunchScenario.CompleteRunAsync(factory, direct);
        await ReconcileAsync(factory, asking);
        Assert.Equal([asking], await DeployingAsync(factory, [asking, direct]));
    }

    [Fact]
    public async Task ADeploymentChainedByACandidate_WaitsForTheOneLaunchedByHand()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var client = await AdminClientAsync(factory);
        var app = await ApplicationAsync(factory, client);
        var deployment = await PipelineAsync(client, app, "deploy-prod");
        var candidate = await SaveAsync(client, app, "candidate", $"""
            on_success:
              - pipeline: {app.Prefix}-deploy-prod
            stages:
              - name: Build
                agent: {app.Runner}
                steps:
                  - name: Compile
                    shell: echo build
            """);
        var byHand = await LaunchAsync(factory, deployment);
        await PrepareAsync(factory, byHand);

        await PipelineLaunchScenario.CompleteRunAsync(factory, await LaunchAsync(factory, candidate));
        var chained = await ChainedRunAsync(factory, deployment, byHand);
        await PrepareAsync(factory, chained);

        Assert.Equal([byHand], await DeployingAsync(factory, [byHand, chained]));
        Assert.Contains($"held by {app.Prefix}-deploy-prod #", await WaitingReasonAsync(factory, chained));
    }

    private sealed record Application(int ProjectId, string Prefix, string Runner);

    private static async Task<HttpClient> AdminClientAsync(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        IntegrationAuth.SetBearer(client, await IntegrationAuth.LoginAsAdminAsync(client, Ct));
        return client;
    }

    /// <summary>A project with its repository and one online runner, and the environments named, each on that runner.</summary>
    private static async Task<Application> ApplicationAsync(
        WebApplicationFactory<Program> factory, HttpClient client, params string[] environments)
    {
        var seeded = await PipelineLaunchScenario.SeedAsync(factory, client, followUp: false);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var name = await db.Projects.Where(project => project.Id == seeded.ProjectId).Select(project => project.Name).SingleAsync(Ct);
        var runner = await db.Servers.SingleAsync(server => server.Name == name.Replace("launch-", "launch-runner-"), Ct);
        foreach (var environment in environments)
            db.Environments.Add(new Environment
            {
                Name = environment,
                ProjectId = seeded.ProjectId,
                Servers = [new EnvironmentServer { ServerId = runner.Id }]
            });
        await db.SaveChangesAsync(Ct);
        return new Application(seeded.ProjectId, name, runner.Name);
    }

    /// <summary>The shape of the deployment template: a check that leaves the host alone, the optional approval, the
    /// deployment, its rollback.</summary>
    private static Task<int> PipelineAsync(
        HttpClient client, Application app, string name, string? environment = null, bool check = false, bool approval = false)
    {
        var target = $"\n    execution_role: deploy\n    agent: {app.Runner}"
            + (environment is null ? string.Empty : $"\n    environment: {environment}");
        var before = check || approval
            ? $"  - name: {Check}{target}\n    changes_host: false\n    steps:\n      - name: Check\n        shell: echo check\n"
            : string.Empty;
        if (approval)
            before += $"  - name: Approve{target}\n    changes_host: false\n    depends_on: [{Check}]\n    approval_timeout_minutes: 60\n"
                + "    steps:\n      - name: Record\n        shell: echo approved\n";
        var after = approval ? "    depends_on: [Approve]\n" : check ? $"    depends_on: [{Check}]\n" : string.Empty;
        return SaveAsync(client, app, name, "stages:\n" + before
            + $"  - name: {Deploy}{target}\n    deployment_role: start\n{after}"
            + "    steps:\n      - name: Up\n        shell: echo up\n"
            + $"  - name: {Rollback}{target}\n    deployment_role: rollback\n    condition: failed()\n    depends_on: [{Deploy}]\n"
            + "    steps:\n      - name: Restart the previous release\n        shell: echo previous\n");
    }

    private static async Task<int> SaveAsync(HttpClient client, Application app, string name, string body) =>
        (await PipelineLaunchScenario.PostAsync<PipelineDto>(client, "/api/pipelines", new CreatePipelineRequest
        {
            Name = $"{app.Prefix}-{name}",
            Description = "DEPLOY-29",
            ProjectId = app.ProjectId,
            SourceBranch = "main",
            YamlDefinition = $"name: {app.Prefix}-{name}\ntrigger: manual\n{body}"
        })).Id;

    private static async Task<int> LaunchAsync(WebApplicationFactory<Program> factory, int pipelineId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return Assert.IsType<PipelineRunDto>(
            await scope.ServiceProvider.GetRequiredService<IPipelineRunService>().TriggerRunAsync(pipelineId, ct: Ct)).Id;
    }

    private static async Task PrepareAsync(WebApplicationFactory<Program> factory, int runId)
    {
        await factory.Services.GetRequiredService<IPipelineDeferredFirstDispatch>().WhenIdleAsync();
        await FinishStageAsync(factory, runId, PipelineRunHelpers.SystemPrepareStage, TaskExecutionStatus.Success);
    }

    private static async Task FinishStageAsync(
        WebApplicationFactory<Program> factory, int runId, string stage, TaskExecutionStatus status)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var taskId = await OpenTasks(scope.ServiceProvider.GetRequiredService<AppDbContext>(), runId, stage)
            .Select(task => task.Id).SingleAsync(Ct);
        var tasks = scope.ServiceProvider.GetRequiredService<ITaskService>();
        await tasks.StartTaskAsync(taskId, Ct);
        await tasks.CompleteTaskAsync(
            taskId, new TaskResultDto { Status = status, ExitCode = status == TaskExecutionStatus.Success ? 0 : 1 }, Ct);
    }

    /// <summary>The stage's task as an agent that claimed it leaves it: running, under that agent's session.</summary>
    private static async Task<int> StartOnAgentAsync(WebApplicationFactory<Program> factory, int runId, string stage)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var taskId = await OpenTasks(db, runId, stage).Select(task => task.Id).SingleAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<ITaskService>().StartTaskAsync(taskId, Ct);
        await db.Tasks.Where(task => task.Id == taskId).ExecuteUpdateAsync(set => set
            .SetProperty(task => task.AssignedAgentSessionId, AgentSession)
            .SetProperty(task => task.AssignedAgentSessionFencingToken, FencingToken), Ct);
        await db.Servers.Where(server => db.Tasks.Any(task => task.Id == taskId && task.ServerId == server.Id))
            .ExecuteUpdateAsync(set => set
                .SetProperty(server => server.AgentSessionId, AgentSession)
                .SetProperty(server => server.AgentSessionFencingToken, FencingToken)
                .SetProperty(server => server.AgentSessionLeaseExpiresAt, DateTime.UtcNow.AddHours(1)), Ct);
        return taskId;
    }

    private static IQueryable<ServerTask> OpenTasks(AppDbContext db, int runId, string stage) => db.Tasks.AsNoTracking()
        .Where(task => task.PipelineRunId == runId && task.PipelineStepRun!.StageName == stage
            && (task.Status == TaskExecutionStatus.Pending || task.Status == TaskExecutionStatus.Assigned
                || task.Status == TaskExecutionStatus.Running));

    private static async Task<int> OpenTasksAsync(WebApplicationFactory<Program> factory, int runId, string stage)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await OpenTasks(scope.ServiceProvider.GetRequiredService<AppDbContext>(), runId, stage).CountAsync(Ct);
    }

    /// <summary>The runs, in the order given, whose deployment an agent may be executing.</summary>
    private static async Task<List<int>> DeployingAsync(WebApplicationFactory<Program> factory, int[] runs)
    {
        List<int> deploying = [];
        foreach (var run in runs)
            if (await OpenTasksAsync(factory, run, Deploy) > 0) deploying.Add(run);
        return deploying;
    }

    private static async Task<PipelineRun> RunAsync(WebApplicationFactory<Program> factory, int runId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().PipelineRuns.AsNoTracking()
            .SingleAsync(run => run.Id == runId, Ct);
    }

    private static async Task<string> WaitingReasonAsync(WebApplicationFactory<Program> factory, int runId) =>
        (await RunAsync(factory, runId)).WaitingReason ?? string.Empty;

    /// <summary>The recovery pass, which wakes a run that waits.</summary>
    private static async Task ReconcileAsync(WebApplicationFactory<Program> factory, int runId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IPipelineRunService>().ReconcileRunAsync(runId, Ct);
    }

    private static async Task ApproveAsync(WebApplicationFactory<Program> factory, HttpClient client, int runId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var approvalId = await scope.ServiceProvider.GetRequiredService<AppDbContext>().PipelineApprovals.AsNoTracking()
            .Where(approval => approval.PipelineRunId == runId && approval.Status == ApprovalStatus.Pending)
            .Select(approval => approval.Id).SingleAsync(Ct);
        var response = await client.PostAsJsonAsync(
            $"/api/pipelines/approvals/{approvalId}/decide", new ApprovalDecisionRequest { Decision = ApprovalStatus.Approved },
            IntegrationJsonOptions.Default, Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        // The recorded approval is a step of its own, without a change on the host.
        await FinishStageAsync(factory, runId, "Approve", TaskExecutionStatus.Success);
    }

    /// <summary>The chained run is launched by a handler of the candidate's end: waits (bounded) for it.</summary>
    private static async Task<int> ChainedRunAsync(WebApplicationFactory<Program> factory, int pipelineId, int except)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var chained = await db.PipelineRuns.AsNoTracking()
                .Where(run => run.PipelineId == pipelineId && run.Id != except && run.Tasks.Any())
                .Select(run => run.Id).FirstOrDefaultAsync(Ct);
            if (chained != 0) return chained;
            await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
        }

        Assert.Fail("The candidate's success never launched the deployment.");
        return 0;
    }
}
