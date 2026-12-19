// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.AgentUpdate;
using Aetheus.Back.Components.Artifacts;
using Aetheus.Back.Components.Git;
using Microsoft.Extensions.Configuration;
using NSubstitute;

namespace Aetheus.Back.Tests.AgentUpdate;

/// <summary>A run records the branch it was asked for, but may pin any commit on it: the store keeps
/// only the releases whose commit git confirms is reachable from that protected branch (ADR-062).</summary>
public sealed class PublishedAgentReleaseStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly IPublishedAgentReleaseRepository _repository = Substitute.For<IPublishedAgentReleaseRepository>();
    private readonly IBranchReachability _reachability = Substitute.For<IBranchReachability>();

    [Fact]
    public async Task AReleaseWhoseCommitIsNotOnItsProtectedBranch_IsNotListed()
    {
        var onDevelop = Artifact(1, "develop", 'a');
        var pinned = Artifact(2, "develop", 'b');
        _repository.GetPublishedAsync(
                Arg.Any<IReadOnlyCollection<string>>(), "AgentRelease-artifacts", Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<int>(), Ct)
            .Returns([pinned, onDevelop]);
        _reachability.IsReachableFromBranchAsync(5, "aetheus", "develop", onDevelop.Commit, Ct).Returns(true);
        _reachability.IsReachableFromBranchAsync(5, "aetheus", "develop", pinned.Commit, Ct).Returns(false);

        var listed = await Store(new ConfigurationBuilder().Build()).ListAsync(Ct);

        Assert.Equal(1, Assert.Single(listed).ArtifactId);
    }

    [Fact]
    public async Task TheProtectedBranches_AreDevelopAndMain_WhateverTheConfigurationSays()
    {
        _repository.GetPublishedAsync(default!, default!, default!, default, Ct)
            .ReturnsForAnyArgs(Array.Empty<PublishedAgentReleaseArtifact>());

        await Store(new ConfigurationBuilder().Build()).ListAsync(Ct);
        await Store(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AgentReleases:ProtectedBranches:0"] = "release"
        }).Build()).ListAsync(Ct);

        await _repository.Received(2).GetPublishedAsync(
            Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<string>(),
            Arg.Is<IReadOnlyCollection<string>>(branches => branches.SequenceEqual(new[] { "develop", "main" })),
            Arg.Any<int>(), Ct);
    }

    [Fact]
    public async Task TheSourcePipelines_AreTheAgentPipelineAndTheAgentFastRelease_ByDefaultAndWhenConfigured_NeverTheBackendFastRelease()
    {
        _repository.GetPublishedAsync(default!, default!, default!, default, Ct)
            .ReturnsForAnyArgs(Array.Empty<PublishedAgentReleaseArtifact>());

        await Store(new ConfigurationBuilder().Build()).ListAsync(Ct);
        await Store(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AgentReleases:SourcePipeline"] = "other-agent",
            ["AgentReleases:FastReleasePipeline"] = "other-fast"
        }).Build()).ListAsync(Ct);

        await _repository.Received(1).GetPublishedAsync(
            Arg.Is<IReadOnlyCollection<string>>(names => names.SequenceEqual(new[] { "aetheus-agent", "aetheus-agent-release-fast" })),
            "AgentRelease-artifacts", Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<int>(), Ct);
        await _repository.Received(1).GetPublishedAsync(
            Arg.Is<IReadOnlyCollection<string>>(names => names.SequenceEqual(new[] { "other-agent", "other-fast" })),
            "AgentRelease-artifacts", Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<int>(), Ct);
    }

    [Fact]
    public async Task AReleaseOnAnUnprotectedBranch_IsNotListedEvenIfReachable()
    {
        var feature = Artifact(3, "feature/x", 'd');
        _repository.GetPublishedAsync(default!, default!, default!, default, Ct)
            .ReturnsForAnyArgs([feature]);
        _reachability.IsReachableFromBranchAsync(5, "aetheus", "feature/x", feature.Commit, Ct).Returns(true);

        var listed = await Store(new ConfigurationBuilder().Build()).ListAsync(Ct);

        Assert.Empty(listed);
    }

    // Review point 6: deploy retention ages out the other artifacts of the same environment, so two
    // colours adopting releases of two series during a series change each keep their own.
    [Fact]
    public async Task TheAdoptedRelease_IsRetainedInTheFleetOfItsOwnSeries()
    {
        var artifacts = Substitute.For<IArtifactService>();
        var store = new PublishedAgentReleaseStore(_repository, _reachability, artifacts, new ConfigurationBuilder().Build());

        await store.RetainAsync(1, new AgentReleaseSeries(1, 7), Ct);
        await store.RetainAsync(2, new AgentReleaseSeries(1, 8), Ct);

        await artifacts.Received(1).PromoteToEnvironmentAsync(1, "agent-fleet-1.7", Ct);
        await artifacts.Received(1).PromoteToEnvironmentAsync(2, "agent-fleet-1.8", Ct);
    }

    private PublishedAgentReleaseStore Store(IConfiguration configuration) =>
        new(_repository, _reachability, Substitute.For<IArtifactService>(), configuration);

    private static PublishedAgentReleaseArtifact Artifact(int id, string branch, char commit) =>
        new(id, new string(commit, 40), DateTime.UnixEpoch, branch, 5, "aetheus", new string('c', 64), 10);
}
