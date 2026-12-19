// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Shared;
using Aetheus.Back.Components.VariableLibraries;
using Aetheus.Shared.Components.Pipelines;
using Aetheus.Shared.Components.VariableLibraries;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>Recette R-24 (OETest in production, pipelines 245-251): a deployment and a fast release the wizard wrote before
/// 793d1175a declare <c>deployServer</c> in their YAML with the server name as default, and the library <c>&lt;slug&gt;.prod</c>
/// has no <c>DEPLOY_SERVER</c>. The wizard run again takes the choice out of the YAML and records the server in the library,
/// through the pipeline editor's save and the library service; nothing is ever deleted.</summary>
public sealed class PipelineSetupReconcileDeployServerTests
{
    private const int ProjectId = 7;
    private const int LibraryId = 31;
    private const string Server = "build-host-01.example";

    private const string OldDeployProd =
        "name: oetest-deploy-prod\n" +
        "extends: application-deploy-prod@3\n" +
        "source_branch: \"develop\"\n" +
        "parameters:\n" +
        "  - name: deployServer\n" +
        "    display_name: Production server\n" +
        "    display_name_fr: Serveur de production\n" +
        "    description: Name of the project's server the deployment runs on.\n" +
        "    description_fr: Nom du serveur du projet sur lequel le déploiement s'exécute.\n" +
        "    type: choice\n" +
        "    required: true\n" +
        "    allowed_values:\n" +
        "      - \"" + Server + "\"\n" +
        "      - \"vps-other\"\n" +
        "    default: \"" + Server + "\"\n" +
        "variables:\n" +
        "  APPLICATION_COMPOSE_FILE: \"docker-compose.yml\"\n";

    private static readonly string OldReleaseFast = OldDeployProd
        .Replace("oetest-deploy-prod", "oetest-release-fast", StringComparison.Ordinal)
        .Replace("application-deploy-prod@3", "application-release-fast@2", StringComparison.Ordinal);

    private const string CurrentDeployProd =
        "name: oetest-deploy-prod\nextends: application-deploy-prod@4\nsource_branch: \"develop\"\nvariables:\n  APPLICATION_COMPOSE_FILE: \"docker-compose.yml\"\n";

    private readonly IPipelineService _service = Substitute.For<IPipelineService>();
    private readonly IPipelineRepository _repository = Substitute.For<IPipelineRepository>();
    private readonly IVariableLibraryService _libraries = Substitute.For<IVariableLibraryService>();
    private readonly List<VariableEntryDto> _entries = [];
    private readonly Dictionary<int, string> _written = [];
    private readonly PipelineSetupReconcileService _sut;
    private readonly string _libraryName;

    public PipelineSetupReconcileDeployServerTests()
    {
        _libraryName = ProjectResourceNames.Slug("OETest", ProjectId) + ".prod";
        _repository.GetProjectNameAsync(ProjectId, Arg.Any<CancellationToken>()).Returns("OETest");
        _libraries.GetLibrariesAsync(Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<PaginationRequest?>(), Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns(_ => new PaginatedResult<VariableLibraryDto>
            {
                Items = [new VariableLibraryDto { Id = LibraryId, Name = _libraryName, ProjectId = ProjectId }]
            });
        // The library as it is at each call, so the second pipeline of a pass finds what the first one recorded.
        _libraries.ExportEntriesAsync(LibraryId, Arg.Any<CancellationToken>()).Returns(_ => _entries.ToList());
        _libraries.ImportEntriesAsync(LibraryId, Arg.Any<List<CreateVariableEntryRequest>>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            foreach (var entry in call.ArgAt<List<CreateVariableEntryRequest>>(1))
                _entries.Add(new VariableEntryDto { Id = 100 + _entries.Count, Key = entry.Key, Value = entry.Value });
            return call.ArgAt<List<CreateVariableEntryRequest>>(1).Count;
        });
        _libraries.UpdateEntryAsync(LibraryId, Arg.Any<int>(), Arg.Any<UpdateVariableEntryRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var index = _entries.FindIndex(entry => entry.Id == call.ArgAt<int>(1));
            _entries[index] = _entries[index] with { Value = call.ArgAt<UpdateVariableEntryRequest>(2).Value };
            return _entries[index];
        });
        _service.ValidateYamlStrictAsync(
                Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(new YamlValidationResultDto { IsValid = true });
        _service.UpdatePipelineAsync(Arg.Any<int>(), Arg.Any<UpdatePipelineRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            _written[call.ArgAt<int>(0)] = call.ArgAt<UpdatePipelineRequest>(1).YamlDefinition;
            return new PipelineDto { Id = call.ArgAt<int>(0), Name = call.ArgAt<UpdatePipelineRequest>(1).Name };
        });
        _sut = new PipelineSetupReconcileService(
            _service, _repository, _libraries, Substitute.For<IAuditService>(), NullLogger<PipelineSetupReconcileService>.Instance);
    }

    private void Holds(params (int Id, string Name, string Yaml)[] pipelines)
    {
        _repository.GetPipelineDefinitionsForProjectAsync(ProjectId, Arg.Any<CancellationToken>()).Returns([.. pipelines]);
        foreach (var (id, name, yaml) in pipelines)
            _service.GetPipelineAsync(id, Arg.Any<CancellationToken>())
                .Returns(new PipelineDto { Id = id, Name = name, YamlDefinition = yaml, ProjectId = ProjectId, SourceBranch = "develop" });
    }

    private static PipelineSetupReconcileTarget Target(string name, string template, string? picked = null) => new()
    {
        PipelineName = name,
        TemplateName = template,
        MoveDeployServerToLibrary = true,
        DeployServer = picked
    };

    private static PipelineSetupReconcileRequest Request(params PipelineSetupReconcileTarget[] targets) =>
        new() { ProjectId = ProjectId, Targets = [.. targets] };

    private async Task<IReadOnlyList<PipelineSetupReconcileItemDto>> RunAsync(PipelineSetupReconcileRequest request)
    {
        var items = new List<PipelineSetupReconcileItemDto>();
        foreach (var plan in await _sut.PlanAsync(request, TestContext.Current.CancellationToken))
            items.Add(await _sut.ApplyAsync(plan, TestContext.Current.CancellationToken));
        return items;
    }

    /// <summary>No delete of any kind was asked of the pipelines or the libraries.</summary>
    private void NothingDeleted()
    {
        static bool IsDelete(NSubstitute.Core.ICall call) => call.GetMethodInfo().Name.StartsWith("Delete", StringComparison.Ordinal);
        Assert.DoesNotContain(_service.ReceivedCalls(), IsDelete);
        Assert.DoesNotContain(_libraries.ReceivedCalls(), IsDelete);
        Assert.DoesNotContain(_repository.ReceivedCalls(), IsDelete);
    }

    [Fact]
    public async Task AnOldDeploymentAndFastRelease_AreUpdated_TheYamlNamesNoServer_AndTheLibraryRecordsIt()
    {
        Holds((245, "oetest-deploy-prod", OldDeployProd), (246, "oetest-release-fast", OldReleaseFast));

        var plans = await _sut.PlanAsync(Request(
            Target("oetest-deploy-prod", "application-deploy-prod"), Target("oetest-release-fast", "application-release-fast")),
            TestContext.Current.CancellationToken);

        Assert.All(plans, plan =>
        {
            Assert.Equal(PipelineSetupReconcileOutcome.Updated, plan.Item.Outcome);
            Assert.Contains(plan.Item.Changes, change => change.Kind == PipelineSetupReconcileChangeKind.RemoveServerChoice && change.Value == Server);
            Assert.Contains(plan.Item.Changes, change => change.Kind == PipelineSetupReconcileChangeKind.RecordServer
                && change.Name == _libraryName && change.Value == Server);
        });

        foreach (var plan in plans)
            Assert.Equal(PipelineSetupReconcileOutcome.Updated, (await _sut.ApplyAsync(plan, TestContext.Current.CancellationToken)).Outcome);

        Assert.Equal(new[] { 245, 246 }, _written.Keys.Order().ToArray());
        Assert.All(_written.Values, yaml =>
        {
            Assert.DoesNotContain(Server, yaml, StringComparison.Ordinal);
            Assert.DoesNotContain("vps-other", yaml, StringComparison.Ordinal);
            Assert.DoesNotContain("deployServer", yaml, StringComparison.Ordinal);
            Assert.DoesNotContain("allowed_values", yaml, StringComparison.Ordinal);
            Assert.DoesNotContain("parameters:", yaml, StringComparison.Ordinal);
            Assert.Contains("APPLICATION_COMPOSE_FILE: \"docker-compose.yml\"", yaml, StringComparison.Ordinal);
            Assert.Contains("source_branch: \"develop\"", yaml, StringComparison.Ordinal);
        });
        var recorded = Assert.Single(_entries);
        Assert.Equal((PipelineProductionServerDefault.LibraryEntryKey, Server), (recorded.Key, recorded.Value));
        await _libraries.Received(1).ImportEntriesAsync(LibraryId, Arg.Any<List<CreateVariableEntryRequest>>(), Arg.Any<CancellationToken>());
        NothingDeleted();
    }

    [Fact]
    public async Task ADefinitionAlreadyInTheCurrentForm_IsReportedUnchanged_AndNothingIsWritten()
    {
        Holds((245, "oetest-deploy-prod", CurrentDeployProd));

        var item = Assert.Single(await RunAsync(Request(Target("oetest-deploy-prod", "application-deploy-prod"))));

        Assert.Equal(PipelineSetupReconcileOutcome.Unchanged, item.Outcome);
        Assert.Empty(_written);
        Assert.Empty(_entries);
        NothingDeleted();
    }

    [Fact]
    public async Task AServerChoiceEditedByHand_IsSkippedWithItsReason_AndNothingIsWritten()
    {
        var edited = OldDeployProd.Replace("    required: true\n", "    required: true\n    pattern: \"^vps\"\n", StringComparison.Ordinal);
        Holds((245, "oetest-deploy-prod", edited));

        var item = Assert.Single(await RunAsync(Request(Target("oetest-deploy-prod", "application-deploy-prod"))));

        Assert.Equal(PipelineSetupReconcileOutcome.Skipped, item.Outcome);
        Assert.Equal(PipelineSetupReconcileSkipReason.UnsupportedLayout, item.SkipReason);
        Assert.Contains("edited by hand", item.Detail, StringComparison.Ordinal);
        Assert.Empty(_written);
        Assert.Empty(_entries);
        NothingDeleted();
    }

    [Fact]
    public async Task ADefinitionExtendingAnotherTemplate_IsSkipped_AndNothingIsWritten()
    {
        Holds((245, "oetest-deploy-prod", OldDeployProd.Replace("application-deploy-prod@3", "custom-deploy@1", StringComparison.Ordinal)));

        var item = Assert.Single(await RunAsync(Request(Target("oetest-deploy-prod", "application-deploy-prod"))));

        Assert.Equal(PipelineSetupReconcileSkipReason.OtherTemplate, item.SkipReason);
        Assert.Empty(_written);
        Assert.Empty(_entries);
    }

    [Fact]
    public async Task AnotherServerTheLibraryAlreadyNames_IsKept_WhenNoneIsPickedInTheWizard()
    {
        _entries.Add(new VariableEntryDto { Id = 9, Key = PipelineProductionServerDefault.LibraryEntryKey, Value = "vps-other" });
        Holds((245, "oetest-deploy-prod", OldDeployProd));

        var item = Assert.Single(await RunAsync(Request(Target("oetest-deploy-prod", "application-deploy-prod"))));

        Assert.Equal(PipelineSetupReconcileOutcome.Updated, item.Outcome);
        Assert.Contains(item.Changes, change => change.Kind == PipelineSetupReconcileChangeKind.KeepRecordedServer && change.Value == "vps-other");
        Assert.Equal("vps-other", Assert.Single(_entries).Value);
        await _libraries.DidNotReceiveWithAnyArgs().UpdateEntryAsync(default, default, default!, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("deployServer", _written[245], StringComparison.Ordinal);
        NothingDeleted();
    }

    [Fact]
    public async Task TheServerPickedInTheWizard_ReplacesTheOneTheLibraryNames()
    {
        _entries.Add(new VariableEntryDto { Id = 9, Key = PipelineProductionServerDefault.LibraryEntryKey, Value = Server });
        Holds((245, "oetest-deploy-prod", OldDeployProd));

        var item = Assert.Single(await RunAsync(Request(Target("oetest-deploy-prod", "application-deploy-prod", picked: "vps-other"))));

        Assert.Contains(item.Changes, change => change.Kind == PipelineSetupReconcileChangeKind.RecordServer && change.Value == "vps-other");
        Assert.Equal("vps-other", Assert.Single(_entries).Value);
        NothingDeleted();
    }

    [Fact]
    public async Task WithoutTheProductionLibrary_TheDefinitionIsKept_SoItsServerIsNotLost()
    {
        _libraries.GetLibrariesAsync(Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<PaginationRequest?>(), Arg.Any<List<int>?>(), Arg.Any<CancellationToken>())
            .Returns(new PaginatedResult<VariableLibraryDto> { Items = [] });
        Holds((245, "oetest-deploy-prod", OldDeployProd));

        var item = Assert.Single(await RunAsync(Request(Target("oetest-deploy-prod", "application-deploy-prod"))));

        Assert.Equal(PipelineSetupReconcileSkipReason.NoProductionLibrary, item.SkipReason);
        Assert.Equal(_libraryName, item.Detail);
        Assert.Empty(_written);
    }

    [Fact]
    public void AnotherParameterOfTheDefinition_IsKept_OnlyTheServerChoiceLeaves()
    {
        var yaml = OldDeployProd.Replace("parameters:\n", "parameters:\n  - name: tag\n    type: string\n    # the image tag\n", StringComparison.Ordinal);

        var edit = PipelineSetupReconcileYamlEditor.Apply(yaml, Target("oetest-deploy-prod", "application-deploy-prod"));

        Assert.True(edit.Succeeded, edit.Error);
        Assert.Contains("parameters:\n  - name: tag\n    type: string\n    # the image tag\nvariables:", edit.Yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("deployServer", edit.Yaml, StringComparison.Ordinal);
    }
}
