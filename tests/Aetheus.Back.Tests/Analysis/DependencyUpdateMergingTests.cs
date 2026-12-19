// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using Aetheus.Back.Components.Analysis.DependencyUpdates;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Git;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Tests.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Aetheus.Back.Tests.Analysis;

/// <summary>
/// Decision of 2026-12-09, against a REAL temporary bare repository ({root}/{projectId}/{slug}.git): the integration branch an update is
/// merged into, whether it moved since the update's branch was cut, and taking it into that branch so what is merged afterwards is what
/// was tested. Mocking git would prove nothing here: the property is what git itself says of the two branches. The pull request merge
/// itself goes through the platform's git service, a double here (its own merge is covered by the git service's tests).
/// </summary>
public sealed class DependencyUpdateMergingTests : IDisposable
{
    private const int ProjectId = 7;
    private const string Slug = "shop";
    private const string Branch = "aetheus/deps/Newtonsoft.Json-13.0.3";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"aetheus-depmerge-{Guid.NewGuid():N}");
    private readonly string _bare;
    private readonly string _work;
    private readonly AppDbContext _db;
    private readonly IGitLightService _scopedGit = Substitute.For<IGitLightService>();
    private readonly ServiceProvider _provider;
    private readonly DependencyUpdateMerging _sut;
    private readonly GitInternalRepo _repository = new() { Id = 70, ProjectId = ProjectId, Slug = Slug, DefaultBranch = "main" };
    private IAuditActor? _actorOfTheMergeScope;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public DependencyUpdateMergingTests()
    {
        _bare = Path.Combine(_root, ProjectId.ToString(System.Globalization.CultureInfo.InvariantCulture), $"{Slug}.git");
        _work = Path.Combine(_root, "work");
        Directory.CreateDirectory(Path.GetDirectoryName(_bare)!);
        RunGit(_root, $"init --bare --initial-branch main \"{_bare}\"");
        RunGit(_root, $"clone \"{_bare}\" \"{_work}\"");
        RunGit(_work, "config user.email tester@aetheus.test");
        RunGit(_work, "config user.name Tester");
        GitFixtureGuard.AssertOwnedBy(_work, _root);
        GitFixtureGuard.AssertOwnedBy(_bare, _root);

        var runner = new GitProcessRunner(NullLogger<GitProcessRunner>.Instance);
        var cli = new GitLightCliService(
            runner, new GitLightCliWriter(runner, NullLogger<GitLightCliWriter>.Instance), NullLogger<GitLightCliService>.Instance, TimeProvider.System);
        var light = Substitute.For<IGitLightService>();
        light.ResolveDiskPath(ProjectId, Slug).Returns(_bare);
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options,
            new FakeTimeProvider(DateTimeOffset.UnixEpoch));
        var services = new ServiceCollection();
        services.AddScoped<IAuditActor, AuditActor>();
        services.AddScoped(provider =>
        {
            _actorOfTheMergeScope = provider.GetRequiredService<IAuditActor>();
            return _scopedGit;
        });
        _provider = services.BuildServiceProvider();
        _sut = new DependencyUpdateMerging(new DependencyUpdateRepository(_db), light, cli,
            new GitBranchReachability(runner, Options.Create(new GitLightOptions { RepositoriesPath = _root })),
            _provider.GetRequiredService<IServiceScopeFactory>());
    }

    public void Dispose()
    {
        _provider.Dispose();
        _db.Dispose();
        if (!Directory.Exists(_root)) return;
        GitProcessRunner.ClearReadOnlyAttributes(_root);
        Directory.Delete(_root, true);
    }

    /// <summary>main and develop at the same first commit, and the update's branch cut from develop with its bump.</summary>
    private string Layout(bool withDevelop = true)
    {
        Write("Shop.csproj", "<PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.1\" />\n");
        Write("CHANGES.txt", "shop\n");
        RunGit(_work, "add -A");
        RunGit(_work, "commit -m init");
        RunGit(_work, "push --quiet origin HEAD:refs/heads/main");
        if (withDevelop) RunGit(_work, "push --quiet origin HEAD:refs/heads/develop");
        RunGit(_work, $"checkout --quiet -b {Branch}");
        Write("Shop.csproj", "<PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.3\" />\n");
        RunGit(_work, "commit --quiet -am bump");
        RunGit(_work, $"push --quiet origin HEAD:refs/heads/{Branch}");
        return RunGit(_work, "rev-parse HEAD").Trim();
    }

    /// <summary>One commit on develop, on its own file or (<paramref name="conflicting"/>) on the line the update changed.</summary>
    private string AdvanceDevelop(bool conflicting)
    {
        RunGit(_work, "fetch --quiet origin develop");
        RunGit(_work, "checkout --quiet -B develop origin/develop");
        if (conflicting) Write("Shop.csproj", "<PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.2\" />\n");
        else Write("CHANGES.txt", "shop, now with docs\n");
        RunGit(_work, "commit --quiet -am develop-moves");
        RunGit(_work, "push --quiet origin HEAD:refs/heads/develop");
        return RunGit(_work, "rev-parse HEAD").Trim();
    }

    private void Write(string path, string content) => File.WriteAllText(Path.Combine(_work, path), content);

    private string ShowInBare(string revision) => RunGit(_bare, $"show {revision}");

    [Fact]
    public async Task ABranchCutFromDevelop_IsReadAgainstDevelop_AndIncludesIt()
    {
        var head = Layout();

        var branches = await _sut.ReadBranchesAsync(_repository, Branch, Ct);

        Assert.Equal(("develop", head, true), (branches.IntegrationBranch, branches.BranchHead, branches.IntegrationIncluded));
        Assert.Equal(40, branches.IntegrationHead!.Length);
    }

    [Fact]
    public async Task WithoutDevelop_TheDefaultBranchIsTheIntegrationBranch()
    {
        Layout(withDevelop: false);

        Assert.Equal("main", (await _sut.ReadBranchesAsync(_repository, Branch, Ct)).IntegrationBranch);
    }

    [Fact]
    public async Task AMissingBranch_HasNoHead()
    {
        Layout();

        var branches = await _sut.ReadBranchesAsync(_repository, "aetheus/deps/gone-1.0.0", Ct);

        Assert.Null(branches.BranchHead);
        Assert.False(branches.IntegrationIncluded);
    }

    [Fact]
    public async Task DevelopMoved_IsSeen_AndTakingItIntoTheBranchKeepsTheBumpAndBringsDevelopsChange()
    {
        var tested = Layout();
        var developHead = AdvanceDevelop(conflicting: false);

        var before = await _sut.ReadBranchesAsync(_repository, Branch, Ct);
        Assert.False(before.IntegrationIncluded);

        var step = await _sut.TakeIntegrationBranchAsync(_repository, Branch, "develop", Ct);

        Assert.Null(step.Error);
        Assert.NotEqual(tested, step.CommitSha);
        var after = await _sut.ReadBranchesAsync(_repository, Branch, Ct);
        Assert.Equal((step.CommitSha, developHead, true), (after.BranchHead, after.IntegrationHead, after.IntegrationIncluded));
        Assert.Contains("13.0.3", ShowInBare($"{step.CommitSha}:Shop.csproj"), StringComparison.Ordinal);
        Assert.Contains("now with docs", ShowInBare($"{step.CommitSha}:CHANGES.txt"), StringComparison.Ordinal);
        // develop itself is untouched: only the update's branch was written.
        Assert.Equal(developHead, RunGit(_bare, "rev-parse refs/heads/develop").Trim());
    }

    [Fact]
    public async Task DevelopConflictingWithTheBump_IsRefusedWithGitsReason_AndTheBranchIsLeftAsItWas()
    {
        var tested = Layout();
        AdvanceDevelop(conflicting: true);

        var step = await _sut.TakeIntegrationBranchAsync(_repository, Branch, "develop", Ct);

        Assert.Null(step.CommitSha);
        Assert.Contains("conflict", step.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(tested, RunGit(_bare, $"rev-parse refs/heads/{Branch}").Trim());
    }

    [Fact]
    public async Task ABranchThatIsNotAnUpdateBranch_IsNeverWritten()
    {
        Layout();
        var developBefore = RunGit(_bare, "rev-parse refs/heads/develop").Trim();

        var step = await _sut.TakeIntegrationBranchAsync(_repository, "develop", "main", Ct);

        Assert.Contains("is not a branch an update may write", step.Error, StringComparison.Ordinal);
        Assert.Equal(developBefore, RunGit(_bare, "rev-parse refs/heads/develop").Trim());
    }

    [Fact]
    public async Task Merge_GoesThroughThePlatformsPullRequest_InAScopeActingForTheOwner()
    {
        _scopedGit.MergePullRequestAsync(70, 9, DependencyUpdateGit.Author, Arg.Any<CancellationToken>())
            .Returns(new Aetheus.Shared.Components.Git.InternalPullRequestDto { Number = 9, MergeCommitSha = "m1" });

        var step = await _sut.MergeAsync(_repository, 9, "olivia", Ct);

        Assert.Equal(("m1", (string?)null), (step.CommitSha, step.Error));
        Assert.Equal("olivia", _actorOfTheMergeScope!.Username);
    }

    [Fact]
    public async Task Merge_AConflictOrAPullRequestNoLongerOpen_IsAReasonNotAnException()
    {
        _scopedGit.MergePullRequestAsync(70, 9, DependencyUpdateGit.Author, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Merge failed: Merge conflict: CONFLICT (content)"));
        Assert.Contains("CONFLICT", (await _sut.MergeAsync(_repository, 9, "olivia", Ct)).Error, StringComparison.Ordinal);

        _scopedGit.MergePullRequestAsync(70, 10, DependencyUpdateGit.Author, Arg.Any<CancellationToken>())
            .Returns((Aetheus.Shared.Components.Git.InternalPullRequestDto?)null);
        Assert.Contains("no longer open", (await _sut.MergeAsync(_repository, 10, "olivia", Ct)).Error, StringComparison.Ordinal);
    }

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
        // WHY: pre-push hook env inheritance incident - GIT_DIR/GIT_INDEX_FILE would redirect this fixture git call to the real repository.
        GitProcessStartInfoFactory.NeutralizeInheritedGitEnvironment(psi);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start '{git}'.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit(20000);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {args} failed ({process.ExitCode}): {stderr}");
        return stdout;
    }
}
