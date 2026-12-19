// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Environments;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Environments;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Environment = Aetheus.Back.Data.Entities.Environment;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>User decision 2026-12-11 (option a): the projects the setup wizard created (Astranya, Ikeiros, Ats, Themis,
/// Portfolio) had no environment, so their overview's "Create an environment" step stayed to do forever and their deployment
/// did not go through an environment. The wizard now gives the project a <c>prod</c> environment with its production server,
/// and keeps the production environment a project already has.</summary>
public sealed class PipelineSetupEnvironmentServiceTests
{
    private const int ProjectId = 41;
    private const int ServerId = 5;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly IPipelineEnvironmentReader _environments = Substitute.For<IPipelineEnvironmentReader>();
    private readonly IEnvironmentService _environmentService = Substitute.For<IEnvironmentService>();
    private readonly PipelineSetupEnvironmentService _sut;
    private CreateEnvironmentRequest? _created;

    public PipelineSetupEnvironmentServiceTests()
    {
        _sut = new PipelineSetupEnvironmentService(
            _environments, _environmentService, Substitute.For<IPipelineSetupServerRepository>(), NullLogger<PipelineSetupEnvironmentService>.Instance);
        _environmentService.CreateEnvironmentAsync(Arg.Do<CreateEnvironmentRequest>(request => _created = request), Arg.Any<CancellationToken>())
            .Returns(call => new EnvironmentDto
            {
                Id = 90,
                Name = call.Arg<CreateEnvironmentRequest>().Name,
                ProjectId = call.Arg<CreateEnvironmentRequest>().ProjectId
            });
    }

    private void Holds(string name, int? projectId, params int[] serverIds) =>
        _environments.FindEnvironmentByNameAsync(name, ProjectId, Arg.Any<CancellationToken>()).Returns(new Environment
        {
            Id = 12,
            Name = name,
            ProjectId = projectId,
            Servers = [.. serverIds.Select(id => new EnvironmentServer { ServerId = id })]
        });

    [Fact]
    public async Task AProjectWithoutEnvironment_GetsAProdProductionEnvironment_WithTheProductionServer_AndNoApprovalOfItsOwn()
    {
        var result = await _sut.EnsureAsync(ProjectId, ServerId, Ct);

        Assert.Equal(PipelineSetupEnvironmentOutcome.Created, result.Outcome);
        Assert.Equal("prod", result.Name);
        Assert.True(result.Bound);
        Assert.NotNull(_created);
        Assert.Equal("prod", _created.Name);
        Assert.Equal(ProjectId, _created.ProjectId);
        Assert.Equal(EnvironmentType.Production, _created.Type);
        Assert.Equal([ServerId], _created.ServerIds);
        // The deployment's approval is the wizard's own option: an environment approval too would ask twice.
        Assert.False(_created.RequireApproval);
    }

    [Fact]
    public async Task AProjectWhoseProdHoldsTheServer_KeepsIt_AndTheDeploymentIsBoundToIt()
    {
        Holds("prod", ProjectId, ServerId);

        var result = await _sut.EnsureAsync(ProjectId, ServerId, Ct);

        Assert.Equal(PipelineSetupEnvironmentOutcome.Reused, result.Outcome);
        Assert.Equal("prod", result.Name);
        Assert.True(result.Bound);
        await _environmentService.DidNotReceiveWithAnyArgs().CreateEnvironmentAsync(default!, Ct);
        await _environmentService.DidNotReceiveWithAnyArgs().UpdateEnvironmentAsync(default, default!, Ct);
    }

    [Fact]
    public async Task AProjectWhoseProductionEnvironmentIsNamedProduction_KeepsThatOne()
    {
        Holds("production", ProjectId, ServerId);

        var result = await _sut.EnsureAsync(ProjectId, ServerId, Ct);

        Assert.Equal(PipelineSetupEnvironmentOutcome.Reused, result.Outcome);
        Assert.Equal("production", result.Name);
        await _environmentService.DidNotReceiveWithAnyArgs().CreateEnvironmentAsync(default!, Ct);
    }

    [Fact]
    public async Task AProdWithoutTheProductionServer_IsKeptAsItIs_AndTheDeploymentIsNotBound()
    {
        Holds("prod", ProjectId, 8);

        var result = await _sut.EnsureAsync(ProjectId, ServerId, Ct);

        // Bound, its stages would run on server 8 instead of the server the user chose.
        Assert.Equal(PipelineSetupEnvironmentOutcome.NotBound, result.Outcome);
        Assert.False(result.Bound);
        await _environmentService.DidNotReceiveWithAnyArgs().CreateEnvironmentAsync(default!, Ct);
        await _environmentService.DidNotReceiveWithAnyArgs().UpdateEnvironmentAsync(default, default!, Ct);
    }

    [Fact]
    public async Task ASharedProdOfNoProject_IsNotTheProjectsOwn_SoTheProjectGetsItsOwn()
    {
        Holds("prod", null, ServerId);

        var result = await _sut.EnsureAsync(ProjectId, ServerId, Ct);

        Assert.Equal(PipelineSetupEnvironmentOutcome.Created, result.Outcome);
        Assert.Equal(ProjectId, _created?.ProjectId);
    }
}
