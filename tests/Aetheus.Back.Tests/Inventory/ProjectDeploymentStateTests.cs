// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Inventory;
using Aetheus.Shared.Components.Pipelines;
using Aetheus.Shared.Components.VulnerabilityWatch;

namespace Aetheus.Back.Tests.Inventory;

/// <summary>User decision 2026-12-13: the commit read apart for a deployed, an exposed and a not deployed project.</summary>
public sealed class ProjectDeploymentStateTests
{
    private const string Deployed = "aaaaaaa";
    private const string Published = "bbbbbbb";
    private const string Candidate = "ccccccc";

    private static ProjectInventoryTarget Target(string? deployed, string? published, string? candidate) =>
        new(1, 1, null, [], deployed, published, candidate);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADeployedProject_ReadsItsDeployedRelease_WhateverItsServersAndCandidateSay(bool serverListsImages)
    {
        Assert.Equal(
            new ShippedRevision(ProjectInventoryOrigin.ReleaseCommit, Deployed),
            ProjectDeploymentState.Choose(Target(Deployed, Published, Candidate), serverListsImages));
    }

    [Fact]
    public void AProjectItsServerRuns_KeepsItsLastPublishedRelease()
    {
        Assert.Equal(
            new ShippedRevision(ProjectInventoryOrigin.ReleaseCommit, Published),
            ProjectDeploymentState.Choose(Target(null, Published, Candidate), serverListsImages: true));
        Assert.Null(ProjectDeploymentState.Choose(Target(null, null, Candidate), serverListsImages: true));
    }

    [Fact]
    public void AProjectThatRunsNowhere_ReadsItsLatestCandidate_NeverItsRelease()
    {
        Assert.Equal(
            new ShippedRevision(ProjectInventoryOrigin.Candidate, Candidate),
            ProjectDeploymentState.Choose(Target(null, Published, Candidate), serverListsImages: false));
        Assert.Null(ProjectDeploymentState.Choose(Target(null, Published, null), serverListsImages: false));
        Assert.Null(ProjectDeploymentState.Choose(Target("", Published, ""), serverListsImages: false));
    }

    [Fact]
    public void TheCandidatePipeline_IsTheTemplateOne_ElseTheUntemplatedOneNamedCandidate()
    {
        Assert.Equal(3, ProjectDeploymentState.CandidatePipelineId(
            [(1, "app-ci", DeliveryTemplateNames.Ci), (2, "old-candidate", null), (3, "release", " Application-Candidate ")]));
        Assert.Equal(2, ProjectDeploymentState.CandidatePipelineId(
            [(1, "app-ci", DeliveryTemplateNames.Ci), (2, "app-CANDIDATE", null), (4, "x-candidate", DeliveryTemplateNames.Ci)]));
        Assert.Null(ProjectDeploymentState.CandidatePipelineId([(1, "app-ci", DeliveryTemplateNames.Ci), (2, "app-candidate", DeliveryTemplateNames.Qa)]));
    }
}
