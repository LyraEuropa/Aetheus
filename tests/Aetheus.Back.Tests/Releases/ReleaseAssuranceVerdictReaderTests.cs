// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Releases;
using NSubstitute;

namespace Aetheus.Back.Tests.Releases;

public class ReleaseAssuranceVerdictReaderTests
{
    private readonly IPipelineRepository _repo = Substitute.For<IPipelineRepository>();

    private void Outputs(params string?[] jsons) =>
        _repo.GetSuccessfulStepOutputsAsync(42, Arg.Any<CancellationToken>())
            .Returns(jsons.Select((json, i) => new StepOutputProjection("AssuranceSeal", $"step{i}", json)).ToList());

    [Fact]
    public async Task WithoutARepository_ThereIsNoVerdict()
    {
        Assert.Null(await ReleaseAssuranceVerdictReader.ReadAsync(null, 42, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ARunWithoutTheSealVariables_HasNoVerdict()
    {
        Outputs("""{"OTHER":"1"}""", null);

        Assert.Null(await ReleaseAssuranceVerdictReader.ReadAsync(_repo, 42, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task NoStepOutputsAtAll_HasNoVerdict()
    {
        _repo.GetSuccessfulStepOutputsAsync(42, Arg.Any<CancellationToken>()).Returns((List<StepOutputProjection>)null!);

        Assert.Null(await ReleaseAssuranceVerdictReader.ReadAsync(_repo, 42, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheSealVariables_AreReadIntoGradeDeployabilityAndBlockingCount()
    {
        Outputs("""{"candidate_assurance_grade":"b","CANDIDATE_DEPLOYABLE":"false","CANDIDATE_BLOCKING_TESTS":"A.T1, B.T2,,"}""");

        var verdict = await ReleaseAssuranceVerdictReader.ReadAsync(_repo, 42, TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisGrade.B, verdict!.Grade);
        Assert.False(verdict.Deployable);
        Assert.Equal(2, verdict.BlockingTestCount);
    }

    /// <summary>PIPE-28: a suite with failures is an F that is not deployable, whatever the letter an older candidate template
    /// or agent sealed, and whichever step published the failure (here the second run of the same suite).</summary>
    [Fact]
    public async Task PIPE28_FailedTests_AreAnFThatIsNotDeployable_AndNamed()
    {
        Outputs(
            """{"CANDIDATE_ASSURANCE_GRADE":"A","CANDIDATE_DEPLOYABLE":"true","UNIT_TEST_GATE_STATUS":"0"}""",
            """{"UNIT_TEST_GATE_STATUS":"1","UNIT_TEST_FAILED_TESTS":"Ats.LogoTests.Moves"}""");

        var verdict = await ReleaseAssuranceVerdictReader.ReadAsync(_repo, 42, TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisGrade.F, verdict!.Grade);
        Assert.False(verdict.Deployable);
        Assert.Equal(1, verdict.BlockingTestCount);
        var reason = Assert.Single(verdict.Reasons!, reason => reason.Kind == AnalysisGradeReasonKind.FailedTests);
        Assert.Equal("unit", reason.Subject);
        Assert.Equal("Ats.LogoTests.Moves", reason.Detail);
    }

    [Fact]
    public async Task TheFirstStepToPublishAVariable_Wins()
    {
        Outputs("""{"CANDIDATE_ASSURANCE_GRADE":"A"}""", """{"CANDIDATE_ASSURANCE_GRADE":"E","CANDIDATE_DEPLOYABLE":"true"}""");

        var verdict = await ReleaseAssuranceVerdictReader.ReadAsync(_repo, 42, TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisGrade.A, verdict!.Grade);
        Assert.True(verdict.Deployable);
        Assert.Null(verdict.BlockingTestCount);
        Assert.Empty(verdict.Reasons!);
    }

    [Fact]
    public async Task UnreadableValues_LeaveTheirPartOfTheVerdictUnknown()
    {
        Outputs("""{"CANDIDATE_DEPLOYABLE":"maybe","CANDIDATE_ASSURANCE_GRADE":"Z"}""");

        var verdict = await ReleaseAssuranceVerdictReader.ReadAsync(_repo, 42, TestContext.Current.CancellationToken);

        Assert.Null(verdict!.Grade);
        Assert.Null(verdict.Deployable);
        Assert.Null(verdict.BlockingTestCount);
        Assert.Empty(verdict.Reasons!);
    }

    [Fact]
    public async Task R24_TheProdCase_OneFlakyTestOfTheIntegrationSuite_IsKeptAsTheReasonOfTheB()
    {
        // Candidate #356 (run 3377): CANDIDATE_ASSURANCE_GRADE=B, one flaky test of the QA integration suite.
        Outputs(
            """{"CANDIDATE_ASSURANCE_GRADE":"B","CANDIDATE_DEPLOYABLE":"true","CANDIDATE_BLOCKING_TESTS":""}""",
            """{"QA_CURRENT_INTEGRATION_FLAKY_TESTS":"Aetheus.Back.IntegrationTests.HubRefusalLoggingIntegrationTests.OtherHubException_StaysAnErrorLine","UNIT_TEST_FLAKY_TESTS":""}""");

        var verdict = await ReleaseAssuranceVerdictReader.ReadAsync(_repo, 42, TestContext.Current.CancellationToken);

        var reason = Assert.Single(verdict!.Reasons!);
        Assert.Equal(AnalysisGradeReasonKind.FlakyTests, reason.Kind);
        Assert.Equal("currentIntegration", reason.Subject);
        Assert.Equal("Aetheus.Back.IntegrationTests.HubRefusalLoggingIntegrationTests.OtherHubException_StaysAnErrorLine", reason.Detail);
        Assert.Equal(1, reason.Count);
    }

    [Theory]
    [InlineData("UNIT_TEST_FLAKY_TESTS", "unit")]
    [InlineData("QA_CURRENT_INTEGRATION_FLAKY_TESTS", "currentIntegration")]
    [InlineData("QA_CURRENT_E2E_FLAKY_TESTS", "currentE2E")]
    [InlineData("QA_PREVIOUS_INTEGRATION_FLAKY_TESTS", "previousIntegration")]
    [InlineData("QA_PREVIOUS_E2E_FLAKY_TESTS", "previousE2E")]
    public async Task R24_EveryFlakyVariableThePipelinesPublish_NamesItsSuiteWithTheNameOfTheSealedContract(string variable, string suite)
    {
        // The five variables published by .pipeline/aetheus-ci.yaml and aetheus-qa.yaml (and carried by the nightly
        // reuse step); each suite name is the key of AssuranceTestOutcomes, which the front localizes as GradeSuite{Name}.
        Outputs($$"""{"CANDIDATE_ASSURANCE_GRADE":"B","{{variable}}":"X.Y.Z"}""");

        var verdict = await ReleaseAssuranceVerdictReader.ReadAsync(_repo, 42, TestContext.Current.CancellationToken);

        var reason = Assert.Single(verdict!.Reasons!);
        Assert.Equal(AnalysisGradeReasonKind.FlakyTests, reason.Kind);
        Assert.Equal(suite, reason.Subject);
    }

    [Fact]
    public async Task R24_FlakyListsAreCounted_WithTheirMoreTail_AndEachSuiteKeepsItsOwnReason()
    {
        Outputs("""{"CANDIDATE_ASSURANCE_GRADE":"C","UNIT_TEST_FLAKY_TESTS":"A.T1, B.T2, +9 more","QA_CURRENT_E2E_FLAKY_TESTS":"E.T1"}""");

        var verdict = await ReleaseAssuranceVerdictReader.ReadAsync(_repo, 42, TestContext.Current.CancellationToken);

        Assert.Equal(2, verdict!.Reasons!.Count);
        Assert.Equal(1, verdict.Reasons.Single(reason => reason.Subject == "currentE2E").Count);
        Assert.Equal(11, verdict.Reasons.Single(reason => reason.Subject == "unit").Count);
    }

    [Fact]
    public async Task R24_FailedRequiredTestsAndGateGradesBelowA_AreReasons_ARefusalNamesItselfOnlyWhenNothingElseDoes()
    {
        Outputs("""{"CANDIDATE_ASSURANCE_GRADE":"F","CANDIDATE_DEPLOYABLE":"false","CANDIDATE_BLOCKING_TESTS":"currentIntegration=Failed,unit=Unavailable","ANALYSIS_SECURITY_GRADE":"C","ANALYSIS_QUALITY_GRADE":"A"}""");

        var verdict = await ReleaseAssuranceVerdictReader.ReadAsync(_repo, 42, TestContext.Current.CancellationToken);

        var failed = verdict!.Reasons!.Where(reason => reason.Kind == AnalysisGradeReasonKind.FailedTests).ToList();
        Assert.Equal(["currentIntegration", "unit"], failed.Select(reason => reason.Subject));
        Assert.Equal(["Failed", "Unavailable"], failed.Select(reason => reason.Detail));
        var analysis = Assert.Single(verdict.Reasons!, reason => reason.Kind == AnalysisGradeReasonKind.AnalysisGrade);
        Assert.Equal("security", analysis.Subject);
        Assert.Equal(AnalysisGrade.C, analysis.Grade);
        Assert.DoesNotContain(verdict.Reasons!, reason => reason.Kind == AnalysisGradeReasonKind.NotDeployable);

        Outputs("""{"CANDIDATE_ASSURANCE_GRADE":"A","CANDIDATE_DEPLOYABLE":"false"}""");
        var refused = await ReleaseAssuranceVerdictReader.ReadAsync(_repo, 42, TestContext.Current.CancellationToken);
        Assert.Equal(AnalysisGradeReasonKind.NotDeployable, Assert.Single(refused!.Reasons!).Kind);
    }

    [Fact]
    public async Task R24_ALetterBelowA_WhoseVariablesNameNothing_IsNeverStoredWithoutAReason()
    {
        Outputs("""{"CANDIDATE_ASSURANCE_GRADE":"B"}""");

        var verdict = await ReleaseAssuranceVerdictReader.ReadAsync(_repo, 42, TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisGradeReasonKind.SealWithoutDetail, Assert.Single(verdict!.Reasons!).Kind);
    }

    /// <summary>User decision 2026-12-21: the candidate capped at B because its Windows CI was skipped publishes the cap and
    /// its reason on the skipped step; the release keeps them, it does not say that it kept no detail.</summary>
    [Fact]
    public async Task AGradeCap_IsTheReasonOfTheB()
    {
        Outputs(
            """{"CANDIDATE_GRADE_CAP":"B","CANDIDATE_GRADE_CAP_REASON":"windows-ci-skipped-without-agent"}""",
            """{"CANDIDATE_ASSURANCE_GRADE":"B","CANDIDATE_DEPLOYABLE":"true"}""");

        var verdict = await ReleaseAssuranceVerdictReader.ReadAsync(_repo, 42, TestContext.Current.CancellationToken);

        var reason = Assert.Single(verdict!.Reasons!);
        Assert.Equal("GradeCapped", reason.Kind.ToString());
        Assert.Equal(AnalysisGrade.B, reason.Grade);
        Assert.Equal("windows-ci-skipped-without-agent", reason.Detail);
    }
}
