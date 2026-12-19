// SPDX-License-Identifier: EUPL-1.2
using System.Data.Common;
using System.Diagnostics;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// Recette R-10: <c>POST api/tasks/{id}/complete</c> had a tail of 2 to 10 seconds in production (p95 2,27 s, p99 7,05 s,
/// against a median of 132 ms). The completion advances the run under the run's advisory lock, inside the agent's
/// request; when the advance started other runs (the children of a trigger step, the on_success follow-up of a run that
/// just ended), each of them was prepared, checked and given its first stage dispatch right there. Measured on a real
/// PostgreSQL with the first run held back warm: the completion that launches three children held the run's lock for
/// 1254 ms against 42 to 215 ms for the others, and the one that ends a run with an on_success follow-up 479 ms against
/// 46 to 83 ms. These tests hold the first dispatch of the launched runs and require the completion to answer anyway, and
/// then require the held work to be done once released (it moved, it was not dropped).
/// </summary>
public sealed class TaskCompletionChildRunsIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string StepYaml = "  - name: Build\n    steps:\n      - name: Compile\n        shell: echo build\n";

    [Fact]
    public async Task ACompletionThatStartsTriggerChildren_AnswersWhileTheirFirstDispatchIsStillBlocked()
    {
        var gate = new FirstDispatchGate();
        await using var factory = CreateFactory(gate);
        using var client = await LoginAsync(factory);
        var seeded = await PipelineLaunchScenario.SeedAsync(factory, client, followUp: false);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        List<string> childNames = [];
        for (var index = 1; index <= 3; index++)
        {
            var name = $"tail-child-{index}-{suffix}";
            childNames.Add(name);
            await SaveAsync(client, seeded.ProjectId, name, $"name: {name}\ntrigger: manual\nstages:\n{StepYaml}");
        }

        var triggers = string.Join("\n", childNames.Select((name, index) =>
            $"      - name: child{index + 1}\n        type: trigger\n        pipeline: {name}"));
        var orchestratorName = $"tail-orch-{suffix}";
        var orchestrator = await SaveAsync(client, seeded.ProjectId, orchestratorName,
            $"name: {orchestratorName}\ntrigger: manual\nstages:\n{StepYaml}  - name: Orchestrate\n    steps:\n{triggers}\n");
        var runId = await TriggerAsync(factory, orchestrator.Id);

        // The launch dispatched the system clone stage. Its completion advances the run to the stage that starts the children.
        gate.Arm();
        try
        {
            Assert.True(await CompleteNextTaskAsync(factory, runId),
                "The completion that starts the trigger children waited for their first stage dispatch instead of answering.");
            await gate.WaitUntilReachedAsync(expected: 3);
            Assert.Equal(3, await CountRunsAsync(factory, childNames));
            // Answered while the three first dispatches are held: no child has a task yet.
            Assert.Equal(0, await CountTasksOfRunsAsync(factory, childNames));
        }
        finally
        {
            gate.Release();
        }

        await factory.Services.GetRequiredService<IPipelineDeferredFirstDispatch>().WhenIdleAsync();
        // The work moved, it was not dropped: every child got its first stage, and the whole chain still ends.
        Assert.Equal(3, await CountRunsWithTasksAsync(factory, childNames));
        await DriveToTheEndAsync(factory, runId);
        Assert.Equal(PipelineStatus.Success, await StatusAsync(factory, runId));
    }

    [Fact]
    public async Task ACompletionThatEndsARunWithAFollowUp_AnswersWhileTheFollowUpFirstDispatchIsStillBlocked()
    {
        var gate = new FirstDispatchGate();
        await using var factory = CreateFactory(gate);
        using var client = await LoginAsync(factory);
        var seeded = await PipelineLaunchScenario.SeedAsync(factory, client, followUp: false);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var followUpName = $"tail-follow-{suffix}";
        await SaveAsync(client, seeded.ProjectId, followUpName, $"name: {followUpName}\ntrigger: manual\nstages:\n{StepYaml}");
        var upstreamName = $"tail-up-{suffix}";
        var upstream = await SaveAsync(client, seeded.ProjectId, upstreamName,
            $"name: {upstreamName}\ntrigger: manual\non_success:\n  - pipeline: {followUpName}\nstages:\n{StepYaml}");
        var runId = await TriggerAsync(factory, upstream.Id);

        // Everything but the last task (the workspace cleanup, which ends the run) completes as usual.
        while (await NextTaskAsync(factory, runId) is { Name: not "Cleanup" } task)
            Assert.True(await CompleteAsync(factory, task.Id));
        List<string> followUps = [followUpName];
        gate.Arm();
        try
        {
            Assert.True(await CompleteNextTaskAsync(factory, runId),
                "The completion that ends the run waited for the first stage dispatch of its on_success follow-up instead of answering.");
            await gate.WaitUntilReachedAsync(expected: 1);
            Assert.Equal(PipelineStatus.Success, await StatusAsync(factory, runId));
            Assert.Equal(1, await CountRunsAsync(factory, followUps));
            Assert.Equal(0, await CountTasksOfRunsAsync(factory, followUps));
        }
        finally
        {
            gate.Release();
        }

        await factory.Services.GetRequiredService<IPipelineDeferredFirstDispatch>().WhenIdleAsync();
        Assert.Equal(1, await CountRunsWithTasksAsync(factory, followUps));
        await DriveToTheEndAsync(factory, runId);
        Assert.Equal(PipelineStatus.Success, await StatusAsync(factory, await FirstRunIdAsync(factory, followUpName)));
    }

    /// <summary>
    /// R-4 (after lot N): the first dispatch of the children was already off the request, but each child was still
    /// prepared inline (target resolution, parameters, preflight, run row, run variables, step runs), about 200 ms of
    /// database work per child inside the agent's request, under the run's lock. The completion now only records that
    /// the step starts a child; a background worker prepares it. Measured on the completion call alone (the commands
    /// of its own async flow, not of the workers it hands the work to): its cost must not grow with the number of
    /// children, and the work must still be done afterwards, in step order.
    /// </summary>
    [Fact]
    public async Task ACompletionThatStartsTriggerChildren_CostsTheSameWhateverTheNumberOfChildren()
    {
        var counter = new FlowCommandCounter();
        await using var factory = CreateFactory(new FirstDispatchGate(), counter);
        using var client = await LoginAsync(factory);
        var seeded = await PipelineLaunchScenario.SeedAsync(factory, client, followUp: false);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        const int manyChildren = 6;
        List<string> childNames = [];
        for (var index = 1; index <= manyChildren; index++)
        {
            var name = $"scale-child-{index}-{suffix}";
            childNames.Add(name);
            await SaveAsync(client, seeded.ProjectId, name, $"name: {name}\ntrigger: manual\nstages:\n{StepYaml}");
        }

        // The first orchestration only warms the host (JIT, caches): its numbers are not compared.
        await StartChildrenAndMeasureAsync(factory, client, seeded.ProjectId, $"scale-warm-{suffix}", childNames[..1], counter);
        var one = await StartChildrenAndMeasureAsync(factory, client, seeded.ProjectId, $"scale-one-{suffix}", childNames[..1], counter);
        var many = await StartChildrenAndMeasureAsync(factory, client, seeded.ProjectId, $"scale-many-{suffix}", childNames, counter);

        var perExtraChild = (many.Commands - one.Commands) / (double)(manyChildren - 1);
        Console.WriteLine(
            $"R-4 completion that starts children: 1 child = {one.Commands} commands in {one.Elapsed.TotalMilliseconds:F0} ms, "
            + $"{manyChildren} children = {many.Commands} commands in {many.Elapsed.TotalMilliseconds:F0} ms "
            + $"({perExtraChild:F1} commands per extra child)");
        Assert.True(
            perExtraChild <= 2,
            $"The completion still prepares the children inside the request: {one.Commands} database commands for 1 child, "
            + $"{many.Commands} for {manyChildren} ({perExtraChild:F1} per extra child, {one.Elapsed.TotalMilliseconds:F0} ms "
            + $"then {many.Elapsed.TotalMilliseconds:F0} ms).");
    }

    /// <summary>
    /// A start that the completion recorded but no worker took (the backend restarted between the answer and the start)
    /// must not strand the run: past the grace, the sweep makes the step Pending again and the scheduler dispatches it anew.
    /// </summary>
    [Fact]
    public async Task ATriggerStepRecordedAsStartingWhoseWorkerWasLost_IsReleasedByTheSweepAndStartsItsChildren()
    {
        var holder = new HeldTriggerStarts();
        await using var factory = CreateFactory(new FirstDispatchGate(), holder: holder);
        using var client = await LoginAsync(factory);
        var (runId, childNames) = await SeedOrchestratorAsync(factory, client, "lost", 2);

        holder.Hold = true;
        Assert.True(await CompleteNextTaskAsync(factory, runId));
        // The completion answered with the steps recorded and nothing started: the worker "died" with the intent.
        Assert.Equal(0, await CountChildRunsAsync(factory, runId));
        Assert.Equal(2, await CountStepsAsync(factory, runId, TaskExecutionStatus.Running));
        Assert.Equal(2, holder.Held.Count);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            // A sweep before the grace leaves them alone.
            await RunTriggerSweepAsync(scope);
            Assert.Equal(2, await CountStepsAsync(factory, runId, TaskExecutionStatus.Running));
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().PipelineStepRuns
                .Where(step => step.PipelineRunId == runId && step.Status == TaskExecutionStatus.Running)
                .ExecuteUpdateAsync(set => set.SetProperty(step => step.StartedAt, DateTime.UtcNow.AddMinutes(-10)), Ct);
        }

        holder.Hold = false;
        await using (var scope = factory.Services.CreateAsyncScope())
            await RunTriggerSweepAsync(scope);
        await factory.Services.GetRequiredService<IPipelineDeferredFirstDispatch>().WhenIdleAsync();

        Assert.Equal(2, await CountChildRunsAsync(factory, runId));
        Assert.Equal(childNames, await ChildNamesInLaunchOrderAsync(factory, runId));
        // The intents the dead worker held come back late (a starved worker): they find the steps linked and do nothing.
        await using (var scope = factory.Services.CreateAsyncScope())
            foreach (var late in holder.Held)
                Assert.False(await scope.ServiceProvider.GetRequiredService<IPipelineTriggerStepCoordinator>()
                    .StartDeferredTriggerStepAsync(late, scope.ServiceProvider.GetRequiredService<IPipelineRunLauncher>(), Ct));
        Assert.Equal(2, await CountChildRunsAsync(factory, runId));
        await DriveToTheEndAsync(factory, runId);
        Assert.Equal(PipelineStatus.Success, await StatusAsync(factory, runId));
    }

    /// <summary>
    /// A cancellation that lands between the completion's answer and the start: the steps are cancelled with the run, and the
    /// start that comes after finds them so and starts no child (a child nobody waits for would run on its own).
    /// </summary>
    [Fact]
    public async Task ARunCancelledBeforeTheDeferredStart_StartsNoChild()
    {
        var holder = new HeldTriggerStarts();
        await using var factory = CreateFactory(new FirstDispatchGate(), holder: holder);
        using var client = await LoginAsync(factory);
        var (runId, _) = await SeedOrchestratorAsync(factory, client, "cancelled", 2);

        holder.Hold = true;
        Assert.True(await CompleteNextTaskAsync(factory, runId));
        await using (var scope = factory.Services.CreateAsyncScope())
            Assert.True(await scope.ServiceProvider.GetRequiredService<IPipelineRunService>()
                .CancelRunAsync(runId, PipelineRunCancellation.BySystem("cancelled by the test"), Ct));
        // The cancellation cancels what is Pending; the two steps are Running (no task to cancel), so they wait for their start.
        Assert.Equal(2, await CountStepsAsync(factory, runId, TaskExecutionStatus.Running));

        holder.Hold = false;
        foreach (var held in holder.Held)
            factory.Services.GetRequiredService<IPipelineDeferredFirstDispatch>().StartTriggerStep(held);
        await factory.Services.GetRequiredService<IPipelineDeferredFirstDispatch>().WhenIdleAsync();

        Assert.Equal(0, await CountChildRunsAsync(factory, runId));
        Assert.Equal(2, await CountStepsAsync(factory, runId, TaskExecutionStatus.Cancelled));
        // The run closes through its workspace cleanup task, which the test drives like the agent would.
        await DriveToTheEndAsync(factory, runId);
        Assert.Equal(PipelineStatus.Cancelled, await StatusAsync(factory, runId));
    }

    /// <summary>
    /// A webhook, a schedule or a push launches the run from a transaction that commits after the first stage is dispatched.
    /// Its first stage here is a trigger step: the child must be started by that launch (a worker reading the step from
    /// its own connection would find nothing before the commit and leave it to the sweep, whose grace is minutes).
    /// </summary>
    [Fact]
    public async Task AnAutomatedLaunchInATransaction_WhoseFirstStageIsATrigger_StartsItsChildWithoutWaitingForTheSweep()
    {
        await using var factory = CreateFactory(new FirstDispatchGate());
        using var client = await LoginAsync(factory);
        var seeded = await PipelineLaunchScenario.SeedAsync(factory, client, followUp: false);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var childName = $"webhook-child-{suffix}";
        await SaveAsync(client, seeded.ProjectId, childName, $"name: {childName}\ntrigger: manual\nstages:\n{StepYaml}");
        var orchestratorName = $"webhook-orch-{suffix}";
        var orchestrator = await SaveAsync(client, seeded.ProjectId, orchestratorName,
            $"name: {orchestratorName}\ntrigger: manual\nstages:\n  - name: Orchestrate\n    steps:\n"
            + $"      - name: child1\n        type: trigger\n        pipeline: {childName}\n");

        int runId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var transaction = scope.ServiceProvider.GetRequiredService<IDbTransactionScope>();
            var runs = scope.ServiceProvider.GetRequiredService<IPipelineRunService>();
            var run = await transaction.ExecuteInTransactionAsync(
                () => runs.TriggerAutomatedRunAsync(orchestrator.Id, "Webhook", null, Ct), Ct);
            runId = Assert.IsType<PipelineRunDto>(run).Id;
        }

        // No sweep runs in this test: the child can only come from the launch itself.
        for (var attempt = 0; attempt < 200 && await CountChildRunsAsync(factory, runId) == 0; attempt++)
        {
            await factory.Services.GetRequiredService<IPipelineDeferredFirstDispatch>().WhenIdleAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
        }

        Assert.Equal(1, await CountChildRunsAsync(factory, runId));
        Assert.Equal(0, await CountStepsAsync(factory, runId, TaskExecutionStatus.Failed));
    }

    /// <summary>
    /// The sweep releases a start no worker took, but only while its run is running. In a run that ended meanwhile no child
    /// will ever come: the step is cancelled (not left as a running spinner) and nothing advances or changes the run.
    /// </summary>
    [Fact]
    public async Task ATriggerStepRecordedAsStartingInARunThatEnded_IsCancelledByTheSweepAndTheRunStaysAsItEnded()
    {
        var holder = new HeldTriggerStarts();
        await using var factory = CreateFactory(new FirstDispatchGate(), holder: holder);
        using var client = await LoginAsync(factory);
        var (runId, _) = await SeedOrchestratorAsync(factory, client, "ended", 2);
        holder.Hold = true;
        Assert.True(await CompleteNextTaskAsync(factory, runId));
        Assert.Equal(2, await CountStepsAsync(factory, runId, TaskExecutionStatus.Running));

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.PipelineRuns.Where(run => run.Id == runId)
                .ExecuteUpdateAsync(set => set.SetProperty(run => run.Status, PipelineStatus.Failed), Ct);
            await db.PipelineStepRuns.Where(step => step.PipelineRunId == runId && step.Status == TaskExecutionStatus.Running)
                .ExecuteUpdateAsync(set => set.SetProperty(step => step.StartedAt, DateTime.UtcNow.AddMinutes(-10)), Ct);
            await RunTriggerSweepAsync(scope);
        }

        Assert.Equal(2, await CountStepsAsync(factory, runId, TaskExecutionStatus.Cancelled));
        Assert.Equal(0, await CountStepsAsync(factory, runId, TaskExecutionStatus.Running));
        Assert.Equal(PipelineStatus.Failed, await StatusAsync(factory, runId));
        Assert.Equal(0, await CountChildRunsAsync(factory, runId));
    }

    /// <summary>
    /// A start that threw after the child run was created leaves a step with no link and a child nobody waits for. The
    /// recovery finds the child by the step's idempotency key (on the real database, not a double) and links it.
    /// </summary>
    [Fact]
    public async Task AChildCreatedWhoseLinkWasNeverSaved_IsLinkedBackToItsStepByItsIdempotencyKey()
    {
        await using var factory = CreateFactory(new FirstDispatchGate());
        using var client = await LoginAsync(factory);
        var (runId, _) = await SeedOrchestratorAsync(factory, client, "unlinked", 1);
        Assert.True(await CompleteNextTaskAsync(factory, runId));
        await factory.Services.GetRequiredService<IPipelineDeferredFirstDispatch>().WhenIdleAsync();

        int stepId;
        int childId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var step = await db.PipelineStepRuns.SingleAsync(item => item.PipelineRunId == runId && item.TriggeredRunId != null, Ct);
            stepId = step.Id;
            childId = step.TriggeredRunId!.Value;
            // As if the save of the link had failed after the child was created.
            step.TriggeredRunId = null;
            await db.SaveChangesAsync(Ct);
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var deferred = new PipelineDeferredTriggerStep(
                runId, stepId, "Orchestrate", new PipelineStepDefinition { Name = "child1", Type = "trigger" },
                new Dictionary<string, string>(), [], null, false);
            Assert.True(await scope.ServiceProvider.GetRequiredService<IPipelineTriggerStepCoordinator>()
                .TryLinkStartedChildAsync(deferred, Ct));
        }

        await using (var scope = factory.Services.CreateAsyncScope())
            Assert.Equal(childId, (await scope.ServiceProvider.GetRequiredService<AppDbContext>().PipelineStepRuns.AsNoTracking()
                .SingleAsync(item => item.Id == stepId, Ct)).TriggeredRunId);
    }

    private async Task<(int RunId, List<string> ChildNames)> SeedOrchestratorAsync(
        WebApplicationFactory<Program> factory, HttpClient client, string prefix, int children)
    {
        var seeded = await PipelineLaunchScenario.SeedAsync(factory, client, followUp: false);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        List<string> childNames = [];
        for (var index = 1; index <= children; index++)
        {
            var name = $"{prefix}-child-{index}-{suffix}";
            childNames.Add(name);
            await SaveAsync(client, seeded.ProjectId, name, $"name: {name}\ntrigger: manual\nstages:\n{StepYaml}");
        }

        var triggers = string.Join("\n", childNames.Select((name, index) =>
            $"      - name: child{index + 1}\n        type: trigger\n        pipeline: {name}"));
        var orchestratorName = $"{prefix}-orch-{suffix}";
        var orchestrator = await SaveAsync(client, seeded.ProjectId, orchestratorName,
            $"name: {orchestratorName}\ntrigger: manual\nstages:\n{StepYaml}  - name: Orchestrate\n    steps:\n{triggers}\n");
        return (await TriggerAsync(factory, orchestrator.Id), childNames);
    }

    private static async Task<int> CountStepsAsync(WebApplicationFactory<Program> factory, int runId, TaskExecutionStatus status)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().PipelineStepRuns.AsNoTracking()
            .CountAsync(step => step.PipelineRunId == runId && step.StageName == "Orchestrate" && step.Status == status, Ct);
    }

    /// <summary>One pass of the sweep that releases starts no worker took (the production service, its own grace).</summary>
    private static Task RunTriggerSweepAsync(AsyncServiceScope scope)
    {
        var provider = scope.ServiceProvider;
        var sweep = new PipelineTriggerReconcileService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<PipelineTriggerReconcileService>>(),
            provider.GetRequiredService<IOptions<BackgroundServicesOptions>>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<IPostgresLeaderLease>());
        return sweep.ReconcileAsync(Ct);
    }

    /// <summary>The real deferral, except that while <see cref="Hold"/> is set the trigger starts it is given are kept
    /// (the worker that was to take them is "lost") instead of being started.</summary>
    private sealed class HeldTriggerStarts
    {
        public volatile bool Hold;
        public List<PipelineDeferredTriggerStep> Held { get; } = [];
    }

    private sealed class HoldingDeferral(IPipelineDeferredFirstDispatch inner, HeldTriggerStarts holder) : IPipelineDeferredFirstDispatch
    {
        public void Start(
            int runId, int pipelineId, PipelineYamlDefinition definition,
            Dictionary<string, string> resolvedVariables, HashSet<string> secretKeys, string? initiatedBy) =>
            inner.Start(runId, pipelineId, definition, resolvedVariables, secretKeys, initiatedBy);

        public void StartTriggerStep(PipelineDeferredTriggerStep step)
        {
            if (holder.Hold) lock (holder.Held) holder.Held.Add(step);
            else inner.StartTriggerStep(step);
        }

        public Task WhenIdleAsync() => inner.WhenIdleAsync();
    }

    private sealed record Measure(int Commands, TimeSpan Elapsed);

    /// <summary>Launches an orchestrator with one trigger step per child, completes the task that advances it to the trigger
    /// stage (measured), then lets the whole chain run to its end. The children are launched in the step order.</summary>
    private static async Task<Measure> StartChildrenAndMeasureAsync(
        WebApplicationFactory<Program> factory, HttpClient client, int projectId, string orchestratorName,
        List<string> childNames, FlowCommandCounter counter)
    {
        var triggers = string.Join("\n", childNames.Select((name, index) =>
            $"      - name: child{index + 1}\n        type: trigger\n        pipeline: {name}"));
        var orchestrator = await SaveAsync(client, projectId, orchestratorName,
            $"name: {orchestratorName}\ntrigger: manual\nstages:\n{StepYaml}  - name: Orchestrate\n    steps:\n{triggers}\n");
        var runId = await TriggerAsync(factory, orchestrator.Id);
        var task = Assert.IsType<PendingTask>(await NextTaskAsync(factory, runId));
        await using (var scope = factory.Services.CreateAsyncScope())
            Assert.True(await scope.ServiceProvider.GetRequiredService<ITaskService>().StartTaskAsync(task.Id, Ct));

        var measure = await counter.MeasureAsync(async () =>
        {
            await using var scope = factory.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ITaskService>().CompleteTaskAsync(
                task.Id, new TaskResultDto { TaskId = task.Id, Status = TaskExecutionStatus.Success, ExitCode = 0 }, Ct);
        });
        Assert.True(measure.Answered);

        await factory.Services.GetRequiredService<IPipelineDeferredFirstDispatch>().WhenIdleAsync();
        Assert.Equal(childNames.Count, await CountChildRunsAsync(factory, runId));
        // Launched in the order of the steps: the first step's child has the lowest run id.
        Assert.Equal(childNames, await ChildNamesInLaunchOrderAsync(factory, runId));
        await DriveToTheEndAsync(factory, runId);
        Assert.Equal(PipelineStatus.Success, await StatusAsync(factory, runId));
        return new Measure(measure.Commands, measure.Elapsed);
    }

    private static async Task<List<string>> ChildNamesInLaunchOrderAsync(WebApplicationFactory<Program> factory, int parentRunId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.PipelineStepRuns.AsNoTracking()
            .Where(step => step.PipelineRunId == parentRunId && step.TriggeredRunId != null)
            .OrderBy(step => step.TriggeredRunId)
            .Select(step => db.PipelineRuns.Where(run => run.Id == step.TriggeredRunId).Select(run => run.Pipeline!.Name).First())
            .ToListAsync(Ct);
    }

    private static async Task<int> CountChildRunsAsync(WebApplicationFactory<Program> factory, int parentRunId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().PipelineStepRuns.AsNoTracking()
            .CountAsync(step => step.PipelineRunId == parentRunId && step.TriggeredRunId != null, Ct);
    }

    private WebApplicationFactory<Program> CreateFactory(
        FirstDispatchGate gate, FlowCommandCounter? counter = null, HeldTriggerStarts? holder = null) =>
        new AetheusWebApplicationFactory(fixture.ConnectionString).WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddScoped<IPipelineStageDispatchPlanner>(provider => new GatedPlanner(
                ActivatorUtilities.CreateInstance<PipelineStageDispatchPlanner>(provider), gate));
            if (counter is not null)
                services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(counter));
            if (holder is not null)
            {
                services.Remove(services.Single(descriptor => descriptor.ServiceType == typeof(IPipelineDeferredFirstDispatch)));
                services.AddSingleton<IPipelineDeferredFirstDispatch>(provider => new HoldingDeferral(
                    ActivatorUtilities.CreateInstance<PipelineDeferredFirstDispatch>(provider), holder));
            }
        }));

    /// <summary>Counts the database commands run by the async flow of one measured call, and nothing else: the background
    /// work the call hands off starts without its execution context (as the deferred dispatches do), so it is not counted.</summary>
    private sealed class FlowCommandCounter : DbCommandInterceptor
    {
        private static readonly AsyncLocal<int[]?> Current = new();

        public async Task<(bool Answered, int Commands, TimeSpan Elapsed)> MeasureAsync(Func<Task<bool>> call)
        {
            var tally = new int[1];
            Current.Value = tally;
            var watch = Stopwatch.StartNew();
            try
            {
                var answered = await call();
                return (answered, tally[0], watch.Elapsed);
            }
            finally
            {
                Current.Value = null;
            }
        }

        private static void Count()
        {
            if (Current.Value is { } tally) Interlocked.Increment(ref tally[0]);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Count();
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count();
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Count();
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count();
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        {
            Count();
            return result;
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Count();
            return ValueTask.FromResult(result);
        }
    }

    private static async Task<HttpClient> LoginAsync(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        IntegrationAuth.SetBearer(client, await IntegrationAuth.LoginAsAdminAsync(client, Ct));
        return client;
    }

    private static Task<PipelineDto> SaveAsync(HttpClient client, int projectId, string name, string yaml) =>
        PipelineLaunchScenario.PostAsync<PipelineDto>(client, "/api/pipelines", new CreatePipelineRequest
        {
            Name = name,
            Description = "saved through the API, committed to the project's repository",
            ProjectId = projectId,
            SourceBranch = "main",
            YamlDefinition = yaml
        });

    private static async Task<int> TriggerAsync(WebApplicationFactory<Program> factory, int pipelineId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var run = await scope.ServiceProvider.GetRequiredService<IPipelineRunService>().TriggerRunAsync(pipelineId, ct: Ct);
        return Assert.IsType<PipelineRunDto>(run).Id;
    }

    private sealed record PendingTask(int Id, string Name);

    private static async Task<PendingTask?> NextTaskAsync(WebApplicationFactory<Program> factory, int runId)
    {
        // The next stage is dispatched by the completion before it answers, but a stage a deferred dispatch starts may land
        // a moment later: wait for it, bounded.
        for (var attempt = 0; attempt < 100; attempt++)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var task = await db.Tasks.AsNoTracking()
                .Where(item => item.PipelineRunId == runId
                    && (item.Status == TaskExecutionStatus.Pending || item.Status == TaskExecutionStatus.Assigned))
                .OrderBy(item => item.Id).Select(item => new PendingTask(item.Id, item.Name)).FirstOrDefaultAsync(Ct);
            if (task is not null) return task;
            if (await db.PipelineRuns.AsNoTracking().Where(run => run.Id == runId).Select(run => run.Status).SingleAsync(Ct)
                is not PipelineStatus.Running) return null;
            await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
        }

        return null;
    }

    /// <summary>Completes the run's next task and reports whether the completion answered (it is bounded, a completion that
    /// waits for held work never does).</summary>
    private static async Task<bool> CompleteNextTaskAsync(WebApplicationFactory<Program> factory, int runId)
    {
        var task = Assert.IsType<PendingTask>(await NextTaskAsync(factory, runId));
        var completion = CompleteAsync(factory, task.Id);
        var finished = await Task.WhenAny(completion, Task.Delay(TimeSpan.FromSeconds(60), Ct));
        return ReferenceEquals(completion, finished) && await completion;
    }

    private static async Task<bool> CompleteAsync(WebApplicationFactory<Program> factory, int taskId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var tasks = scope.ServiceProvider.GetRequiredService<ITaskService>();
        Assert.True(await tasks.StartTaskAsync(taskId, Ct));
        return await tasks.CompleteTaskAsync(taskId, new TaskResultDto { TaskId = taskId, Status = TaskExecutionStatus.Success, ExitCode = 0 }, Ct);
    }

    /// <summary>Plays the runner for every run of the project until nothing is left to run: each completion dispatches the
    /// next stage, or ends the run, through the real engine.</summary>
    private static async Task DriveToTheEndAsync(WebApplicationFactory<Program> factory, int runId)
    {
        for (var round = 0; round < 80; round++)
        {
            await factory.Services.GetRequiredService<IPipelineDeferredFirstDispatch>().WhenIdleAsync();
            List<int> taskIds;
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                taskIds = await db.Tasks.AsNoTracking()
                    .Where(item => item.PipelineRunId != null
                        && (item.Status == TaskExecutionStatus.Pending || item.Status == TaskExecutionStatus.Assigned))
                    .OrderBy(item => item.Id).Select(item => item.Id).ToListAsync(Ct);
            }

            if (taskIds.Count == 0)
            {
                if (await StatusAsync(factory, runId) is not PipelineStatus.Running) return;
                await Task.Delay(TimeSpan.FromMilliseconds(250), Ct);
                continue;
            }

            foreach (var taskId in taskIds) Assert.True(await CompleteAsync(factory, taskId));
        }
    }

    private static async Task<PipelineStatus> StatusAsync(WebApplicationFactory<Program> factory, int runId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().PipelineRuns.AsNoTracking()
            .Where(run => run.Id == runId).Select(run => run.Status).SingleAsync(Ct);
    }

    private static async Task<int> FirstRunIdAsync(WebApplicationFactory<Program> factory, string pipelineName)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().PipelineRuns.AsNoTracking()
            .Where(run => run.Pipeline!.Name == pipelineName).OrderBy(run => run.Id).Select(run => run.Id).FirstAsync(Ct);
    }

    private static async Task<int> CountRunsAsync(WebApplicationFactory<Program> factory, List<string> pipelineNames)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().PipelineRuns.AsNoTracking()
            .CountAsync(run => pipelineNames.Contains(run.Pipeline!.Name), Ct);
    }

    private static async Task<int> CountTasksOfRunsAsync(WebApplicationFactory<Program> factory, List<string> pipelineNames)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Tasks.AsNoTracking()
            .CountAsync(task => task.PipelineRun != null && pipelineNames.Contains(task.PipelineRun.Pipeline!.Name), Ct);
    }

    private static async Task<int> CountRunsWithTasksAsync(WebApplicationFactory<Program> factory, List<string> pipelineNames)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().PipelineRuns.AsNoTracking()
            .CountAsync(run => pipelineNames.Contains(run.Pipeline!.Name) && run.Tasks.Any(), Ct);
    }

    /// <summary>Holds every first stage dispatch while armed (the dispatch of a launched run: the advance of a run that is
    /// already running goes through the other overload and is never held).</summary>
    private sealed class FirstDispatchGate
    {
        private readonly object _sync = new();
        private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _armed;
        private int _reached;

        public void Arm()
        {
            lock (_sync) (_armed, _reached) = (true, 0);
        }

        public void Release() => _released.TrySetResult();

        public Task? Take()
        {
            lock (_sync)
            {
                if (!_armed) return null;
                _reached++;
                return _released.Task;
            }
        }

        public async Task WaitUntilReachedAsync(int expected)
        {
            for (var attempt = 0; attempt < 300; attempt++)
            {
                lock (_sync)
                    if (_reached >= expected) return;
                await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
            }

            Assert.Fail($"Only {_reached} of {expected} first stage dispatches were started after the completion answered.");
        }
    }

    private sealed class GatedPlanner(IPipelineStageDispatchPlanner inner, FirstDispatchGate gate) : IPipelineStageDispatchPlanner
    {
        public Task<bool> CreateTasksForNextStageAsync(
            int runId, PipelineYamlDefinition definition, Dictionary<string, string> resolvedVars,
            List<PipelineStepRun> pendingSteps, int? organizationId, HashSet<string> secretKeys,
            IPipelineChildRunLauncher launcher, CancellationToken ct, int? ownerProjectId = null, PipelineRun? loadedRun = null) =>
            inner.CreateTasksForNextStageAsync(
                runId, definition, resolvedVars, pendingSteps, organizationId, secretKeys, launcher, ct, ownerProjectId, loadedRun);

        public async Task<bool> CreateTasksForNextStageAsync(
            int runId, PipelineYamlDefinition definition, Dictionary<string, string> resolvedVars,
            HashSet<string> secretKeys, IPipelineChildRunLauncher launcher, CancellationToken ct)
        {
            if (gate.Take() is { } held) await held.WaitAsync(ct);
            return await inner.CreateTasksForNextStageAsync(runId, definition, resolvedVars, secretKeys, launcher, ct);
        }
    }
}
