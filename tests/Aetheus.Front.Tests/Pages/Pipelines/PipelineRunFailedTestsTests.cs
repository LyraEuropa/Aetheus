// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Pipelines;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;

namespace Aetheus.Front.Tests.Pages.Pipelines;

/// <summary>PIPE-28: a run whose tests failed ends Success, graded F. Its page says so and names the tests, on a run that is
/// no candidate too, and whatever the seal had written before.</summary>
public sealed class PipelineRunFailedTestsTests : BunitContext
{
    public PipelineRunFailedTestsTests() => BunitTestHelper.RegisterServices(this);

    private static PipelineRunDto Run(params Dictionary<string, string>[] outputs) => new()
    {
        Id = 6268,
        BuildNumber = 12,
        PipelineName = "ats-qa",
        Status = PipelineStatus.Success,
        ResultRefused = true,
        Steps = [.. outputs.Select((variables, index) => new PipelineStepRunDto
        {
            Id = index + 1,
            StageName = "QA",
            StepName = $"Suite {index + 1}",
            Status = TaskExecutionStatus.Success,
            OutputVariables = variables
        })]
    };

    [Fact]
    public void ARunThatIsNoCandidate_NamesItsFailedTests()
    {
        var run = Run(new Dictionary<string, string>
        {
            ["QA_CURRENT_E2E_GATE_STATUS"] = "1",
            ["QA_CURRENT_E2E_FAILED_TESTS"] = "Ats.Logo.Moves"
        });

        var verdict = PipelineRunAssuranceVerdict.Read(run);
        var cut = Render<PipelineRunAssuranceBanner>(parameters => parameters.Add(banner => banner.Verdict, verdict));

        Assert.True(verdict!.TestsFailed);
        Assert.Null(verdict.Deployable);
        var alert = cut.Find("[data-testid=run-tests-failed]");
        Assert.Contains("RunTestsFailedTitle", alert.TextContent, StringComparison.Ordinal);
        Assert.Contains("Ats.Logo.Moves", alert.TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void ASuiteThatPassedInOneStepAndFailedInAnother_Failed()
    {
        var verdict = PipelineRunAssuranceVerdict.Read(Run(
            new Dictionary<string, string> { ["UNIT_TEST_GATE_STATUS"] = "0", ["CANDIDATE_DEPLOYABLE"] = "true" },
            new Dictionary<string, string> { ["UNIT_TEST_GATE_STATUS"] = "1" }));

        Assert.True(verdict!.TestsFailed);
        Assert.Equal("Suite 2", Assert.Single(verdict.BlockingTests).Producer!.StepName);
    }

    [Fact]
    public void ARunWithoutFailedSuiteNorVerdict_ShowsNothing()
    {
        Assert.Null(PipelineRunAssuranceVerdict.Read(Run(new Dictionary<string, string> { ["UNIT_TEST_GATE_STATUS"] = "0" })));
    }
}
