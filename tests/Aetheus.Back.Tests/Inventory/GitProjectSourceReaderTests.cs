// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Git;
using Aetheus.Back.Components.Inventory;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.Git;
using NSubstitute;

namespace Aetheus.Back.Tests.Inventory;

/// <summary>The tree listing as the inventory gets it, over doubles of git (the real listing of <c>git ls-tree</c> is exercised by
/// <c>GitLightCliServiceRepoTests</c> and <c>ProjectInventoryIntegrationTests</c>).</summary>
public sealed class GitProjectSourceReaderTests
{
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>R14-2 sixth verification (the verifier's probe r14aprobe5): a submodule (mode 160000) and a symbolic link (mode 120000) were
    /// dropped with the directories, so the inventory never knew that content it did not read was there. They are kept apart as links.</summary>
    [Fact]
    public async Task ASubmoduleAndASymbolicLink_AreListedAsLinks_BesideTheFiles()
    {
        var repositories = Substitute.For<IGitLightRepository>();
        var cli = Substitute.For<IGitLightCliService>();
        var git = Substitute.For<IGitLightService>();
        repositories.FindByIdAsync(7, Arg.Any<CancellationToken>()).Returns(new GitInternalRepo { Id = 7, ProjectId = 3, Slug = "app" });
        git.ResolveDiskPath(3, "app").Returns(Path.GetTempPath());
        cli.GetCommitsAsync(Path.GetTempPath(), "refs/heads/develop", 0, 1, ct: Arg.Any<CancellationToken>())
            .Returns([new GitLightCommitDto { Sha = "c0ffee", ShortSha = "c0ffee" }]);
        cli.GetTreeBlobsAsync(Path.GetTempPath(), "c0ffee", Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, string>
            {
                ["src/App/App.csproj"] = "100644 aaa",
                ["scripts/run.sh"] = "100755 bbb",
                ["libs/shared"] = "160000 ccc",
                ["src/Shared"] = "120000 ddd"
            });

        var tree = await new GitProjectSourceReader(repositories, cli, git).ReadTreeAsync(7, "refs/heads/develop", Ct);

        Assert.NotNull(tree);
        Assert.Equal(["scripts/run.sh", "src/App/App.csproj"], tree.Files.Select(file => file.Path).Order(StringComparer.Ordinal));
        Assert.Equal([("libs/shared", "ccc"), ("src/Shared", "ddd")],
            (tree.Links ?? []).Select(link => (link.Path, link.BlobId)).Order());
    }
}
