// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// User decision 2026-12-21: when the Linux CI of a desktop application sealed no coverage, the quality default measures it
/// again from the same <c>&lt;App&gt;.Linux.slnf</c> (<c>APPLICATION_SOLUTION_FILE</c>), as application-ci does, instead of
/// the whole solution, whose Windows-only projects (the MAUI head) made it fail on a Linux agent. The shell is the real one
/// (the template's default run by <c>bash -eu</c> from a file, no CI coverage in the workspace); <c>dotnet</c> and
/// <c>dotnet-coverage</c> are stand-ins that record what they were asked, so what is proved is which solution, which test
/// projects and which measured modules the default selects, not a real compilation.
/// </summary>
public sealed class QualitySolutionFilterTests
{
    [Fact]
    public async Task ASolutionFilter_BuildsTheFilter_TestsOnlyItsTestProjects_AndMeasuresOnlyItsModules()
    {
        var run = await RunAsync(new Dictionary<string, string> { ["APPLICATION_SOLUTION_FILE"] = "Demo.Linux.slnf" });

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains(run.Calls, call => call.StartsWith("restore Demo.Linux.slnf ", StringComparison.Ordinal));
        Assert.Contains(run.Calls, call => call.StartsWith("build Demo.Linux.slnf ", StringComparison.Ordinal));
        Assert.DoesNotContain(run.Calls, call => call.Contains("Demo.slnx", StringComparison.Ordinal));
        // The filter's projects are read from the file: dotnet sln, which cannot read a filter, is never asked.
        Assert.DoesNotContain(run.Calls, call => call.StartsWith("sln ", StringComparison.Ordinal));
        var tested = run.Calls.Where(call => call.StartsWith("test ", StringComparison.Ordinal)).ToList();
        Assert.Single(tested);
        Assert.Contains("tests/Demo.Core.Tests/Demo.Core.Tests.csproj", tested[0], StringComparison.Ordinal);
        Assert.DoesNotContain(run.Calls, call => call.StartsWith("msbuild", StringComparison.Ordinal) && call.Contains("Demo.Windows", StringComparison.Ordinal));
        Assert.Contains(run.Calls, call => call.StartsWith("msbuild", StringComparison.Ordinal) && call.Contains("src/Demo.Core/Demo.Core.csproj", StringComparison.Ordinal));
        Assert.DoesNotContain("targets Windows", run.Errors, StringComparison.Ordinal);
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
        DemoSolutionRun.RunAsync("quality", environment);
}
