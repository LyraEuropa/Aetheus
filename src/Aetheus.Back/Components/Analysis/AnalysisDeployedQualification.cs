// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Analysis;

/// <summary>The release a project currently runs in production, with the verdict its assurance seal published and,
/// below A, the reasons the seal recorded (R-24).</summary>
internal sealed record DeployedRelease(
    int ProjectId,
    int ReleaseId,
    string Version,
    string? CommitHash,
    AnalysisGrade? AssuranceGrade,
    bool? Deployable,
    int? BlockingTestCount,
    int? PipelineRunId,
    int? PipelineRunNumber,
    IReadOnlyList<AnalysisGradeReasonDto> Reasons);

/// <summary>The newest sealed verdict of a release other than the deployed one (R-12, R-20, option B): what is
/// shown, marked old, when the deployed release carries none. <c>At</c> is when that release was published;
/// <c>Refused</c> is true when that verdict was a refusal (not deployable, shown as F with its blocking test count).</summary>
internal sealed record LastKnownVerdict(
    int ReleaseId,
    string Version,
    string? CommitHash,
    AnalysisGrade Grade,
    int? PipelineRunId,
    int? PipelineRunNumber,
    int? BlockingTestCount,
    DateTime? At,
    IReadOnlyList<AnalysisGradeReasonDto> Reasons,
    bool Refused);

/// <summary>
/// R-29: a project carries two grades. The <b>build grade</b> ("Note build", <see cref="AnalysisGradeSummaryDto.OverallGrade"/>)
/// is the grade of its latest finished graded run, lowered by its open findings: the one every list, menu, portfolio
/// and the Quality page header show as "the project's grade". The <b>deployed grade</b> ("Note déployée",
/// <see cref="AnalysisGradeSummaryDto.Qualification"/>) is the sealed assurance verdict of the release deployed in
/// production (R-12, R-20), F when the seal refused it, with the run that sealed it. R-24: a grade below A always
/// carries the reasons that lower it, never a bare letter.
/// </summary>
internal static class AnalysisDeployedQualification
{
    /// <summary>The letter a sealed verdict publishes: F when the seal refused the release (not deployable), else the
    /// seal's own letter; null when the release carries no verdict.</summary>
    internal static AnalysisGrade? VerdictGrade(bool? deployable, AnalysisGrade? assuranceGrade) =>
        deployable == false ? AnalysisGrade.F : assuranceGrade;

    /// <summary>The deployed grade of the deployed release (null when nothing is deployed). When the deployed release
    /// carries no sealed verdict, the <paramref name="lastKnown"/> verdict of an earlier release is shown instead,
    /// marked old (state <see cref="AnalysisQualificationState.DeployedLastKnownGrade"/>), never as the deployed
    /// release's own grade.</summary>
    internal static AnalysisQualificationDto Qualify(DeployedRelease? release, LastKnownVerdict? lastKnown = null)
    {
        if (release is null)
            return new AnalysisQualificationDto { State = AnalysisQualificationState.NothingDeployed };

        var (state, grade) = release switch
        {
            // The seal refused the release: F, whatever letter the seal's own letter holds.
            { Deployable: false } => (AnalysisQualificationState.DeployedNotDeployable, VerdictGrade(false, null)),
            { AssuranceGrade: { } sealedGrade } => (AnalysisQualificationState.DeployedSealed, (AnalysisGrade?)sealedGrade),
            _ => (AnalysisQualificationState.DeployedWithoutVerdict, null)
        };
        if (state == AnalysisQualificationState.DeployedWithoutVerdict && lastKnown is not null)
            return QualifyWithLastKnown(release, lastKnown);

        return new AnalysisQualificationDto
        {
            State = state,
            Grade = grade,
            Reasons = ReasonsOf(grade, state == AnalysisQualificationState.DeployedNotDeployable, release.BlockingTestCount, release.Reasons),
            ReleaseId = release.ReleaseId,
            ReleaseVersion = release.Version,
            PipelineRunId = release.PipelineRunId,
            PipelineRunNumber = release.PipelineRunNumber,
            BlockingTestCount = release.BlockingTestCount
        };
    }

    /// <summary>Builds the project grade from the build analysis (null when the project was never graded), the deployed
    /// grade and the open findings. The build letter is the analysis letter lowered by the findings (R-7: the findings
    /// line counts like every other line); a grade with no letter stays without one, since a findings letter alone does
    /// not grade a run. Null when there is neither an analysis nor a deployed letter to show. Both grades carry their
    /// reasons below A (R-24).</summary>
    /// <param name="scale">The settings of the findings in force for the project now: the line is computed when it is shown, so
    /// it follows them at once, unlike the grade of a run (PLAN-004).</param>
    internal static AnalysisGradeSummaryDto? Compose(
        AnalysisGradeSummaryDto? analysis, AnalysisQualificationDto deployed, AnalysisGradeFindingCountsDto openFindings,
        AnalysisFindingsScale scale)
    {
        ArgumentNullException.ThrowIfNull(deployed);
        ArgumentNullException.ThrowIfNull(openFindings);
        if (analysis is null && deployed.Grade is null) return null;

        var basis = analysis ?? new AnalysisGradeSummaryDto();
        var findings = AnalysisFindingsGrade.For(openFindings, scale);
        var lowered = basis.OverallGrade is { } overall && findings.Grade > overall;
        var grade = lowered ? findings.Grade : basis.OverallGrade;
        var limitingDomain = lowered ? null : basis.LimitingDomain;
        return basis with
        {
            OverallGrade = grade,
            LimitingDomain = limitingDomain,
            Findings = findings,
            Qualification = deployed,
            Reasons = BuildReasons(grade, lowered, limitingDomain, openFindings)
        };
    }

    // R-24: the reasons a build grade below A names: the open findings when they set the letter, else the limiting
    // domain of the run, else the run's own grade (no domain to name). None for an A or a grade without a letter.
    private static List<AnalysisGradeReasonDto> BuildReasons(
        AnalysisGrade? grade, bool loweredByFindings, AnalysisGradeDomain? limitingDomain, AnalysisGradeFindingCountsDto counts)
    {
        if (grade is not { } letter || letter == AnalysisGrade.A) return [];
        if (loweredByFindings)
            return [new AnalysisGradeReasonDto
            {
                Kind = AnalysisGradeReasonKind.OpenFindings,
                Grade = letter,
                Count = counts.Critical + counts.High + counts.Medium + counts.Low + counts.Info
            }];
        if (limitingDomain is { } domain)
            return [new AnalysisGradeReasonDto { Kind = AnalysisGradeReasonKind.LimitingDomain, Subject = domain.ToString(), Grade = letter }];
        return [new AnalysisGradeReasonDto { Kind = AnalysisGradeReasonKind.RunGrade, Grade = letter }];
    }

    // R-24: the reasons a seal recorded, or, for a letter below A whose release recorded none (published before the
    // reasons were kept), the one saying so: a refusal names its blocking test count, a letter the missing detail.
    private static IReadOnlyList<AnalysisGradeReasonDto> ReasonsOf(
        AnalysisGrade? grade, bool refused, int? blockingTestCount, IReadOnlyList<AnalysisGradeReasonDto> recorded)
    {
        if (grade is not { } letter || (letter == AnalysisGrade.A && !refused)) return [];
        if (recorded.Count > 0) return recorded;
        return refused
            ? [new AnalysisGradeReasonDto { Kind = AnalysisGradeReasonKind.NotDeployable, Count = blockingTestCount ?? 0 }]
            : [new AnalysisGradeReasonDto { Kind = AnalysisGradeReasonKind.SealWithoutDetail, Grade = letter }];
    }

    // The deployed release has no verdict: the last known one is the letter, the deployed release only names the
    // state. The run to open is the known verdict's, so the link leads to what produced the letter.
    private static AnalysisQualificationDto QualifyWithLastKnown(DeployedRelease release, LastKnownVerdict lastKnown) =>
        new()
        {
            State = AnalysisQualificationState.DeployedLastKnownGrade,
            Grade = lastKnown.Grade,
            Reasons = ReasonsOf(lastKnown.Grade, lastKnown.Refused, lastKnown.BlockingTestCount, lastKnown.Reasons),
            ReleaseId = release.ReleaseId,
            ReleaseVersion = release.Version,
            PipelineRunId = lastKnown.PipelineRunId,
            PipelineRunNumber = lastKnown.PipelineRunNumber,
            BlockingTestCount = lastKnown.BlockingTestCount,
            KnownReleaseVersion = lastKnown.Version,
            KnownAt = lastKnown.At
        };
}
