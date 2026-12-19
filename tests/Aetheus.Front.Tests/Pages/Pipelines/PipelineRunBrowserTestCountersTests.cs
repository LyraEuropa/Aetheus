// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Pipelines;
using Bunit;

namespace Aetheus.Front.Tests.Pages.Pipelines;

/// <summary>
/// R-15: the generic QA step "V E2E suite" counts the browser tests from the .trx files and publishes
/// QA_E2E_TESTS_PASSED / FAILED / SKIPPED. The run page states them, and only when a step published them.
/// </summary>
public sealed class PipelineRunBrowserTestCountersTests : BunitContext
{
    public PipelineRunBrowserTestCountersTests() => BunitTestHelper.RegisterServices(this);

    private static PipelineStepRunDto Step(int id, Dictionary<string, string>? outputs = null) => new()
    {
        Id = id,
        StageName = "V",
        StepName = "V E2E suite",
        OutputVariables = outputs ?? []
    };

    private static Dictionary<string, string> Counters(string passed, string failed, string skipped) => new()
    {
        ["QA_E2E_TESTS_PASSED"] = passed,
        ["QA_E2E_TESTS_FAILED"] = failed,
        ["QA_E2E_TESTS_SKIPPED"] = skipped
    };

    private IRenderedComponent<PipelineRunBrowserTestCounters> Render(params PipelineStepRunDto[] steps) =>
        Render<PipelineRunBrowserTestCounters>(p => p.Add(c => c.Steps, steps));

    [Fact]
    public void Counters_are_shown_when_a_step_published_them()
    {
        var cut = Render(Step(1), Step(2, Counters("71", "0", "2")));

        Assert.Contains("71", cut.Find(".run-browser-tests-passed").TextContent);
        Assert.Contains("0", cut.Find(".run-browser-tests-failed").TextContent);
        Assert.Contains("2", cut.Find(".run-browser-tests-skipped").TextContent);
    }

    [Fact]
    public void Nothing_is_shown_when_no_step_published_them()
    {
        var cut = Render(Step(1), Step(2, new() { ["OTHER"] = "1" }));

        Assert.Empty(cut.Markup.Trim());
    }

    [Fact]
    public void Nothing_is_shown_when_a_counter_is_not_a_number()
    {
        var cut = Render(Step(1, Counters("71", "x", "2")));

        Assert.Empty(cut.Markup.Trim());
    }

    [Fact]
    public void A_failed_count_above_zero_is_a_failure_badge_and_zero_is_not()
    {
        var failing = Render(Step(1, Counters("69", "2", "0")));
        Assert.Contains("omni-badge--danger", failing.Find(".run-browser-tests-failed .omni-badge").ClassName);

        var clean = Render(Step(1, Counters("71", "0", "0")));
        Assert.DoesNotContain("omni-badge--danger", clean.Find(".run-browser-tests-failed .omni-badge").ClassName);
    }
}
