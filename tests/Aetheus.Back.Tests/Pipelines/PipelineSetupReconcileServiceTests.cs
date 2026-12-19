// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.VariableLibraries;
using Aetheus.Back.Exceptions;
using Aetheus.Shared.Components.Pipelines;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>The wizard run again (production, 2026-11-21): the candidate of the project is merged and saved through the pipeline
/// update the editor uses; a pipeline that extends another template, or one that is not found, is never touched.</summary>
public sealed class PipelineSetupReconcileServiceTests
{
    private const string Candidate = "name: oe-candidate\nextends: application-candidate@5\nvariables:\n  APPLICATION_QA_ENABLED: \"false\"\nstages: []\n";
    private const string Foreign = "name: oe-nightly\nextends: some-other-template@2\nvariables:\n  APPLICATION_QA_ENABLED: \"false\"\nstages: []\n";

    private readonly IPipelineService _service = Substitute.For<IPipelineService>();
    private readonly IPipelineRepository _repository = Substitute.For<IPipelineRepository>();
    private readonly IAuditService _audit = Substitute.For<IAuditService>();
    private readonly PipelineSetupReconcileService _sut;

    public PipelineSetupReconcileServiceTests()
    {
        _repository.GetPipelineDefinitionsForProjectAsync(7, Arg.Any<CancellationToken>())
            .Returns([(1, "oe-candidate", Candidate), (2, "oe-nightly", Foreign)]);
        _service.GetPipelineAsync(1, Arg.Any<CancellationToken>()).Returns(Pipeline(1, "oe-candidate", Candidate));
        _service.GetPipelineAsync(2, Arg.Any<CancellationToken>()).Returns(Pipeline(2, "oe-nightly", Foreign));
        _service.ValidateYamlStrictAsync(
                Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(new YamlValidationResultDto { IsValid = true });
        _service.UpdatePipelineAsync(Arg.Any<int>(), Arg.Any<UpdatePipelineRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Pipeline(call.ArgAt<int>(0), "x", "y"));
        _sut = new PipelineSetupReconcileService(_service, _repository, Substitute.For<IVariableLibraryService>(), _audit, NullLogger<PipelineSetupReconcileService>.Instance);
    }

    private static PipelineDto Pipeline(int id, string name, string yaml) => new()
    {
        Id = id,
        Name = name,
        Description = "d",
        YamlDefinition = yaml,
        ProjectId = 7,
        SourceRepositoryId = 4,
        SourceBranch = "develop"
    };

    private static PipelineSetupReconcileTarget Target(string name, string template) => new()
    {
        PipelineName = name,
        TemplateName = template,
        EnabledFlags = ["APPLICATION_QA_ENABLED"],
        Variables = [new() { Name = "APPLICATION_QA_PIPELINE", Value = "oe-qa" }],
        DeployAfterSuccess = name == "oe-candidate" ? "oe-deploy-prod" : null
    };

    private static PipelineSetupReconcileRequest Request(params PipelineSetupReconcileTarget[] targets) =>
        new() { ProjectId = 7, Targets = [.. targets] };

    [Fact]
    public async Task TheCandidate_IsUpdated_ThroughTheEditorsSavePath_WithTheProjectsOwnFieldsKept()
    {
        var plans = await _sut.PlanAsync(Request(Target("oe-candidate", "application-candidate")), TestContext.Current.CancellationToken);
        var item = await _sut.ApplyAsync(Assert.Single(plans), TestContext.Current.CancellationToken);

        Assert.Equal(PipelineSetupReconcileOutcome.Updated, item.Outcome);
        await _service.Received(1).ValidateYamlStrictAsync(
            Arg.Is<string>(yaml => yaml.Contains("APPLICATION_QA_ENABLED: \"true\"", StringComparison.Ordinal)),
            7, null, null, null, Arg.Any<CancellationToken>());
        await _service.Received(1).UpdatePipelineAsync(1, Arg.Is<UpdatePipelineRequest>(request =>
            request.Name == "oe-candidate" && request.ProjectId == 7 && request.SourceRepositoryId == 4 && request.SourceBranch == "develop"
            && request.YamlDefinition.Contains("on_success:", StringComparison.Ordinal)
            && request.YamlDefinition.Contains("APPLICATION_QA_PIPELINE: \"oe-qa\"", StringComparison.Ordinal)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task APipelineWithTheSameSuffixThatExtendsAnotherTemplate_IsNeverTouched()
    {
        var plans = await _sut.PlanAsync(Request(Target("oe-nightly", "application-nightly")), TestContext.Current.CancellationToken);
        var item = await _sut.ApplyAsync(Assert.Single(plans), TestContext.Current.CancellationToken);

        Assert.Equal(PipelineSetupReconcileOutcome.Skipped, item.Outcome);
        Assert.Equal(PipelineSetupReconcileSkipReason.OtherTemplate, item.SkipReason);
        await _service.DidNotReceiveWithAnyArgs().UpdatePipelineAsync(default, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task APipelineTheProjectLacks_IsSkippedAsNotFound()
    {
        var plans = await _sut.PlanAsync(Request(Target("oe-missing", "application-candidate")), TestContext.Current.CancellationToken);

        Assert.Equal(PipelineSetupReconcileSkipReason.NotFound, Assert.Single(plans).Item.SkipReason);
    }

    [Fact]
    public async Task ARefusedSave_LeavesThePipelineAsItWas_AndSaysWhy()
    {
        _service.ValidateYamlStrictAsync(
                Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(new YamlValidationResultDto { IsValid = false, Errors = ["the stage is wrong"] });
        var plan = Assert.Single(await _sut.PlanAsync(Request(Target("oe-candidate", "application-candidate")), TestContext.Current.CancellationToken));

        var item = await _sut.ApplyAsync(plan, TestContext.Current.CancellationToken);

        Assert.Equal(PipelineSetupReconcileSkipReason.Refused, item.SkipReason);
        Assert.Equal("the stage is wrong", item.Detail);
        await _service.DidNotReceiveWithAnyArgs().UpdatePipelineAsync(default, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AConflictOfTheRepository_IsAnsweredAsRefused_NotThrown()
    {
        _service.UpdatePipelineAsync(1, Arg.Any<UpdatePipelineRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<PipelineDto?>>(_ => throw new ConflictException("The repository changed."));
        var plan = Assert.Single(await _sut.PlanAsync(Request(Target("oe-candidate", "application-candidate")), TestContext.Current.CancellationToken));

        var item = await _sut.ApplyAsync(plan, TestContext.Current.CancellationToken);

        Assert.Equal(PipelineSetupReconcileSkipReason.Refused, item.SkipReason);
        Assert.Equal("The repository changed.", item.Detail);
    }

    [Fact]
    public async Task TheSamePipelineTwiceInTheTargets_IsRefused_AndNothingIsPlanned()
    {
        var request = Request(Target("oe-candidate", "application-candidate"), Target("oe-candidate", "application-candidate"));

        await Assert.ThrowsAsync<BadRequestException>(() => _sut.PlanAsync(request, TestContext.Current.CancellationToken));

        await _service.DidNotReceiveWithAnyArgs().UpdatePipelineAsync(default, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task EveryAnswerAboutAPipelineThatExists_CarriesIt_SoTheCallerAuthorizesItFirst()
    {
        var plans = await _sut.PlanAsync(
            Request(Target("oe-candidate", "application-candidate"), Target("oe-nightly", "application-nightly"), Target("oe-missing", "application-candidate")),
            TestContext.Current.CancellationToken);

        Assert.Equal(new int?[] { 1, 2, null }, plans.Select(plan => plan.Pipeline?.Id as int?).ToArray());
        Assert.Null(plans[1].Yaml);
    }

    [Fact]
    public async Task APlanWritesNothing()
    {
        await _sut.PlanAsync(Request(Target("oe-candidate", "application-candidate")), TestContext.Current.CancellationToken);

        await _service.DidNotReceiveWithAnyArgs().UpdatePipelineAsync(default, default!, TestContext.Current.CancellationToken);
    }
}
