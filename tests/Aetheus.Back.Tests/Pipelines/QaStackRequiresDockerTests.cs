// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Components.VariableLibraries;
using Aetheus.Back.Components.Vaults;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// wordmorrow-qa run 6035: two Linux runners were online, the one without Docker took the QA of a project that declares a
/// Compose file, and the run failed once its stack had to be prepared. The shipped <c>application-qa</c> template now demands
/// Docker, only for a run whose resolved <c>COMPOSE_FILE</c> is not empty. The template is resolved by the real
/// <see cref="PipelineTemplateResolver"/>, its variables by the real <see cref="PipelineVariableResolver"/> (the project's
/// library and vault are doubles), and its workspace is dispatched by the real <see cref="PipelineSystemTaskFactory"/>, resolver and
/// repository over an in-memory database; no agent and no Docker engine is exercised here.
/// </summary>
public sealed class QaStackRequiresDockerTests : IDisposable
{
    private const string Stage = "Docker for the QA stack";
    private const string ComposeFile = "deploy/compose/remote.compose.yml";
    private const string Library = "demo.share";
    private const int OrganizationId = 3;
    private const int ProjectId = 7;
    private const int RunId = 6035;
    private const int WithoutDockerId = 4;
    private const int WithDockerId = 5;
    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
    private readonly PipelineDispatchServerResolver _resolver;
    private readonly PipelineReadyStageServerSelector _selector;

    public QaStackRequiresDockerTests()
    {
        var reader = new PipelineServerResolver(_db);
        _resolver = new PipelineDispatchServerResolver(reader);
        _selector = new PipelineReadyStageServerSelector(reader, _resolver, NullLogger.Instance);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Null: not set there. The runner without Docker is the first choice of the fair placement (same load, lowest id).
    [Theory]
    [InlineData(null, null, null, WithoutDockerId)]
    [InlineData("", null, null, WithoutDockerId)]
    [InlineData(ComposeFile, null, null, WithDockerId)]
    [InlineData(null, ComposeFile, null, WithDockerId)]
    [InlineData(null, null, ComposeFile, WithDockerId)]
    [InlineData(ComposeFile, "", null, WithoutDockerId)]
    [InlineData(ComposeFile, null, "", WithoutDockerId)]
    public async Task TheWorkspaceOfAQaRun_NeedsDocker_OnlyWhenItsResolvedComposeFileIsSet(
        string? inDefinition, string? onProject, string? atLaunch, int expected)
    {
        await SeedAsync(WithoutDockerId, WithDockerId);

        Assert.Equal(expected, await PlaceWorkspaceAsync("application-qa", inDefinition, onProject, atLaunch));
    }

    // The extended template deploys no stack and has no stage that demands Docker: a Compose file changes nothing for it.
    [Theory]
    [InlineData(null, null, null)]
    [InlineData(ComposeFile, null, null)]
    [InlineData(null, ComposeFile, null)]
    [InlineData(null, null, ComposeFile)]
    public async Task TheWorkspaceOfAnExtendedQaRun_NeverNeedsDocker(string? inDefinition, string? onProject, string? atLaunch)
    {
        await SeedAsync(WithoutDockerId, WithDockerId);

        Assert.Equal(WithoutDockerId, await PlaceWorkspaceAsync("application-qa-extended", inDefinition, onProject, atLaunch));
    }

    // The same rule for the CI: its Docker stages (Docker for the tests, the control MSI's container) are both conditional.
    [Theory]
    [InlineData(null, WithoutDockerId)]
    [InlineData("true", WithDockerId)]
    public async Task TheWorkspaceOfACiRun_NeedsDocker_OnlyWhenItsTestsRequireIt(string? required, int expected)
    {
        await SeedAsync(WithoutDockerId, WithDockerId);

        Assert.Equal(expected, await PlaceWorkspaceAsync(
            "application-ci", null, null, required, launchVariable: "APPLICATION_TESTS_REQUIRE_DOCKER"));
    }

    [Fact]
    public async Task WithoutAComposeFile_AFleetWithoutDocker_StillTakesTheQa()
    {
        await SeedAsync(WithoutDockerId);

        Assert.Equal(WithoutDockerId, await PlaceWorkspaceAsync("application-qa", null, null, null));
    }

    [Fact]
    public async Task WithNoRunnerThatHasDocker_TheRunIsRefusedWithTheReason_BeforeTheStackIsPrepared()
    {
        await SeedAsync(WithoutDockerId);
        var definition = await ResolveTemplateAsync("application-qa", ComposeFile);
        var stages = YamlParsingHelper.FlattenJobs(definition);
        var stage = Assert.Single(stages, candidate => candidate.Name == Stage);

        var resolution = await _selector.ResolveAsync(
            runId: RunId, stage.Name, stage, definition.Variables, OrganizationId,
            stageHasDeploy: false, affinityServerId: WithoutDockerId, projectId: null, Ct);
        var refusal = PipelineRunHelpers.CheckIsolationPolicy(stage.Name, stage, resolution.Server!);

        Assert.True(ShippedTemplateResolution.Met(stage.Condition, definition.Variables));
        Assert.Contains("demands 'docker'", refusal, StringComparison.Ordinal);
        Assert.Contains("runner-4", refusal, StringComparison.Ordinal);
        foreach (var follower in new[] { "V integration suite", "Prepare QA stack" })
            Assert.Contains(Stage, Assert.Single(stages, candidate => candidate.Name == follower).DependsOn);
    }

    [Fact]
    public async Task WithoutAComposeFile_TheDockerStageIsSkipped()
    {
        var definition = await ResolveTemplateAsync("application-qa", string.Empty);

        var stage = Assert.Single(YamlParsingHelper.FlattenJobs(definition), candidate => candidate.Name == Stage);

        Assert.False(ShippedTemplateResolution.Met(stage.Condition, definition.Variables));
    }

    // O-34: the stage pins Linux, so it says why; the definition validator warns otherwise.
    [Fact]
    public async Task TheDockerStage_SaysWhyItIsPinnedToLinux()
    {
        var definition = await ResolveTemplateAsync("application-qa", ComposeFile);

        var stage = Assert.Single(YamlParsingHelper.FlattenJobs(definition), candidate => candidate.Name == Stage);

        Assert.Equal("linux", stage.Os);
        Assert.Empty(RunnerOsPin.Findings([stage]));
    }

    /// <summary>The server System:Prepare is dispatched to, for a run with these values of COMPOSE_FILE (or, at launch, of
    /// <paramref name="launchVariable"/>).</summary>
    private async Task<int?> PlaceWorkspaceAsync(
        string template, string? inDefinition, string? onProject, string? atLaunch, string launchVariable = "COMPOSE_FILE")
    {
        var definition = await ResolveTemplateAsync(template, inDefinition);
        var repo = new PipelineRepository(
            _db, TimeProvider.System, NullLogger<PipelineRepository>.Instance,
            new PipelineTaskLifecycleRepository(_db, TimeProvider.System), new PipelineRunLineageRepository(_db));
        var variables = await ResolveVariablesAsync(repo, definition, onProject, atLaunch, launchVariable);
        var encryption = Substitute.For<IEncryptionService>();
        encryption.EncryptValue(Arg.Any<string>()).Returns(call => call.Arg<string>());
        var factory = new PipelineSystemTaskFactory(
            repo, new PipelineDispatchServerResolver(repo), Substitute.For<IPipelineRunFinalizer>(),
            Substitute.For<IPipelineRunDefinitionParser>(), Substitute.For<IPipelineVariableResolver>(),
            Substitute.For<ISecretMaskingService>(), Substitute.For<IAuditService>(), encryption,
            new ConfigurationBuilder().Build(), TimeProvider.System, NullLogger<PipelineSystemTaskFactory>.Instance);
        var step = new PipelineStepRun
        {
            Id = 1,
            StageName = PipelineRunHelpers.SystemPrepareStage,
            StepName = "Prepare workspace",
            IsSystem = true
        };
        var run = new PipelineRun { Id = RunId, PipelineId = 71, Pipeline = new Pipeline { Id = 71, Name = "demo-qa", ProjectId = ProjectId } };

        Assert.True(await factory.CreateSystemTasksAsync(
            RunId, [step], variables, [], definition, OrganizationId, ProjectId, completedStages: [], Ct,
            run, new KnownRunAffinity(null)));
        return step.ServerId;
    }

    private static async Task<Dictionary<string, string>> ResolveVariablesAsync(
        PipelineRepository repo, PipelineYamlDefinition definition, string? onProject, string? atLaunch, string launchVariable)
    {
        Dictionary<string, string> entries = onProject is null ? [] : new() { ["COMPOSE_FILE"] = onProject };
        var libraries = Substitute.For<IVariableLibraryService>();
        libraries.ResolveLibrariesWithCrossAccessAndNamesAsync(
                Arg.Is<List<string>>(names => names.Contains(Library)), ProjectId, Arg.Any<CancellationToken>())
            .Returns((entries, new HashSet<string> { Library }));
        var vaults = Substitute.For<IVaultService>();
        vaults.ResolveVaultSecretsWithCrossAccessAndNamesAsync(Arg.Any<List<string>>(), ProjectId, Arg.Any<CancellationToken>())
            .Returns(call => (new Dictionary<string, string>(), call.Arg<List<string>>().ToHashSet()));
        var resolver = new PipelineVariableResolver(
            libraries, vaults, repo, new ConfigurationBuilder().Build(), TimeProvider.System);
        Dictionary<string, string>? launch = atLaunch is null ? null : new() { [launchVariable] = atLaunch };
        return (await resolver.ResolveVariablesWithWarningsAsync(definition, ProjectId, launch, Ct)).Resolved;
    }

    private async Task SeedAsync(params int[] ids)
    {
        foreach (var id in ids)
            _db.Servers.Add(new Server
            {
                Id = id,
                Name = $"runner-{id}",
                Hostname = $"runner-{id}",
                OrganizationId = OrganizationId,
                Status = ServerStatus.Online,
                OsType = OsType.Linux,
                PipelineRunnerEnabled = true,
                DockerAvailable = id == WithDockerId,
                Tags = "[]",
                AgentProtocolVersion = AgentProtocol.CurrentVersion,
                AgentCapabilitiesJson = $"[\"{AgentCapabilities.PipelineBuild}\"]"
            });
        await _db.SaveChangesAsync(Ct);
    }

    private static Task<PipelineYamlDefinition> ResolveTemplateAsync(string template, string? composeFile) =>
        ShippedTemplateResolution.ResolveAsync(template, $"generic/{template}.yaml", $"""
            name: demo-qa
            extends: {template}@1
            trigger: manual
            variable_libraries: [{Library}]
            variables:
              APPLICATION_PREFIX: "demo"
              {(composeFile is null ? "OTHER: \"\"" : $"COMPOSE_FILE: \"{composeFile}\"")}
            stages: []
            """, []);
}
