// SPDX-License-Identifier: EUPL-1.2
using System.Reflection;
using System.Text.Json;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// <c>skip_without_agent</c> of a trigger step (user decision 2026-12-21, the optional Windows CI of
/// application-candidate@10) on the real engine and a real PostgreSQL: the pipelines are saved and launched as in
/// production, the test plays the agents (a server row and the completion of its tasks) and the clock of the
/// reconciliation sweep. Nothing of the engine is doubled.
/// </summary>
public sealed class TriggerSkipWithoutAgentIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private const string WindowsStage = "Windows CI";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ── No agent ─────────────────────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)] // no Windows server is registered at all
    [InlineData(true)] // one is registered, and offline
    public async Task NoWindowsAgent_TheStepIsSkippedAfterTheGrace_NoChildIsLaunched_AndTheCandidateEndsSuccess(bool registered)
    {
        await using var bench = await Bench.CreateAsync(fixture);
        if (registered) await bench.AddWindowsAgentAsync(ServerStatus.Offline);
        var runId = await bench.LaunchToTheWindowsStageAsync();

        await bench.SweepAsync(minutes: 0);
        Assert.Equal(TaskExecutionStatus.Running, (await bench.WindowsStepAsync(runId)).Status);
        await bench.SweepAsync(minutes: 3);
        await bench.SweepAsync(minutes: 6);

        var step = await bench.WindowsStepAsync(runId);
        Assert.Equal(TaskExecutionStatus.Skipped, step.Status);
        Assert.Null(step.TriggeredRunId);
        Assert.Contains("online", step.SkippedReason, StringComparison.Ordinal);
        Assert.Contains("\"WIN_SKIPPED\":\"true\"", step.OutputVariablesJson, StringComparison.Ordinal);
        Assert.Equal(0, await bench.CountChildRunsAsync());
        await bench.DriveToTheEndAsync(runId);
        Assert.Equal(PipelineStatus.Success, await bench.StatusAsync(runId));
        // B1: the reason is on the run too, as a problem the front says in the user's language.
        Assert.Contains("TriggerSkipped", await bench.WarningsAsync(runId), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWindowsAgentBackWithinTheGrace_TheChildIsLaunched_AndNothingIsSkipped()
    {
        await using var bench = await Bench.CreateAsync(fixture);
        var agent = await bench.AddWindowsAgentAsync(ServerStatus.Offline);
        var runId = await bench.LaunchToTheWindowsStageAsync();
        await bench.SweepAsync(minutes: 1);

        await bench.SetAgentAsync(agent, ServerStatus.Online);
        await bench.SweepAsync(minutes: 3);
        await bench.IdleAsync();

        Assert.Equal(1, await bench.CountChildRunsAsync());
        var step = await bench.WindowsStepAsync(runId);
        Assert.Equal(TaskExecutionStatus.Running, step.Status);
        Assert.NotNull(step.TriggeredRunId);
        await bench.DriveToTheEndAsync(runId);
        Assert.Equal(PipelineStatus.Success, await bench.StatusAsync(runId));
        Assert.Equal(TaskExecutionStatus.Success, (await bench.WindowsStepAsync(runId)).Status);
    }

    [Fact]
    public async Task AWindowsAgentAwayForThePlannedRebootOfItsMachine_IsWaitedFor_AndTheAbsenceCountsFromTheEndOfTheReboot()
    {
        await using var bench = await Bench.CreateAsync(fixture);
        var agent = await bench.AddWindowsAgentAsync(ServerStatus.Offline);
        await bench.PlanRebootNowAsync(agent);
        var runId = await bench.LaunchToTheWindowsStageAsync();

        foreach (var minutes in new[] { 0, 3, 6, 9 })
            await bench.SweepAsync(minutes);
        Assert.Equal(TaskExecutionStatus.Running, (await bench.WindowsStepAsync(runId)).Status);

        // No reboot is planned at this hour any more, and the agent is still not there.
        await bench.PlanRebootNowAsync(agent, planned: false);
        await bench.SweepAsync(minutes: 10);
        Assert.Equal(TaskExecutionStatus.Running, (await bench.WindowsStepAsync(runId)).Status);
        await bench.SweepAsync(minutes: 13);
        Assert.Equal(TaskExecutionStatus.Skipped, (await bench.WindowsStepAsync(runId)).Status);
    }

    // ── Agent lost, agent busy ───────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheAgentLostWhileTheChildWaits_IsWaitedForDuringTheGrace_ThenTheChildIsCancelled_AndTheCandidateGoesOn()
    {
        await using var bench = await Bench.CreateAsync(fixture);
        var agent = await bench.AddWindowsAgentAsync(ServerStatus.Online);
        var runId = await bench.LaunchToTheWindowsStageAsync();
        var childId = Assert.IsType<int>((await bench.WindowsStepAsync(runId)).TriggeredRunId);

        await bench.SetAgentAsync(agent, ServerStatus.Offline);
        await bench.SweepAsync(minutes: 5);
        Assert.Equal(TaskExecutionStatus.Running, (await bench.WindowsStepAsync(runId)).Status);
        Assert.Equal(PipelineStatus.Running, await bench.StatusAsync(childId));

        await bench.SweepAsync(minutes: 8);

        Assert.Equal(TaskExecutionStatus.Skipped, (await bench.WindowsStepAsync(runId)).Status);
        await bench.DriveToTheEndAsync(runId);
        Assert.Equal(PipelineStatus.Success, await bench.StatusAsync(runId));
        await bench.DriveToTheEndAsync(childId);
        Assert.Equal(PipelineStatus.Cancelled, await bench.StatusAsync(childId));
    }

    [Fact]
    public async Task AnAgentOnlineButBusy_IsWaitedFor_AsInV9()
    {
        await using var bench = await Bench.CreateAsync(fixture);
        await bench.AddWindowsAgentAsync(ServerStatus.Online);
        var runId = await bench.LaunchToTheWindowsStageAsync();

        // Nobody picks the child for 40 minutes: the agent works for another run.
        foreach (var minutes in new[] { 5, 20, 40 }) await bench.SweepAsync(minutes);

        var step = await bench.WindowsStepAsync(runId);
        Assert.Equal(TaskExecutionStatus.Running, step.Status);
        await bench.DriveToTheEndAsync(runId);
        Assert.Equal(PipelineStatus.Success, await bench.StatusAsync(runId));
        Assert.Equal(TaskExecutionStatus.Success, (await bench.WindowsStepAsync(runId)).Status);
    }

    // ── What is not a lack of agent ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ARealWindowsFailure_StillFailsTheCandidate()
    {
        await using var bench = await Bench.CreateAsync(fixture);
        var agent = await bench.AddWindowsAgentAsync(ServerStatus.Online);
        var runId = await bench.LaunchToTheWindowsStageAsync();
        var childId = Assert.IsType<int>((await bench.WindowsStepAsync(runId)).TriggeredRunId);

        await bench.CompleteNextTaskAsync(childId, TaskExecutionStatus.Failed);
        await bench.SetAgentAsync(agent, ServerStatus.Offline);
        await bench.DriveToTheEndAsync(childId);
        foreach (var minutes in new[] { 5, 8, 11 }) await bench.SweepAsync(minutes);
        await bench.DriveToTheEndAsync(runId);

        Assert.Equal(TaskExecutionStatus.Failed, (await bench.WindowsStepAsync(runId)).Status);
        Assert.Equal(PipelineStatus.Failed, await bench.StatusAsync(runId));
    }

    [Fact]
    public async Task AChildAnAgentPicked_IsNeverSkipped_EvenWhenThatAgentGoesAway()
    {
        await using var bench = await Bench.CreateAsync(fixture);
        var agent = await bench.AddWindowsAgentAsync(ServerStatus.Online);
        var runId = await bench.LaunchToTheWindowsStageAsync();
        var childId = Assert.IsType<int>((await bench.WindowsStepAsync(runId)).TriggeredRunId);
        await bench.StartNextTaskAsync(childId);

        await bench.SetAgentAsync(agent, ServerStatus.Offline);
        foreach (var minutes in new[] { 5, 8, 11 }) await bench.SweepAsync(minutes);

        Assert.Equal(TaskExecutionStatus.Running, (await bench.WindowsStepAsync(runId)).Status);
        Assert.Equal(PipelineStatus.Running, await bench.StatusAsync(childId));
    }

    [Fact]
    public async Task TheChildThatEndsFirst_WinsTheRace_AndItsResultStands()
    {
        await using var bench = await Bench.CreateAsync(fixture);
        var agent = await bench.AddWindowsAgentAsync(ServerStatus.Online);
        var runId = await bench.LaunchToTheWindowsStageAsync();
        var childId = Assert.IsType<int>((await bench.WindowsStepAsync(runId)).TriggeredRunId);
        await bench.SetAgentAsync(agent, ServerStatus.Offline);
        await bench.SweepAsync(minutes: 5);

        // The agent comes back between two sweeps, builds the whole child and leaves; the next sweep must not undo it.
        await bench.SetAgentAsync(agent, ServerStatus.Online);
        await bench.DriveToTheEndAsync(childId);
        await bench.SetAgentAsync(agent, ServerStatus.Offline);
        await bench.SweepAsync(minutes: 8);

        Assert.Equal(TaskExecutionStatus.Success, (await bench.WindowsStepAsync(runId)).Status);
        Assert.Equal(PipelineStatus.Success, await bench.StatusAsync(childId));
    }

    // ── The engine stops half-way, and a retry ───────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheEngineStoppedBetweenTheSkipAndTheCancellation_TheNextSweepCancelsTheOrphanChild_AndTheCandidateEndsSuccess()
    {
        await using var bench = await Bench.CreateAsync(fixture);
        var agent = await bench.AddWindowsAgentAsync(ServerStatus.Online);
        var runId = await bench.LaunchToTheWindowsStageAsync();
        var childId = Assert.IsType<int>((await bench.WindowsStepAsync(runId)).TriggeredRunId);
        await bench.SetAgentAsync(agent, ServerStatus.Offline);
        // Exactly what the database holds when the engine stops right after the skip was committed.
        await bench.WithDbAsync(db => db.PipelineStepRuns
            .Where(step => step.PipelineRunId == runId && step.StageName == WindowsStage)
            .ExecuteUpdateAsync(set => set
                .SetProperty(step => step.Status, TaskExecutionStatus.Skipped)
                .SetProperty(step => step.ExitCode, 0)
                .SetProperty(step => step.SkippedReason, "skipped")
                .SetProperty(step => step.CompletedAt, DateTime.UtcNow), Ct));

        await bench.SweepAsync(minutes: 5);
        await bench.DriveToTheEndAsync(childId);
        await bench.DriveToTheEndAsync(runId);

        Assert.Equal(PipelineStatus.Cancelled, await bench.StatusAsync(childId));
        Assert.Equal(TaskExecutionStatus.Skipped, (await bench.WindowsStepAsync(runId)).Status);
        Assert.Equal(PipelineStatus.Success, await bench.StatusAsync(runId));
    }

    /// <summary>The child is cancelled, then the parent cannot be advanced (a lost connection, for instance): the skip stands,
    /// the cancelled child is never read as a failure of the step, and a later sweep takes the candidate on.</summary>
    [Fact]
    public async Task TheParentThatCannotBeAdvancedAfterTheCancellation_KeepsItsSkip_AndTheCandidateEndsSuccess()
    {
        await using var bench = await Bench.CreateAsync(fixture);
        var agent = await bench.AddWindowsAgentAsync(ServerStatus.Online);
        var runId = await bench.LaunchToTheWindowsStageAsync();
        var childId = Assert.IsType<int>((await bench.WindowsStepAsync(runId)).TriggeredRunId);
        await bench.SetAgentAsync(agent, ServerStatus.Offline);

        await bench.SweepAsync(minutes: 5, advanceFails: true);
        await bench.SweepAsync(minutes: 8, advanceFails: true);
        await bench.DriveToTheEndAsync(childId);
        await bench.SweepAsync(minutes: 11);
        await bench.DriveToTheEndAsync(runId);

        Assert.Equal(TaskExecutionStatus.Skipped, (await bench.WindowsStepAsync(runId)).Status);
        Assert.Equal(PipelineStatus.Cancelled, await bench.StatusAsync(childId));
        Assert.Equal(PipelineStatus.Success, await bench.StatusAsync(runId));
    }

    /// <summary>W7: the skipped step is the last of the run, so no step is left Pending for the scheduler recovery to find; a
    /// later sweep takes the run on all the same, whether the skip had a child to cancel or none, and whether the run has
    /// a workspace to clean up or only triggers.</summary>
    [Theory]
    [InlineData(true, Stages.WindowsOnly)]
    [InlineData(false, Stages.WindowsOnly)]
    [InlineData(false, Stages.WindowsLast)]
    public async Task ASkipOnTheLastStep_ThatCannotBeAdvanced_IsTakenOnByALaterSweep(bool childLaunched, Stages stages)
    {
        await using var bench = await Bench.CreateAsync(fixture, stages);
        var agent = await bench.AddWindowsAgentAsync(childLaunched ? ServerStatus.Online : ServerStatus.Offline);
        var runId = await bench.LaunchToTheWindowsStageAsync();
        await bench.SetAgentAsync(agent, ServerStatus.Offline);

        await bench.SweepAsync(minutes: 5, advanceFails: true);
        await bench.SweepAsync(minutes: 8, advanceFails: true);
        Assert.Equal(TaskExecutionStatus.Skipped, (await bench.WindowsStepAsync(runId)).Status);
        Assert.Equal(PipelineStatus.Running, await bench.StatusAsync(runId));
        await bench.SweepAsync(minutes: 11);
        await bench.DriveToTheEndAsync(runId);

        Assert.Equal(PipelineStatus.Success, await bench.StatusAsync(runId));
        Assert.Equal(TaskExecutionStatus.Skipped, (await bench.WindowsStepAsync(runId)).Status);
    }

    /// <summary>The update that writes the skip reads the tasks of the child itself: an agent that picked one since the sweep
    /// read them, or a child linked since, keeps the step.</summary>
    [Fact]
    public async Task TheSkip_IsRefusedByTheDatabase_OnceAnAgentHasPickedTheChild()
    {
        await using var bench = await Bench.CreateAsync(fixture);
        await bench.AddWindowsAgentAsync(ServerStatus.Online);
        var runId = await bench.LaunchToTheWindowsStageAsync();
        var step = await bench.WindowsStepAsync(runId);

        Assert.False(await bench.TrySkipAsync(step.Id, childRunId: null));
        await bench.StartNextTaskAsync(Assert.IsType<int>(step.TriggeredRunId));
        Assert.False(await bench.TrySkipAsync(step.Id, step.TriggeredRunId));

        Assert.Equal(TaskExecutionStatus.Running, (await bench.WindowsStepAsync(runId)).Status);
    }

    [Fact]
    public async Task ACandidateCancelledWhileItWaitsForAnAgent_EndsCancelled()
    {
        await using var bench = await Bench.CreateAsync(fixture);
        var runId = await bench.LaunchToTheWindowsStageAsync();
        await bench.SweepAsync(minutes: 0);

        await bench.CancelAsync(runId);
        foreach (var minutes in new[] { 3, 6, 9 }) await bench.SweepAsync(minutes);
        await bench.DriveToTheEndAsync(runId);

        Assert.Equal(PipelineStatus.Cancelled, await bench.StatusAsync(runId));
        Assert.Equal(0, await bench.CountChildRunsAsync());
    }

    [Fact]
    public async Task ARetryOfTheCandidate_WithAnAgentBack_LaunchesTheWindowsCiAnew_WithoutTheReasonOfTheSkip()
    {
        await using var bench = await Bench.CreateAsync(fixture);
        var agent = await bench.AddWindowsAgentAsync(ServerStatus.Online);
        var runId = await bench.LaunchToTheWindowsStageAsync();
        var cancelledChildId = Assert.IsType<int>((await bench.WindowsStepAsync(runId)).TriggeredRunId);
        await bench.SetAgentAsync(agent, ServerStatus.Offline);
        foreach (var minutes in new[] { 5, 8 }) await bench.SweepAsync(minutes);
        await bench.DriveToTheEndAsync(cancelledChildId);
        await bench.CompleteNextTaskAsync(runId, TaskExecutionStatus.Failed);
        await bench.DriveToTheEndAsync(runId);
        Assert.Equal(PipelineStatus.Failed, await bench.StatusAsync(runId));

        await bench.SetAgentAsync(agent, ServerStatus.Online);
        await bench.RetryAsync(runId);
        await bench.CompleteNextTaskAsync(runId, TaskExecutionStatus.Success);
        await bench.IdleAsync();

        var step = await bench.WindowsStepAsync(runId);
        Assert.Null(step.SkippedReason);
        Assert.Null(step.OutputVariablesJson);
        Assert.Equal(TaskExecutionStatus.Running, step.Status);
        Assert.NotEqual(cancelledChildId, Assert.IsType<int>(step.TriggeredRunId));
        Assert.DoesNotContain("TriggerSkipped", await bench.WarningsAsync(runId), StringComparison.Ordinal);
        await bench.DriveToTheEndAsync(runId);
        Assert.Equal(PipelineStatus.Success, await bench.StatusAsync(runId));
        Assert.Equal(TaskExecutionStatus.Success, (await bench.WindowsStepAsync(runId)).Status);
    }

    /// <summary>The step that names the cap of a skipped Windows CI reads the skip by its condition and its script only. The
    /// retry with an agent back replays it, so the release that follows reads no cap of the first pass; a step that read
    /// nothing of the skip keeps its result.</summary>
    [Fact]
    public async Task ARetryOfTheCandidate_WithAnAgentBack_NamesNoCapAnyMore_AndLeavesTheOtherStepsAlone()
    {
        await using var bench = await Bench.CreateAsync(fixture, Stages.CapNamed);
        var agent = await bench.AddWindowsAgentAsync(ServerStatus.Offline);
        var runId = await bench.LaunchToTheWindowsStageAsync();
        foreach (var minutes in new[] { 0, 3, 6 }) await bench.SweepAsync(minutes);
        await bench.PlayStepAsync(runId, "Name the cap", TaskExecutionStatus.Success, "##aetheus[setvariable name=GRADE_CAP]B");
        await bench.PlayStepAsync(runId, "Unconcerned", TaskExecutionStatus.Success);
        Assert.Contains("cap=[B]", await bench.PlayStepAsync(runId, "Release", TaskExecutionStatus.Failed), StringComparison.Ordinal);
        await bench.DriveToTheEndAsync(runId);
        Assert.Equal(PipelineStatus.Failed, await bench.StatusAsync(runId));

        await bench.SetAgentAsync(agent, ServerStatus.Online);
        await bench.RetryAsync(runId);
        await bench.CompleteNextTaskAsync(runId, TaskExecutionStatus.Success);
        await bench.IdleAsync();
        await bench.DriveToTheEndAsync(Assert.IsType<int>((await bench.WindowsStepAsync(runId)).TriggeredRunId));

        Assert.Contains("cap=[]", await bench.PlayStepAsync(runId, "Release", TaskExecutionStatus.Success), StringComparison.Ordinal);
        await bench.DriveToTheEndAsync(runId);
        Assert.Equal(PipelineStatus.Success, await bench.StatusAsync(runId));
        var named = await bench.StepAsync(runId, "Name the cap");
        Assert.Equal(TaskExecutionStatus.Skipped, named.Status);
        Assert.Null(named.OutputVariablesJson);
        Assert.Equal(1, await bench.CountTasksAsync(runId, "Unconcerned"));
    }

    /// <summary>The stages of the candidate: the Windows one and a shell stage after it, the same shell stage before it, the
    /// Windows one alone (a run with no workspace), or the Windows one, the step that names the cap and the release.</summary>
    public enum Stages { WindowsFirst, WindowsLast, WindowsOnly, CapNamed }

    /// <summary>The application, the two pipelines, and the hands of the test: the agents, and the clock of the sweep.</summary>
    private sealed class Bench : IAsyncDisposable
    {
        private readonly WebApplicationFactory<Program> _factory;
        private readonly string _childName;
        private readonly int _candidateId;
        private readonly int _organizationId;
        private readonly ManualTimeProvider _clock = new(DateTimeOffset.UtcNow);
        private readonly DateTimeOffset _start;
        private readonly int _tasksBeforeWindows;
        private PipelineTriggerReconcileService? _sweep;
        private AdvanceFailureScopes? _scopes;

        private Bench(WebApplicationFactory<Program> factory, string childName, int candidateId, int organizationId, Stages stages)
        {
            (_factory, _childName, _candidateId, _organizationId) = (factory, childName, candidateId, organizationId);
            _start = _clock.GetUtcNow();
            // The workspace preparation, and the shell stage when it comes first.
            _tasksBeforeWindows = stages switch { Stages.WindowsOnly => 0, Stages.WindowsLast => 2, _ => 1 };
        }

        public static async Task<Bench> CreateAsync(PostgresFixture fixture, Stages stages = Stages.WindowsFirst)
        {
            var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
            using var client = factory.CreateClient();
            IntegrationAuth.SetBearer(client, await IntegrationAuth.LoginAsAdminAsync(client, Ct));
            var seeded = await PipelineLaunchScenario.SeedAsync(factory, client, followUp: false);
            var suffix = Guid.NewGuid().ToString("N")[..8];
            // The agents of the other tests of the class are not this test's agents.
            await using (var scope = factory.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().Servers
                    .Where(server => server.OsType == OsType.Windows)
                    .ExecuteUpdateAsync(set => set
                        .SetProperty(server => server.Status, ServerStatus.Offline)
                        .SetProperty(server => server.PipelineRunnerEnabled, false), Ct);
            var childName = $"skip-ci-windows-{suffix}";
            await SaveAsync(client, seeded.ProjectId, childName, $"""
                name: {childName}
                trigger: manual
                stages:
                  - name: Build
                    os: windows
                    os_reason: "the Windows head of the desktop application"
                    steps:
                      - name: Compile
                        shell: echo build
                """);
            var candidateName = $"skip-candidate-{suffix}";
            const string report = """
                  - name: Report
                    steps:
                      - name: Report
                        shell: echo skipped=$(WIN_SKIPPED)
                """;
            const string capNamed = """
                  - name: Verdict
                    depends_on: [Windows CI]
                    steps:
                      - name: Name the cap
                        condition: "ne(variables['WIN_SKIPPED'], 'false')"
                        shell: echo "##aetheus[setvariable name=GRADE_CAP]B"
                      - name: Unconcerned
                        shell: echo unconcerned
                  - name: Release
                    depends_on: [Verdict]
                    steps:
                      - name: Release
                        shell: echo "cap=[$(GRADE_CAP)]"
                """;
            var candidate = await SaveAsync(client, seeded.ProjectId, candidateName, $$"""
                name: {{candidateName}}
                trigger: manual
                variables:
                  WIN_SKIPPED: "false"
                  GRADE_CAP: ""
                stages:
                {{(stages == Stages.WindowsLast ? report : string.Empty)}}
                  - name: {{WindowsStage}}
                    steps:
                      - name: Build the Windows head
                        type: trigger
                        pipeline: {{childName}}
                        timeout_seconds: 7200
                        skip_without_agent:
                          os: windows
                          wait_seconds: "120"
                          outputs:
                            WIN_SKIPPED: "true"
                {{stages switch { Stages.WindowsFirst => report, Stages.CapNamed => capNamed, _ => string.Empty }}}
                """);
            return new Bench(factory, childName, candidate.Id, seeded.OrganizationId, stages);
        }

        public ValueTask DisposeAsync() => _factory.DisposeAsync();

        private static Task<PipelineDto> SaveAsync(HttpClient client, int projectId, string name, string yaml) =>
            PipelineLaunchScenario.PostAsync<PipelineDto>(client, "/api/pipelines", new CreatePipelineRequest
            {
                Name = name,
                Description = "saved through the API, committed to the project's repository",
                ProjectId = projectId,
                SourceBranch = "main",
                YamlDefinition = yaml
            });

        public async Task<int> AddWindowsAgentAsync(ServerStatus status)
        {
            var name = $"skip-windows-{Guid.NewGuid():N}"[..24];
            var server = new Server
            {
                Name = name,
                Hostname = name,
                Status = status,
                OsType = OsType.Windows,
                PipelineRunnerEnabled = true,
                LastHeartbeat = DateTime.UtcNow,
                OrganizationId = _organizationId,
                AgentProtocolVersion = AgentProtocol.CurrentVersion,
                AgentCapabilitiesJson = "[\"pipeline.build\",\"shell.execute\"]"
            };
            await WithDbAsync(async db =>
            {
                db.Servers.Add(server);
                return await db.SaveChangesAsync(Ct);
            });
            return server.Id;
        }

        public Task<int> SetAgentAsync(int serverId, ServerStatus status) => WithDbAsync(db => db.Servers
            .Where(server => server.Id == serverId)
            .ExecuteUpdateAsync(set => set.SetProperty(server => server.Status, status), Ct));

        /// <summary>The agent's last reading of its machine: a daily reboot that began a minute ago, or none. The reader of
        /// the application reads the real clock, whose minute this is.</summary>
        public Task<int> PlanRebootNowAsync(int serverId, bool planned = true)
        {
            var at = DateTime.UtcNow.AddMinutes(-1);
            var reading = JsonSerializer.Serialize(new MachineRebootDataDto
            {
                Collected = true,
                Entries = planned
                    ? [new MachineRebootEntryDto { Source = MachineRebootSource.Cron, CronExpression = $"{at.Minute} {at.Hour} * * *", TimeZoneId = "UTC", Detail = "planned" }]
                    : []
            });
            return WithDbAsync(db => db.Servers.Where(server => server.Id == serverId)
                .ExecuteUpdateAsync(set => set.SetProperty(server => server.MachineRebootJson, reading), Ct));
        }

        /// <summary>Launches the candidate and completes what comes before its Windows stage (its workspace preparation), so that stage starts.</summary>
        public async Task<int> LaunchToTheWindowsStageAsync()
        {
            int runId;
            await using (var scope = _factory.Services.CreateAsyncScope())
                runId = Assert.IsType<PipelineRunDto>(await scope.ServiceProvider.GetRequiredService<IPipelineRunService>()
                    .TriggerRunAsync(_candidateId, ct: Ct)).Id;
            for (var task = 0; task < _tasksBeforeWindows; task++)
                await CompleteNextTaskAsync(runId, TaskExecutionStatus.Success);
            await IdleAsync();
            return runId;
        }

        public Task IdleAsync() => _factory.Services.GetRequiredService<IPipelineDeferredFirstDispatch>().WhenIdleAsync();

        /// <summary>One pass of the production sweep, <paramref name="minutes"/> after the test began (one instance for the
        /// whole test, as the singleton of production).</summary>
        public async Task SweepAsync(int minutes, bool advanceFails = false)
        {
            _clock.Set(_start.AddMinutes(minutes));
            var provider = _factory.Services;
            _scopes ??= new AdvanceFailureScopes(provider.GetRequiredService<IServiceScopeFactory>());
            _scopes.Fails = advanceFails;
            _sweep ??= new PipelineTriggerReconcileService(
                _scopes,
                provider.GetRequiredService<ILogger<PipelineTriggerReconcileService>>(),
                provider.GetRequiredService<IOptions<BackgroundServicesOptions>>(),
                _clock,
                provider.GetRequiredService<IPostgresLeaderLease>());
            await _sweep.ReconcileAsync(Ct);
            await IdleAsync();
        }

        public Task<PipelineStepRun> WindowsStepAsync(int runId) => WithDbAsync(db => db.PipelineStepRuns.AsNoTracking()
            .SingleAsync(step => step.PipelineRunId == runId && step.StageName == WindowsStage, Ct));

        public Task<PipelineStepRun> StepAsync(int runId, string name) => WithDbAsync(db => db.PipelineStepRuns.AsNoTracking()
            .SingleAsync(step => step.PipelineRunId == runId && step.StepName == name, Ct));

        public Task<int> CountTasksAsync(int runId, string stepName) => WithDbAsync(db => db.Tasks.AsNoTracking()
            .CountAsync(task => task.PipelineRunId == runId
                && db.PipelineStepRuns.Any(step => step.Id == task.PipelineStepRunId && step.StepName == stepName), Ct));

        /// <summary>Plays the agent that runs the step: its log line when it writes one, then its end. The command it was
        /// given.</summary>
        public async Task<string> PlayStepAsync(int runId, string stepName, TaskExecutionStatus status, string? logLine = null)
        {
            var step = await StepAsync(runId, stepName);
            for (var attempt = 0; attempt < 100; attempt++)
            {
                await IdleAsync();
                var task = await WithDbAsync(db => db.Tasks.AsNoTracking()
                    .Where(task => task.PipelineStepRunId == step.Id
                        && (task.Status == TaskExecutionStatus.Pending || task.Status == TaskExecutionStatus.Assigned))
                    .Select(task => new { task.Id, task.Command }).FirstOrDefaultAsync(Ct));
                if (task is null)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
                    continue;
                }

                if (logLine is not null)
                    await WithDbAsync(async db =>
                    {
                        db.TaskLogs.Add(new TaskLog { TaskId = task.Id, Message = logLine, Timestamp = DateTime.UtcNow });
                        return await db.SaveChangesAsync(Ct);
                    });
                await CompleteAsync(task.Id, status);
                return task.Command;
            }

            var steps = await WithDbAsync(db => db.PipelineStepRuns.AsNoTracking().Where(other => other.PipelineRunId == runId)
                .OrderBy(other => other.Id).Select(other => $"{other.StepName}: {other.Status}").ToListAsync(Ct));
            Assert.Fail($"Step {stepName} of run {runId} has no task to give to an agent ({string.Join(", ", steps)}).");
            return string.Empty;
        }

        public Task<PipelineStatus> StatusAsync(int runId) => WithDbAsync(db => db.PipelineRuns.AsNoTracking()
            .Where(run => run.Id == runId).Select(run => run.Status).SingleAsync(Ct));

        public async Task<string> WarningsAsync(int runId) => await WithDbAsync(db => db.PipelineRuns.AsNoTracking()
            .Where(run => run.Id == runId).Select(run => run.WarningsJson).SingleAsync(Ct)) ?? string.Empty;

        public Task<int> CountChildRunsAsync() => WithDbAsync(db => db.PipelineRuns.AsNoTracking()
            .CountAsync(run => run.Pipeline!.Name == _childName, Ct));

        public async Task RetryAsync(int runId)
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            Assert.NotNull(await scope.ServiceProvider.GetRequiredService<IPipelineRunService>().RetryFailedStepsAsync(runId, Ct));
        }

        public async Task CancelAsync(int runId)
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            Assert.True(await scope.ServiceProvider.GetRequiredService<IPipelineRunService>()
                .CancelRunAsync(runId, PipelineRunCancellation.BySystem("cancelled by the test"), Ct));
        }

        public async Task<bool> TrySkipAsync(int stepId, int? childRunId)
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IPipelineRepository>()
                .TrySkipTriggerStepAsync(stepId, childRunId, null, "skipped", DateTime.UtcNow, Ct);
        }

        public async Task StartNextTaskAsync(int runId)
        {
            var taskId = await NextTaskAsync(runId);
            await using var scope = _factory.Services.CreateAsyncScope();
            Assert.True(await scope.ServiceProvider.GetRequiredService<ITaskService>().StartTaskAsync(taskId, Ct));
        }

        public async Task CompleteNextTaskAsync(int runId, TaskExecutionStatus status) =>
            await CompleteAsync(await NextTaskAsync(runId), status);

        private async Task<int> NextTaskAsync(int runId)
        {
            for (var attempt = 0; attempt < 100; attempt++)
            {
                var taskId = await WithDbAsync(db => WaitingTasks(db, runId).FirstOrDefaultAsync(Ct));
                if (taskId != 0) return taskId;
                await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
            }

            Assert.Fail($"Run {runId} has no task to give to an agent.");
            return 0;
        }

        private static IQueryable<int> WaitingTasks(AppDbContext db, int runId) => db.Tasks.AsNoTracking()
            .Where(task => task.PipelineRunId == runId
                && (task.Status == TaskExecutionStatus.Pending || task.Status == TaskExecutionStatus.Assigned))
            .OrderBy(task => task.IsDeferredCleanup).ThenBy(task => task.Id).Select(task => task.Id);

        private async Task CompleteAsync(int taskId, TaskExecutionStatus status)
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            var tasks = scope.ServiceProvider.GetRequiredService<ITaskService>();
            Assert.True(await tasks.StartTaskAsync(taskId, Ct));
            Assert.True(await tasks.CompleteTaskAsync(
                taskId,
                new TaskResultDto { TaskId = taskId, Status = status, ExitCode = status == TaskExecutionStatus.Success ? 0 : 1 }, Ct));
        }

        /// <summary>Plays the agents of the run and of its child until the run ends.</summary>
        public async Task DriveToTheEndAsync(int runId)
        {
            for (var round = 0; round < 80; round++)
            {
                await IdleAsync();
                if ((await StatusAsync(runId)).IsTerminal()) return;
                var childId = await WithDbAsync(db => db.PipelineStepRuns.AsNoTracking()
                    .Where(step => step.PipelineRunId == runId && step.Status == TaskExecutionStatus.Running && step.TriggeredRunId != null)
                    .Select(step => step.TriggeredRunId).FirstOrDefaultAsync(Ct));
                var played = childId ?? runId;
                var taskId = await WithDbAsync(db => WaitingTasks(db, played).FirstOrDefaultAsync(Ct));
                if (taskId == 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), Ct);
                    continue;
                }

                await CompleteAsync(taskId, TaskExecutionStatus.Success);
            }

            Assert.Fail($"Run {runId} did not end.");
        }

        public async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> read)
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            return await read(scope.ServiceProvider.GetRequiredService<AppDbContext>());
        }
    }

    /// <summary>The application's own scopes, whose run service can be told to fail as it takes a run on, the one failure
    /// a test cannot cause from outside. Everything else is the real service.</summary>
    private sealed class AdvanceFailureScopes(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        public bool Fails { get; set; }

        public IServiceScope CreateScope() => new Scope(inner.CreateScope(), Fails);

        private sealed class Scope(IServiceScope inner, bool fails) : IServiceScope, IServiceProvider
        {
            public IServiceProvider ServiceProvider => this;

            public object? GetService(Type serviceType)
            {
                var service = inner.ServiceProvider.GetService(serviceType);
                if (!fails || service is not IPipelineRunService runs) return service;
                var failing = DispatchProxy.Create<IPipelineRunService, FailingAdvance>();
                ((FailingAdvance)(object)failing).Inner = runs;
                return failing;
            }

            public void Dispose() => inner.Dispose();
        }
    }

    private class FailingAdvance : DispatchProxy
    {
        public IPipelineRunService Inner { get; set; } = default!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name is nameof(IPipelineRunService.AdvanceStageAsync) or nameof(IPipelineRunService.ReconcileRunAsync)
                ? throw new InvalidOperationException("the stage could not be advanced")
                : targetMethod.Invoke(Inner, args);
    }
}
