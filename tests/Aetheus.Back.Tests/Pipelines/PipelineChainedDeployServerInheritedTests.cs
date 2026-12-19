// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Aetheus.Shared.Components.Pipelines;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// R-36 (production, Aetheus 1.7.13, run 3711): <c>ats-deploy-prod</c> only <c>extends:</c> the shipped
/// <c>application-deploy-prod</c> template, whose core declares <c>deployServer</c> required without default. Its
/// <c>on_success:</c> launch after <c>ats-candidate</c> was refused "Parameter 'deployServer' is required." although the
/// project has exactly one server. The preparation reads the definition with the R-63 default of <c>deployServer</c> (the
/// project's production server), so the chained launch supplies nothing; the parameter resolution then re-resolved the
/// templates from the run's YAML snapshot, which carries no default, and the launch checked its parameters against that
/// definition. Real template resolver (over templates of the catalog's shape), real R-63 default, real parameter resolver and coordinator;
/// the launcher double applies the launcher's own parameter check (<c>PipelineRunLauncher.ResolveTriggerVariables</c>).
/// </summary>
public sealed class PipelineChainedDeployServerInheritedTests
{
    private const int OrganizationId = 3;
    private const int ProjectId = 33;
    private const int DeployId = 264;
    private const string Server = "build-host-01.example";

    private const string DeployYaml = """
        name: ats-deploy-prod
        extends: 'application-deploy-prod@36'
        trigger: manual
        variables:
          APPLICATION_PREFIX: "ats"
          COMPOSE_FILE: "deploy/compose/remote.compose.yml"
          DEPLOY_STRATEGY: "replace"
        stages: []
        """;

    private readonly IPipelineRepository _repo = Substitute.For<IPipelineRepository>();
    private readonly IPipelineEnvironmentReader _environments = Substitute.For<IPipelineEnvironmentReader>();
    private readonly IPipelineRunPreparationService _preparations = Substitute.For<IPipelineRunPreparationService>();
    private readonly IPipelineSetupServerRepository _servers = Substitute.For<IPipelineSetupServerRepository>();
    private readonly IPipelineChildRunLauncher _launcher = Substitute.For<IPipelineChildRunLauncher>();
    private readonly PipelineTemplateResolver _templates = new(Catalog());
    private readonly PipelineTriggerStepCoordinator _sut;
    private readonly Pipeline _deploy = new() { Id = DeployId, Name = "ats-deploy-prod", ProjectId = ProjectId, CreatedByUsername = "admin" };
    private Dictionary<string, string>? _launchedWith;

    public PipelineChainedDeployServerInheritedTests()
    {
        var authz = Substitute.For<IResourceAuthorizationService>();
        authz.HasPermissionAsync(
                Arg.Any<string>(), Arg.Any<ResourceType>(), Arg.Any<int>(), Arg.Any<Permission>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _repo.FindPipelineAsync(DeployId, Arg.Any<CancellationToken>()).Returns(_deploy);
        _repo.GetPipelineProjectIdAsync(_deploy, Arg.Any<CancellationToken>()).Returns(ProjectId);
        _repo.GetPipelineOrganizationIdAsync(DeployId, Arg.Any<CancellationToken>()).Returns(OrganizationId);
        _repo.FindCandidateTargetServerIdsAsync(
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<OsType>(),
                Arg.Any<int?>(), Arg.Any<bool>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(new List<int>());
        var parameters = new PipelineRunParameterResolver(_repo, _templates, new PipelineDispatchServerResolver(_repo));
        _sut = new PipelineTriggerStepCoordinator(
            _repo, Substitute.For<IPipelineGitService>(), _preparations, parameters,
            Substitute.For<IPipelineCheckpointReuseService>(), authz, Substitute.For<IAuditService>(), _servers,
            new FakeTimeProvider(), NullLogger<PipelineTriggerStepCoordinator>.Instance);
        _servers.ListProjectServerNamesAsync(ProjectId, Arg.Any<CancellationToken>()).Returns([Server]);
        _launcher.TriggerPreparedRunAsync(
                Arg.Any<PipelineRunPreparation>(), Arg.Any<Dictionary<string, string>?>(),
                Arg.Any<Dictionary<string, string>?>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(call =>
            {
                // The launcher's first check (PipelineRunLauncher.ResolveTriggerVariables): the parameters it is given,
                // against the declarations of the preparation it is given.
                var preparation = call.ArgAt<PipelineRunPreparation>(0);
                var supplied = call.ArgAt<Dictionary<string, string>?>(2);
                if (!PipelineParameterResolver.TryResolveProblems(
                        preparation.Definition.Parameters, supplied, out var effective, out var errors))
                    throw PipelineProblem.Refusal(errors);
                _launchedWith = effective;
                return new PipelineRunDto { Id = 3712 };
            });
    }

    /// <summary>What <c>PipelineRunPreparationService.PrepareRunAsync</c> returns for the pipeline: its templates
    /// resolved without parameters, then the R-63 default of <c>deployServer</c>.</summary>
    private async Task PrepareAsync()
    {
        var resolution = await _templates.ResolveAsync(DeployYaml, OrganizationId, parameters: null, TestContext.Current.CancellationToken);
        var definition = await PipelineProductionServerDefault.ApplyAsync(
            _environments, resolution.Definition, ProjectId, TestContext.Current.CancellationToken);
        _preparations.PrepareRunAsync(
                DeployId, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new PipelineRunPreparation
            {
                PipelineId = DeployId,
                Pipeline = _deploy,
                YamlSnapshot = resolution.Yaml,
                Definition = definition,
                EffectiveStages = YamlParsingHelper.FlattenJobs(definition),
                EffectiveProjectId = ProjectId,
                TargetServerIds = []
            });
    }

    private static Dictionary<string, string> Upstream() => new() { ["UPSTREAM_RELEASE"] = "0.1.3" };

    [Fact]
    public async Task InheritedDeployServer_DefaultFromTheProjectsProductionServer_ChainedLaunchIsAccepted()
    {
        _environments.FindRecordedProductionServerAsync(ProjectId, Arg.Any<CancellationToken>()).Returns(Server);
        await PrepareAsync();

        var outcome = await _sut.TriggerChainedRunAsync(DeployId, Upstream(), _launcher, TestContext.Current.CancellationToken);

        Assert.Equal(3712, outcome.Run?.Id);
        Assert.Equal(Server, _launchedWith!["deployServer"]);
        Assert.Equal("0.1.3", _launchedWith["candidateVersion"]);
    }

    [Fact]
    public async Task InheritedDeployServer_NoDefault_ProjectWithOneServer_UsesThatServer()
    {
        await PrepareAsync();

        var outcome = await _sut.TriggerChainedRunAsync(DeployId, Upstream(), _launcher, TestContext.Current.CancellationToken);

        Assert.Equal(3712, outcome.Run?.Id);
        Assert.Equal(Server, _launchedWith!["deployServer"]);
    }

    [Fact]
    public async Task InheritedDeployServer_NoDefault_ProjectWithTwoServers_IsRefusedByName()
    {
        _servers.ListProjectServerNamesAsync(ProjectId, Arg.Any<CancellationToken>()).Returns([Server, "vps-other"]);
        await PrepareAsync();

        var outcome = await _sut.TriggerChainedRunAsync(DeployId, Upstream(), _launcher, TestContext.Current.CancellationToken);

        Assert.Null(outcome.Run);
        Assert.Equal("ChainedDeployServerMissing", outcome.Problem?.Code);
        await _launcher.DidNotReceiveWithAnyArgs().TriggerPreparedRunAsync(
            default!, default, default, TestContext.Current.CancellationToken, default);
    }

    /// <summary>The shape of the shipped catalog, written here rather than read from it: a deployment template (at the
    /// version production pins, 36) that extends a core declaring <c>candidateVersion</c> and <c>deployServer</c>
    /// required without default.</summary>
    private static IPipelineTemplateRepository Catalog()
    {
        const string core = """
            name: application-deploy-prod-core
            trigger: manual
            parameters:
              - name: candidateVersion
                type: string
                required: true
              - name: deployServer
                type: string
                required: true
            stages:
              - name: Deploy
                agent: "${{ parameters.deployServer }}"
                os: linux
                steps:
                  - name: Deploy the candidate
                    shell: echo "${{ parameters.candidateVersion }}"
            """;
        const string deploy = """
            name: application-deploy-prod-template
            extends: application-deploy-prod-core@1
            trigger: manual
            stages: []
            """;
        var repository = Substitute.For<IPipelineTemplateRepository>();
        repository.FindTemplateByNameAsync("application-deploy-prod-core", OrganizationId, Arg.Any<CancellationToken>())
            .Returns(Template(41, "application-deploy-prod-core", 1, core));
        repository.FindTemplateByNameAsync("application-deploy-prod", OrganizationId, Arg.Any<CancellationToken>())
            .Returns(Template(42, "application-deploy-prod", 36, deploy));
        return repository;

        static PipelineTemplate Template(int id, string name, int version, string yaml) => new()
        {
            Id = id,
            Name = name,
            OrganizationId = OrganizationId,
            LatestVersion = version,
            Versions = [new PipelineTemplateVersion { Version = version, YamlContent = yaml }]
        };
    }
}
