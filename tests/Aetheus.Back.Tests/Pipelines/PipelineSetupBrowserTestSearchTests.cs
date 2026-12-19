// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// The browser-test search of the setup wizard on a repository of a realistic size: the fictitious Meridian repository on <c>develop</c> (tree recorded in
/// <c>tests/fixtures/meridian-develop</c>), which holds <c>tests/Meridian.E2E</c> (Microsoft.Playwright.NUnit, NUnit runner). The wizard
/// once wrote an empty <c>APPLICATION_QA_E2E_COMMANDS</c> for it, and the QA pipeline then failed by design.
/// </summary>
public sealed class PipelineSetupBrowserTestSearchTests
{
    private const string Branch = "develop";

    private static PipelineSetupRepositoryProbe Probe(RecordedRepositoryTree tree) =>
        new(tree.Service(), Substitute.For<ILogger>(), RecordedRepositoryTree.RepositoryId, Branch);

    [Fact]
    public void MeridianTree_HoldsMoreDirectoriesThanTheOldListingBudget()
    {
        var tree = RecordedRepositoryTree.Load("meridian-develop");

        Assert.Equal(121, tree.DirectoryCount);
    }

    /// <summary>The setup reads the QA pipeline's defaults in this order with one probe (the test project, then the browser
    /// tests): they share the listings, so the second search starts with part of the budget spent.</summary>
    [Fact]
    public async Task Meridian_DotNetPlaywrightProject_IsFound_AfterTheTestProjectSearchOfTheSameProbe()
    {
        var tree = RecordedRepositoryTree.Load("meridian-develop");
        var probe = Probe(tree);

        var tests = await probe.HasRunnableTestProjectAsync(CancellationToken.None);
        var finding = await probe.FindBrowserTestsAsync(CancellationToken.None);

        Assert.True(tests);
        Assert.True(finding.Found);
        Assert.Equal(PipelineSetupRepositoryProbe.DotNetPlaywrightTool, finding.Tool);
        Assert.Equal("tests/Meridian.E2E", finding.Directory);
        Assert.Equal("tests/Meridian.E2E/Meridian.E2E.csproj", finding.Project);
        Assert.Equal("net11.0", finding.Framework);
        Assert.True(finding.TestingPlatform);
        Assert.True(finding.TestingPlatformFromGlobalJson);
    }

    private const string PlaywrightProject =
        "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>"
        + "<ItemGroup><PackageReference Include=\"Microsoft.Playwright.NUnit\" /><PackageReference Include=\"NUnit\" /></ItemGroup></Project>";

    /// <summary>The paths of <paramref name="count"/> modules of a large repository, one directory and one project each.</summary>
    private static IEnumerable<string> Modules(int count) =>
        Enumerable.Range(0, count).Select(index => $"src/Module{index:000}/Module{index:000}.csproj");

    /// <summary>A repository of a few hundred directories, whose browser test project sits four levels down, behind more
    /// directories at the levels above than the search may list: the project is still found, since the search must reach it.</summary>
    [Fact]
    public async Task ARepositoryOfAFewHundredDirectories_IsSearchedUpToItsDeepPlaywrightProject()
    {
        var project = "tests/browser/suites/Shop.E2E/Shop.E2E.csproj";
        var tree = RecordedRepositoryTree.FromPaths(
            [.. Modules(250), project, "tests/browser/suites/Shop.E2E/Tests.cs"],
            new() { [project] = PlaywrightProject });
        var probe = Probe(tree);

        var finding = await probe.FindBrowserTestsAsync(CancellationToken.None);

        Assert.True(tree.DirectoryCount > 250);
        Assert.True(finding.Found);
        Assert.Equal(project, finding.Project);
        Assert.Equal("net11.0", finding.Framework);
    }

    /// <summary>A search the budget stopped before its end, that found nothing, is not told as "none": the wizard then says it
    /// could not tell, rather than declare no browser test.</summary>
    [Fact]
    public async Task ARepositoryTooLargeToBeSearchedToItsEnd_AnswersNotTold_NeverNone()
    {
        var tree = RecordedRepositoryTree.FromPaths(Modules(PipelineSetupRepositoryProbe.ListingBudget + 100), []);

        var finding = await Probe(tree).FindBrowserTestsAsync(CancellationToken.None);

        Assert.Null(finding.Found);
    }

    /// <summary>The agents' working files (<c>.claude</c>, <c>.codex</c>), a virtualenv and the static assets of a front never hold the
    /// repository's own projects: a Playwright project the audit left in <c>.claude</c> is no browser test of the repository, and
    /// those directories do not take the budget from the real ones.</summary>
    [Fact]
    public async Task DirectoriesThatNeverHoldTheRepositorysProjects_AreNotSearched()
    {
        var probe = ".claude/scratch/run/probes/Probes.csproj";
        var tree = RecordedRepositoryTree.FromPaths(
            [.. Modules(3), probe, ".codex/notes/Other.csproj", "src/Web/wwwroot/lib/a/b/c/Late.csproj"],
            new(Modules(3).ToDictionary(path => path, _ => "<Project Sdk=\"Microsoft.NET.Sdk\" />")) { [probe] = PlaywrightProject });

        var finding = await Probe(tree).FindBrowserTestsAsync(CancellationToken.None);

        Assert.False(finding.Found);
    }

    [Fact]
    public async Task Meridian_DotNetPlaywrightProject_IsFound_WhenTheBrowserSearchRunsAlone()
    {
        var tree = RecordedRepositoryTree.Load("meridian-develop");

        var finding = await Probe(tree).FindBrowserTestsAsync(CancellationToken.None);

        Assert.True(finding.Found);
        Assert.Equal("tests/Meridian.E2E/Meridian.E2E.csproj", finding.Project);
    }

    /// <summary>R-35 (Lexaidos): a benchmarks executable declares <c>&lt;IsTestProject&gt;false&lt;/IsTestProject&gt;</c>; its only
    /// marker is that word, or it even references xunit: it is no test project, so a repository holding only it has none.</summary>
    [Theory]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><IsTestProject>false</IsTestProject></PropertyGroup>"
        + "<ItemGroup><PackageReference Include=\"BenchmarkDotNet\" /></ItemGroup></Project>")]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><istestproject> False </istestproject></PropertyGroup>"
        + "<ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup></Project>")]
    public async Task AProjectMarkedIsTestProjectFalse_IsNoTestProject(string content)
    {
        const string project = "tests/Shop.Benchmarks/Shop.Benchmarks.csproj";
        var tree = RecordedRepositoryTree.FromPaths([project], new() { [project] = content });

        Assert.False(await Probe(tree).HasRunnableTestProjectAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ATestProjectBesideABenchmarksProjectMarkedFalse_IsStillFound()
    {
        const string benchmarks = "tests/Shop.Benchmarks/Shop.Benchmarks.csproj";
        const string tests = "tests/Shop.Tests/Shop.Tests.csproj";
        var tree = RecordedRepositoryTree.FromPaths(
            [benchmarks, tests],
            new()
            {
                [benchmarks] = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup></Project>",
                [tests] = "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit.v3\" /></ItemGroup></Project>",
            });

        Assert.True(await Probe(tree).HasRunnableTestProjectAsync(CancellationToken.None));
    }

    [Fact]
    public async Task APlaywrightProjectMarkedIsTestProjectFalse_IsNoBrowserTest()
    {
        const string project = "tools/Renderer/Renderer.csproj";
        var tree = RecordedRepositoryTree.FromPaths(
            [project],
            new() { [project] = PlaywrightProject.Replace("</PropertyGroup>", "<IsTestProject>false</IsTestProject></PropertyGroup>", StringComparison.Ordinal) });

        var finding = await Probe(tree).FindBrowserTestsAsync(CancellationToken.None);

        Assert.False(finding.Found);
    }
}
