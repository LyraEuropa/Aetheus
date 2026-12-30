// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>Which definition says what repository a pipeline names; which pipelines are the project's is a query
/// (<c>ProjectPipelineUsageRepositoryIntegrationTests</c>).</summary>
public sealed class ProjectPipelineUsageReaderTests
{
    private readonly IProjectPipelineUsageRepository _repo = Substitute.For<IProjectPipelineUsageRepository>();
    private readonly IPipelineGitService _git = Substitute.For<IPipelineGitService>();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheRepositorysDefinitionWins_AndTheStoredOneAnswersWithoutIt()
    {
        Pipelines(Row(1, "in-git", Source("stored"), branch: "release", repository: 4), Row(2, "stored-only", Source("Mirror", "develop")), Row(3, "none", "name: none\n"));
        _git.ReadProjectPipelineYamlAsync(9, "in-git", Arg.Any<CancellationToken>(), "release", 4).Returns(Source("from-git"));

        Assert.Equal(
            [new PipelineNamedSource("in-git", "from-git", null), new PipelineNamedSource("stored-only", "Mirror", "develop")],
            await Read());
    }

    [Fact]
    public async Task APipelineThatNeverReadsTheRepository_IsReadAsStored()
    {
        Pipelines(Row(1, "imported", Source("stored"), readsRepository: false));
        _git.ReadProjectPipelineYamlAsync(default, default!, Ct).ReturnsForAnyArgs(Source("from-git"));

        Assert.Equal("stored", Assert.Single(await Read()).Repository);
    }

    [Theory]
    [InlineData("name: [broken\n")]
    [InlineData("")]
    public async Task ADefinitionThatCannotBeRead_IsLeftOut_AndTheOthersAreNot(string yaml)
    {
        Pipelines(Row(1, "broken", yaml), Row(2, "sound", Source("mirror")));

        Assert.Equal("sound", Assert.Single(await Read()).Pipeline);
    }

    private Task<List<PipelineNamedSource>> Read() =>
        new ProjectPipelineUsageReader(_repo, _git, NullLogger<ProjectPipelineUsageReader>.Instance).GetNamedSourcesAsync(9, Ct);

    private void Pipelines(params PipelineUsageRow[] rows) =>
        _repo.GetPipelinesAsync(9, Arg.Any<CancellationToken>()).Returns([.. rows]);

    private static PipelineUsageRow Row(
        int id, string name, string yaml, string? branch = null, int? repository = null, bool readsRepository = true) =>
        new(id, name, yaml, readsRepository, BuildsRepository: true, repository, branch);

    private static string Source(string repository, string? branch = null) =>
        $"name: any\nsource:\n  repository: {repository}\n{(branch is null ? string.Empty : $"  branch: {branch}\n")}";
}
