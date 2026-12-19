// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Pipelines;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>The merge reaches the pipelines of the project it was asked for and no other: with a real repository over a real
/// context holding two projects that each have a pipeline of the same name, the other project's pipeline is never read nor written.</summary>
public sealed class PipelineSetupReconcileProjectScopeTests : IDisposable
{
    private const string Candidate = "name: oe-candidate\nextends: application-candidate@5\nvariables:\n  APPLICATION_QA_ENABLED: \"false\"\nstages: []\n";

    private readonly AppDbContext _db = new(
        new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private readonly IPipelineService _service = Substitute.For<IPipelineService>();
    private readonly PipelineSetupReconcileService _sut;

    public PipelineSetupReconcileProjectScopeTests()
    {
        var repository = new PipelineRepository(
            _db, TimeProvider.System, NullLogger<PipelineRepository>.Instance,
            new PipelineTaskLifecycleRepository(_db, TimeProvider.System), new PipelineRunLineageRepository(_db));
        _service.GetPipelineAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var row = await _db.Pipelines.AsNoTracking().SingleAsync(pipeline => pipeline.Id == call.ArgAt<int>(0), call.ArgAt<CancellationToken>(1));
            return (PipelineDto?)new PipelineDto { Id = row.Id, Name = row.Name, YamlDefinition = row.YamlDefinition, ProjectId = row.ProjectId };
        });
        _service.ValidateYamlStrictAsync(
                Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(new YamlValidationResultDto { IsValid = true });
        _service.UpdatePipelineAsync(Arg.Any<int>(), Arg.Any<UpdatePipelineRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => new PipelineDto { Id = call.ArgAt<int>(0), Name = "x" });
        _sut = new PipelineSetupReconcileService(
            _service, repository, Substitute.For<Aetheus.Back.Components.VariableLibraries.IVariableLibraryService>(), Substitute.For<IAuditService>(), NullLogger<PipelineSetupReconcileService>.Instance);
    }

    public void Dispose() => _db.Dispose();

    private static PipelineSetupReconcileRequest Request(int projectId) => new()
    {
        ProjectId = projectId,
        Targets =
        [
            new()
            {
                PipelineName = "oe-candidate",
                TemplateName = "application-candidate",
                EnabledFlags = ["APPLICATION_QA_ENABLED"]
            }
        ]
    };

    private async Task SeedAsync()
    {
        _db.Projects.AddRange(new Project { Id = 1, Name = "one" }, new Project { Id = 2, Name = "two" }, new Project { Id = 3, Name = "three" });
        _db.Pipelines.AddRange(
            new Pipeline { Id = 10, Name = "oe-candidate", ProjectId = 1, YamlDefinition = Candidate },
            new Pipeline { Id = 20, Name = "oe-candidate", ProjectId = 2, YamlDefinition = Candidate });
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ThePipelineOfAnotherProjectWithTheSameName_IsNeverReachedNorWritten()
    {
        await SeedAsync();
        var ct = TestContext.Current.CancellationToken;

        var plan = Assert.Single(await _sut.PlanAsync(Request(1), ct));
        var item = await _sut.ApplyAsync(plan, ct);

        Assert.Equal(PipelineSetupReconcileOutcome.Updated, item.Outcome);
        Assert.Equal(10, plan.Pipeline?.Id);
        await _service.DidNotReceive().GetPipelineAsync(20, Arg.Any<CancellationToken>());
        await _service.Received(1).UpdatePipelineAsync(10, Arg.Any<UpdatePipelineRequest>(), Arg.Any<CancellationToken>());
        await _service.DidNotReceive().UpdatePipelineAsync(20, Arg.Any<UpdatePipelineRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AProjectWithoutThePipeline_IsAnsweredNotFound_WhateverOtherProjectsHold()
    {
        await SeedAsync();

        var plan = Assert.Single(await _sut.PlanAsync(Request(3), TestContext.Current.CancellationToken));

        Assert.Equal(PipelineSetupReconcileSkipReason.NotFound, plan.Item.SkipReason);
        Assert.Null(plan.Pipeline);
        await _service.DidNotReceiveWithAnyArgs().GetPipelineAsync(default, TestContext.Current.CancellationToken);
        await _service.DidNotReceiveWithAnyArgs().UpdatePipelineAsync(default, default!, TestContext.Current.CancellationToken);
    }
}
