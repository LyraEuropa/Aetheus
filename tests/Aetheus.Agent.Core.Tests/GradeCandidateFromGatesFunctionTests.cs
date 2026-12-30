// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Agent.Core.Functions;
using Aetheus.Shared.Components.Pipelines;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// Recette R-23 (W8): the wizard's candidate published a release with no grade and no verdict although its Quality
/// and Security gates had graded it, so every deployment stopped on the approval of a release "not qualified". The
/// function seals the gates' own grades into the candidate's verdict, run through the real executor.
/// </summary>
public sealed class GradeCandidateFromGatesFunctionTests : IDisposable
{
    private readonly FunctionTestHarness _harness = new("aetheus-grade-candidate");
    private readonly Dictionary<string, string> _env = new(StringComparer.Ordinal)
    {
        ["APPLICATION_QUALITY_ENABLED"] = "true",
        ["APPLICATION_SECURITY_ENABLED"] = "true",
        ["ANALYSIS_QUALITY_GRADE"] = "",
        ["ANALYSIS_SECURITY_GRADE"] = "",
        ["AETHEUS_DEPLOY_MINIMUM_GRADE"] = "",
        ["UNIT_TEST_FLAKY_TESTS"] = "",
        ["QA_CURRENT_INTEGRATION_FLAKY_TESTS"] = "",
    };
    private readonly Dictionary<string, string> _parameters = new(StringComparer.Ordinal);

    public void Dispose() => _harness.Dispose();

    private async Task<Dictionary<string, string>> PublishedAsync()
    {
        _env[PipelineFunctionVariables.ParametersJson] = JsonSerializer.Serialize(_parameters);
        var (result, variables) = await _harness.RunAsync(new GradeCandidateFromGatesFunction(), _env);
        Assert.Equal(0, result.ExitCode);
        return variables;
    }

    [Theory]
    [InlineData("B", "A", "B")]
    [InlineData("A", "D", "D")]
    [InlineData("A", "A", "A")]
    [InlineData("E", "C", "E")]
    public async Task TheCandidate_TakesTheWorstGateGrade_AndIsDeployableUpToE(string quality, string security, string expected)
    {
        _env["ANALYSIS_QUALITY_GRADE"] = quality;
        _env["ANALYSIS_SECURITY_GRADE"] = security;

        var published = await PublishedAsync();

        Assert.Equal(expected, published["CANDIDATE_ASSURANCE_GRADE"]);
        Assert.Equal("true", published["CANDIDATE_DEPLOYABLE"]);
    }

    /// <summary>R-24 stays whole: a release graded F is published as not deployable, so its deployment still asks for
    /// the approval.</summary>
    [Fact]
    public async Task AGateGradedF_MakesTheCandidateNotDeployable()
    {
        _env["ANALYSIS_QUALITY_GRADE"] = "B";
        _env["ANALYSIS_SECURITY_GRADE"] = "F";

        var published = await PublishedAsync();

        Assert.Equal("F", published["CANDIDATE_ASSURANCE_GRADE"]);
        Assert.Equal("false", published["CANDIDATE_DEPLOYABLE"]);
    }

    /// <summary>PIPE-28: failing tests no longer stop the run, so the verdict says it: F, not deployable, above two A gates and
    /// the most permissive threshold.</summary>
    [Fact]
    public async Task PIPE28_FailedTests_GradeTheCandidateF_AndItIsNotDeployable()
    {
        _env["ANALYSIS_QUALITY_GRADE"] = "A";
        _env["ANALYSIS_SECURITY_GRADE"] = "A";
        _env["AETHEUS_DEPLOY_MINIMUM_GRADE"] = "F";
        _env["QA_CURRENT_E2E_GATE_STATUS"] = "1";

        var published = await PublishedAsync();

        Assert.Equal("F", published["CANDIDATE_ASSURANCE_GRADE"]);
        Assert.Equal("false", published["CANDIDATE_DEPLOYABLE"]);
    }

    [Theory]
    [InlineData("C", "B", "true")]
    [InlineData("C", "C", "true")]
    [InlineData("B", "C", "false")]
    public async Task TheDeploymentThreshold_DecidesTheVerdict(string minimum, string grade, string deployable)
    {
        _env["AETHEUS_DEPLOY_MINIMUM_GRADE"] = minimum;
        _env["ANALYSIS_QUALITY_GRADE"] = grade;
        _env["ANALYSIS_SECURITY_GRADE"] = "A";

        var published = await PublishedAsync();

        Assert.Equal(grade, published["CANDIDATE_ASSURANCE_GRADE"]);
        Assert.Equal(deployable, published["CANDIDATE_DEPLOYABLE"]);
    }

    [Fact]
    public async Task TheParameters_WinOverTheVariables()
    {
        _env["ANALYSIS_QUALITY_GRADE"] = "A";
        _env["ANALYSIS_SECURITY_GRADE"] = "A";
        _parameters["quality_grade"] = "C";
        _parameters["minimum_grade"] = "B";

        var published = await PublishedAsync();

        Assert.Equal("C", published["CANDIDATE_ASSURANCE_GRADE"]);
        Assert.Equal("false", published["CANDIDATE_DEPLOYABLE"]);
    }

    /// <summary>A gate the project does not run is not waited for: the verdict is the one of the gates that ran.</summary>
    [Fact]
    public async Task AGateTheProjectDoesNotRun_IsLeftOut()
    {
        _env["APPLICATION_SECURITY_ENABLED"] = "false";
        _env["ANALYSIS_QUALITY_GRADE"] = "C";

        var published = await PublishedAsync();

        Assert.Equal("C", published["CANDIDATE_ASSURANCE_GRADE"]);
        Assert.Equal("true", published["CANDIDATE_DEPLOYABLE"]);
    }

    /// <summary>A gate that ran without a grade (incomplete, or an agent too old to publish it) never reads as passed:
    /// no grade is claimed and the candidate is not deployable, so the deployment asks for the approval.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("none")]
    [InlineData("Z")]
    public async Task AGateThatRanWithoutAGrade_LeavesTheCandidateUngradedAndNotDeployable(string securityGrade)
    {
        _env["ANALYSIS_QUALITY_GRADE"] = "A";
        _env["ANALYSIS_SECURITY_GRADE"] = securityGrade;

        var published = await PublishedAsync();

        // Every declared output is published (the executor refuses a function that leaves one unset): "none" is no
        // letter, so the release reads no grade from it.
        Assert.Equal("none", published["CANDIDATE_ASSURANCE_GRADE"]);
        Assert.Equal("false", published["CANDIDATE_DEPLOYABLE"]);
        Assert.Contains(_harness.Log, entry => entry.Line.Contains("security", StringComparison.Ordinal));
    }

    /// <summary>With no gate at all there is nothing to grade: neither a grade nor a verdict is claimed, so the release
    /// stays not qualified, as before.</summary>
    [Fact]
    public async Task NoGate_ClaimsNoGradeAndNoVerdict()
    {
        _env["APPLICATION_QUALITY_ENABLED"] = "false";
        _env["APPLICATION_SECURITY_ENABLED"] = "false";

        var published = await PublishedAsync();

        Assert.Equal("none", published["CANDIDATE_ASSURANCE_GRADE"]);
        Assert.Equal("none", published["CANDIDATE_DEPLOYABLE"]);
    }

    /// <summary>PLAN-006: the flaky tests the generic CI and QA named (handed up by the trigger steps) grade the candidate
    /// as the platform's own seal does, 1 to 10 B, 11 to 20 C, more F, and the worst grade wins.</summary>
    [Theory]
    [InlineData("A, B", "", "A", "B", "true")]
    [InlineData("A, B", "C", "D", "D", "true")]
    [InlineData("A, +11 more", "", "A", "C", "true")]
    [InlineData("A, +12 more", "B, C, D, E, F, G, H, I", "A", "F", "false")]
    public async Task TheFlakyTests_GradeTheCandidate(string unit, string integration, string gates, string expected, string deployable)
    {
        _env["ANALYSIS_QUALITY_GRADE"] = gates;
        _env["ANALYSIS_SECURITY_GRADE"] = "A";
        _env["UNIT_TEST_FLAKY_TESTS"] = unit;
        _env["QA_CURRENT_INTEGRATION_FLAKY_TESTS"] = integration;

        var published = await PublishedAsync();

        Assert.Equal(expected, published["CANDIDATE_ASSURANCE_GRADE"]);
        Assert.Equal(deployable, published["CANDIDATE_DEPLOYABLE"]);
        Assert.Contains(_harness.Log, entry => entry.Line.Contains("Flaky tests in unit", StringComparison.Ordinal));
    }

    /// <summary>A flaky test named by two suites counts once.</summary>
    [Fact]
    public async Task AFlakyTestNamedTwice_CountsOnce()
    {
        _env["ANALYSIS_QUALITY_GRADE"] = "A";
        _env["ANALYSIS_SECURITY_GRADE"] = "A";
        _env["UNIT_TEST_FLAKY_TESTS"] = "Ns.T.M";
        _env["QA_CURRENT_INTEGRATION_FLAKY_TESTS"] = "Ns.T.M";

        var published = await PublishedAsync();

        Assert.Equal("B", published["CANDIDATE_ASSURANCE_GRADE"]);
        Assert.Contains(_harness.Log, entry => entry.Line.Contains("flaky tests (1) B", StringComparison.Ordinal));
    }

    /// <summary>Without flaky tests the verdict is the gates' alone, as before PLAN-006.</summary>
    [Fact]
    public async Task NoFlakyTest_LeavesTheGatesVerdict()
    {
        _env["ANALYSIS_QUALITY_GRADE"] = "A";
        _env["ANALYSIS_SECURITY_GRADE"] = "A";

        var published = await PublishedAsync();

        Assert.Equal("A", published["CANDIDATE_ASSURANCE_GRADE"]);
        Assert.DoesNotContain(_harness.Log, entry => entry.Line.Contains("flaky", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("G")]
    [InlineData("b")]
    [InlineData("AB")]
    public async Task AThresholdThatIsNotAGrade_IsRefused(string minimum)
    {
        _env["ANALYSIS_QUALITY_GRADE"] = "A";
        _env["ANALYSIS_SECURITY_GRADE"] = "A";
        _parameters["minimum_grade"] = minimum;
        _env[PipelineFunctionVariables.ParametersJson] = JsonSerializer.Serialize(_parameters);

        var (result, variables) = await _harness.RunAsync(new GradeCandidateFromGatesFunction(), _env);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(PipelineFunctionOperationExecutor.FunctionError, result.FailureCode);
        Assert.Contains(minimum, result.FailureReason, StringComparison.Ordinal);
        Assert.Empty(variables);
    }

    [Fact]
    public void TheCatalog_DeclaresWhatTheFunctionPublishes() =>
        Assert.Equal(
            ["CANDIDATE_ASSURANCE_GRADE", "CANDIDATE_DEPLOYABLE"],
            PipelineFunctionCatalog.GradeCandidateFromGates.Outputs);

    /// <summary>User decision 2026-12-21: a Windows CI skipped for lack of a Windows agent caps the candidate at B, with its
    /// reason (application-candidate@10 sets CANDIDATE_GRADE_CAP and its reason); a worse grade stays worse.</summary>
    [Theory]
    [InlineData("A", "A", "B")]
    [InlineData("A", "B", "B")]
    [InlineData("A", "D", "D")]
    public async Task AGradeCap_IsTheBestGradeTheCandidateCanHave(string quality, string security, string expected)
    {
        _env["ANALYSIS_QUALITY_GRADE"] = quality;
        _env["ANALYSIS_SECURITY_GRADE"] = security;
        _parameters["grade_cap"] = "B";
        _parameters["grade_cap_reason"] = "windows-ci-skipped-without-agent";

        var published = await PublishedAsync();

        Assert.Equal(expected, published["CANDIDATE_ASSURANCE_GRADE"]);
        Assert.Equal("true", published["CANDIDATE_DEPLOYABLE"]);
        Assert.Contains(_harness.Log, entry => entry.Line.Contains("no Windows agent was online", StringComparison.Ordinal));
    }

    /// <summary>W6: a run told by hand that its Windows CI was skipped, or launched without the one its project declares, says
    /// that, not that an agent was missing.</summary>
    [Theory]
    [InlineData("windows-ci-declared-skipped", "the run was told that the Windows CI was skipped")]
    [InlineData("windows-ci-emptied-at-launch", "the run was launched without the Windows CI its project declares")]
    public async Task ACapDecidedAtTheLaunch_IsLoggedWithItsOwnReason(string reason, string expected)
    {
        _env["ANALYSIS_QUALITY_GRADE"] = "A";
        _env["ANALYSIS_SECURITY_GRADE"] = "A";
        _parameters["grade_cap"] = "B";
        _parameters["grade_cap_reason"] = reason;

        var published = await PublishedAsync();

        Assert.Equal("B", published["CANDIDATE_ASSURANCE_GRADE"]);
        Assert.Contains(_harness.Log, entry => entry.Line.Contains(expected, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("G", "a reason")]
    [InlineData("B", "")]
    public async Task AGradeCapThatIsNotAGrade_OrHasNoReason_FailsTheStep(string cap, string reason)
    {
        _env["ANALYSIS_QUALITY_GRADE"] = "A";
        _env["ANALYSIS_SECURITY_GRADE"] = "A";
        _parameters["grade_cap"] = cap;
        _parameters["grade_cap_reason"] = reason;
        _env[PipelineFunctionVariables.ParametersJson] = JsonSerializer.Serialize(_parameters);

        var (result, _) = await _harness.RunAsync(new GradeCandidateFromGatesFunction(), _env);

        Assert.NotEqual(0, result.ExitCode);
    }

    /// <summary>The cap travels as parameters only. A variable that an older agent ignores would publish an A; an agent
    /// whose catalog does not know the parameters refuses the step, so the candidate fails visibly instead.</summary>
    [Fact]
    public async Task AnAgentThatDoesNotKnowTheCap_RefusesTheStep_AndPublishesNoGrade()
    {
        var known = PipelineFunctionCatalog.GradeCandidateFromGates;
        var older = known with { Parameters = [.. known.Parameters.Where(parameter => !parameter.Name.StartsWith("grade_cap", StringComparison.Ordinal))] };
        var executor = new PipelineFunctionOperationExecutor([new GradeCandidateFromGatesFunction()], _ => older);
        _env["ANALYSIS_QUALITY_GRADE"] = "A";
        _env["ANALYSIS_SECURITY_GRADE"] = "A";
        _env["WORKSPACE"] = _harness.Workspace;
        _env[PipelineFunctionVariables.ParametersJson] = JsonSerializer.Serialize(
            new Dictionary<string, string> { ["grade_cap"] = "B", ["grade_cap_reason"] = "windows-ci-skipped-without-agent" });
        List<string> lines = [];

        var result = await executor.ExecuteAsync(
            known.Operation, known.Name, _env, 60, (line, _) => { lines.Add(line); return Task.CompletedTask; },
            TestContext.Current.CancellationToken);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(lines, line => line.Contains("no parameter 'grade_cap'", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("CANDIDATE_ASSURANCE_GRADE", StringComparison.Ordinal));
    }
}
