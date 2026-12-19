// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using Aetheus.Back.Components.Git;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aetheus.Back.Tests.Git;

/// <summary>
/// An agent release is adopted only when its commit is reachable from the protected branch its run
/// names (ADR-062): a run may pin any commit on a branch, so only git ancestry is proof. Exercised on a
/// REAL temporary repository laid out the way it is resolved ({root}/{projectId}/{slug}.git).
/// </summary>
public sealed class GitBranchReachabilityTests : IDisposable
{
    private const int ProjectId = 7;
    private const string Slug = "aetheus";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"aetheus-reach-{Guid.NewGuid():N}");
    private readonly string _bare;
    private readonly string _work;
    private readonly GitBranchReachability _sut;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public GitBranchReachabilityTests()
    {
        _bare = Path.Combine(_root, ProjectId.ToString(System.Globalization.CultureInfo.InvariantCulture), $"{Slug}.git");
        _work = Path.Combine(_root, "work");
        Directory.CreateDirectory(Path.GetDirectoryName(_bare)!);
        RunGit(_root, $"init --bare --initial-branch main \"{_bare}\"");
        RunGit(_root, $"clone \"{_bare}\" \"{_work}\"");
        RunGit(_work, "config user.email tester@aetheus.test");
        RunGit(_work, "config user.name Tester");
        GitFixtureGuard.AssertOwnedBy(_work, _root);
        _sut = new GitBranchReachability(
            new GitProcessRunner(NullLogger<GitProcessRunner>.Instance),
            Options.Create(new GitLightOptions { RepositoriesPath = _root }));
    }

    [Fact]
    public async Task ACommitOnTheBranch_OrBehindItsTip_IsReachable()
    {
        var first = Commit("one");
        var second = Commit("two");
        Push("refs/heads/develop", second);

        Assert.True(await _sut.IsReachableFromBranchAsync(ProjectId, Slug, "develop", second, Ct));
        Assert.True(await _sut.IsReachableFromBranchAsync(ProjectId, Slug, "develop", first, Ct));
    }

    [Fact]
    public async Task ACommitPinnedOnTheBranchButNeverMergedIntoIt_IsNotReachable()
    {
        var base_ = Commit("one");
        Push("refs/heads/develop", base_);
        var unreviewed = Commit("unreviewed");
        Push("refs/heads/feature/x", unreviewed);

        Assert.False(await _sut.IsReachableFromBranchAsync(ProjectId, Slug, "develop", unreviewed, Ct));
    }

    [Fact]
    public async Task AMissingBranch_RepositoryOrMalformedCommit_IsNotReachable()
    {
        var only = Commit("one");
        Push("refs/heads/develop", only);

        Assert.False(await _sut.IsReachableFromBranchAsync(ProjectId, Slug, "main", only, Ct));
        Assert.False(await _sut.IsReachableFromBranchAsync(ProjectId, "other", "develop", only, Ct));
        Assert.False(await _sut.IsReachableFromBranchAsync(ProjectId + 1, Slug, "develop", only, Ct));
        Assert.False(await _sut.IsReachableFromBranchAsync(ProjectId, Slug, "develop", "HEAD", Ct));
        Assert.False(await _sut.IsReachableFromBranchAsync(ProjectId, Slug, "develop", new string('0', 40), Ct));
    }

    private string Commit(string content)
    {
        File.WriteAllText(Path.Combine(_work, "file.txt"), content);
        RunGit(_work, "add file.txt");
        RunGit(_work, $"commit -m \"{content}\"");
        var sha = RunGit(_work, "rev-parse HEAD").Trim();
        Push("refs/fixtures/objects", sha);
        return sha;
    }

    private void Push(string reference, string sha) =>
        RunGit(_work, $"push --quiet origin +{sha}:{reference}");

    private static string RunGit(string workDir, string args)
    {
        var git = ExecutableLocator.Require("git");
        var psi = new ProcessStartInfo(git, args)
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        // WHY: pre-push hook env inheritance incident - GIT_DIR/GIT_INDEX_FILE would redirect this
        // fixture git call to the real repository.
        GitProcessStartInfoFactory.NeutralizeInheritedGitEnvironment(psi);
        using var process = Process.Start(psi)
                            ?? throw new InvalidOperationException($"Could not start '{git}'.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit(20000);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {args} failed ({process.ExitCode}): {stderr}");
        return stdout;
    }

    public void Dispose()
    {
        TestDirectories.Delete(_root);
    }
}
