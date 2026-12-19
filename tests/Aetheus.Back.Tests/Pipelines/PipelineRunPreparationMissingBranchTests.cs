// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Git;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Exceptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// Production defect of 2026-11-22: pipelines 29 and 30 were bound to the branch <c>codex/sync-11ad</c>, which no longer
/// exists in their repository. The launch dialog then offered the stale parameters of the definition stored in the
/// database, and the launch was refused with a message that named neither the branch nor the repository. The real
/// preparation, template resolver and parser; the Git reads are doubles.
/// </summary>
public class PipelineRunPreparationMissingBranchTests
{
    private const string CloneUrl = "http://localhost:5300/git/1/aetheus.git";
    private const string MissingBranch = "codex/sync-11ad";
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private const string StoredYaml =
        "name: aetheus-security\ntrigger: manual\nparameters:\n  - name: ciRunUrl\n    type: string\n    required: true\n"
        + "stages:\n  - name: Checkout\n    steps:\n      - name: Check out\n        checkout: true\n";

    private static (PipelineRunPreparationService Sut, IPipelineGitService Git, Pipeline Pipeline) Build()
    {
        var pipeline = new Pipeline
        {
            Id = 30,
            ProjectId = 1,
            Project = new Project { Id = 1, RepositoryUrl = CloneUrl, DefaultBranch = "develop" },
            Name = "aetheus-security",
            SourceBranch = MissingBranch,
            SourceRepositoryId = 1,
            YamlDefinition = StoredYaml
        };
        var repo = Substitute.For<IPipelineRepository>();
        var pipelineGit = Substitute.For<IPipelineGitService>();
        var parameterResolver = Substitute.For<IPipelineRunParameterResolver>();
        repo.FindPipelineAsync(pipeline.Id, Arg.Any<CancellationToken>()).Returns(pipeline);
        repo.GetPipelineOrganizationIdAsync(pipeline.Id, Arg.Any<CancellationToken>()).Returns(1);
        parameterResolver.ResolveCandidateTargetServerIdsAsync(
            Arg.Any<PipelineYamlDefinition>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns([]);
        var sut = new PipelineRunPreparationService(
            repo, pipelineGit, new PipelineTemplateResolver(repo), parameterResolver,
            Substitute.For<IPipelineWorkspaceSourceResolver>(),
            new ConfigurationBuilder().Build(), NullLogger<PipelineRunPreparationService>.Instance);
        return (sut, pipelineGit, pipeline);
    }

    private static void SourceAt(IPipelineGitService git, string? commit) =>
        git.GetPipelineSourceAsync(1, "aetheus-security", Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<int?>())
            .Returns(new PipelineSourceDto { RepositoryId = 1, CloneUrl = CloneUrl, Branch = MissingBranch, CommitHash = commit });

    [Fact]
    public async Task PrepareRunAsync_BoundBranchMissing_IsRefusedNamingTheBranchAndTheRepository()
    {
        var (sut, git, _) = Build();
        SourceAt(git, commit: null);

        var refusal = await Assert.ThrowsAsync<BadRequestException>(
            () => sut.PrepareRunAsync(30, null, null, null, TestContext.Current.CancellationToken));

        Assert.Contains($"'{MissingBranch}'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains(CloneUrl, refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>A value that names no commit is still refused with the generic message: only an unresolved head blames
    /// the branch.</summary>
    [Fact]
    public async Task PrepareRunAsync_CommitOverrideThatIsNoCommit_KeepsTheGenericRefusal()
    {
        var (sut, git, _) = Build();
        SourceAt(git, commit: Commit);

        var refusal = await Assert.ThrowsAsync<BadRequestException>(
            () => sut.PrepareRunAsync(30, null, null, "c-not-a-commit", TestContext.Current.CancellationToken));

        Assert.Contains("could not be pinned to an immutable commit", refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(MissingBranch, refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetRunParametersAsync_BoundBranchMissing_IsRefusedInsteadOfOfferingTheStoredDefinition()
    {
        var (sut, git, _) = Build();
        SourceAt(git, commit: null);

        var refusal = await Assert.ThrowsAsync<BadRequestException>(
            () => sut.GetRunParametersAsync(30, null, TestContext.Current.CancellationToken));

        Assert.Contains($"'{MissingBranch}'", refusal.Message, StringComparison.Ordinal);
        Assert.Contains(CloneUrl, refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>A branch that exists but holds no definition file keeps the stored definition, as before.</summary>
    [Fact]
    public async Task GetRunParametersAsync_BranchExistsWithoutTheFile_StillOffersTheStoredDefinition()
    {
        var (sut, git, _) = Build();
        SourceAt(git, commit: Commit);

        var parameters = await sut.GetRunParametersAsync(30, null, TestContext.Current.CancellationToken);

        Assert.Equal("ciRunUrl", Assert.Single(parameters).Name);
    }
}
