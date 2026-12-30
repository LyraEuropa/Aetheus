// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// The coverage of the CI default, one report per test project (O-26). Ats, 2026-12-26: the variable naming the measured
/// modules was also the loop variable of the flaky rerun (sh variables are global), so after one unstable test was rerun
/// every following test project ran without coverage, without a word, and the project was graded on the rest. The demo
/// repository holds two test projects, <c>Demo.Core.Tests</c> run first, then <c>Demo.Windows.Tests</c>.
/// </summary>
public sealed class CiDefaultCoverageReportTests
{
    [Fact]
    public async Task AnUnstableFirstProject_LeavesTheNextProjectUnderCoverage()
    {
        var run = await DemoSolutionRun.RunAsync(
            "ci", new Dictionary<string, string> { ["FAKE_UNSTABLE_PROJECT"] = "Demo.Core.Tests" });

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("Demo.Core.Tests.csproj: Demo.Tests.Unstable failed, then passed on its rerun.", run.Errors, StringComparison.Ordinal);
        Assert.Equal(
            ["merge-input 1.cobertura.xml", "merge-input 2.cobertura.xml"],
            run.Calls.Where(call => call.StartsWith("merge-input ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ATestedProjectThatLeavesNoCoverageReport_FailsTheBuild_AndIsNamed()
    {
        var run = await DemoSolutionRun.RunAsync(
            "ci", new Dictionary<string, string> { ["FAKE_NO_REPORT_PROJECT"] = "Demo.Windows.Tests" });

        Assert.Equal(1, run.ExitCode);
        Assert.Contains(
            "ERROR ./tests/Demo.Windows.Tests/Demo.Windows.Tests.csproj ran under coverage but left no coverage report",
            run.Errors, StringComparison.Ordinal);
        Assert.Empty(run.TestedProjects);
    }

    [Fact]
    public async Task TheRerunLoopTakingTheModulesVariableAgain_FailsTheBuild_AndNamesTheUnmeasuredProject()
    {
        // The defect put back: the loops of the rerun use M again, the variable naming the measured modules.
        var run = await DemoSolutionRun.RunAsync(
            "ci", new Dictionary<string, string> { ["FAKE_UNSTABLE_PROJECT"] = "Demo.Core.Tests" },
            rewrite: commands =>
            {
                var mutated = Regex.Replace(commands, @"\bMETHOD\b", "M", RegexOptions.None, TimeSpan.FromSeconds(5));
                Assert.Contains("for M in $METHODS", mutated, StringComparison.Ordinal);
                return mutated;
            });

        Assert.Equal(1, run.ExitCode);
        Assert.Contains(
            "ERROR ./tests/Demo.Windows.Tests/Demo.Windows.Tests.csproj ran under coverage but left no coverage report",
            run.Errors, StringComparison.Ordinal);
        Assert.Empty(run.TestedProjects);
    }
}
