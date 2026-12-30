// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// D18-24f: the Linux pipeline of a desktop application (<c>&lt;app&gt;-ci</c>) builds and tests the core from the
/// application's <c>&lt;App&gt;.Linux.slnf</c>, a solution filter that leaves out the projects building on Windows only
/// (the MAUI head and its Windows-only tests). The CI default reads it through <c>APPLICATION_SOLUTION_FILE</c>. The shell
/// is the real one (the template's default run by <c>bash -eu</c> from a file); <c>dotnet</c> and <c>dotnet-coverage</c>
/// are stand-ins that record what they were asked, so what is proved is which solution and which test projects the
/// default selects, not a real compilation (that is the run named in the runbook).
/// </summary>
public sealed class CiSolutionFilterTests
{
    [Fact]
    public async Task ASolutionFilter_BuildsTheFilterAndTestsOnlyTheTestProjectsItNames()
    {
        var run = await RunAsync(new Dictionary<string, string> { ["APPLICATION_SOLUTION_FILE"] = "Demo.Linux.slnf" });

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains(run.Calls, call => call.StartsWith("restore Demo.Linux.slnf ", StringComparison.Ordinal));
        Assert.Contains(run.Calls, call => call.StartsWith("build Demo.Linux.slnf ", StringComparison.Ordinal));
        Assert.DoesNotContain(run.Calls, call => call.Contains("Demo.slnx", StringComparison.Ordinal));
        var tested = run.Calls.Where(call => call.StartsWith("test ", StringComparison.Ordinal)).ToList();
        Assert.Single(tested);
        Assert.Contains("tests/Demo.Core.Tests/Demo.Core.Tests.csproj", tested[0], StringComparison.Ordinal);
        Assert.DoesNotContain(run.Calls, call => call.Contains("Demo.Windows.Tests", StringComparison.Ordinal) && call.StartsWith("test ", StringComparison.Ordinal));
        Assert.Contains("tests/Demo.Core.Tests/Demo.Core.Tests.csproj", run.TestedProjects, StringComparison.Ordinal);
        Assert.DoesNotContain("Windows.Tests", run.TestedProjects, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutASolutionFile_TheDefaultStillFindsTheSolutionOfTheRoot_AndTestsEveryTestProject()
    {
        var run = await RunAsync(new Dictionary<string, string>());

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains(run.Calls, call => call.StartsWith("build ./Demo.slnx ", StringComparison.Ordinal));
        var tested = run.Calls.Where(call => call.StartsWith("test ", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, tested.Count);
        Assert.Contains(tested, call => call.Contains("Demo.Windows.Tests", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Missing.slnf", "names no file of the repository")]
    [InlineData("Demo.csproj", "is no .sln, .slnx or .slnf file")]
    public async Task ASolutionFileThatIsNotOne_FailsAndSaysWhy_NeverFallsBackToAnotherSolution(string file, string reason)
    {
        var run = await RunAsync(new Dictionary<string, string> { ["APPLICATION_SOLUTION_FILE"] = file });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains(reason, run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain(run.Calls, call => call.StartsWith("build ", StringComparison.Ordinal));
    }

    private static Task<DemoSolutionRun.Run> RunAsync(IReadOnlyDictionary<string, string> environment) =>
        DemoSolutionRun.RunAsync("ci", environment);
}
