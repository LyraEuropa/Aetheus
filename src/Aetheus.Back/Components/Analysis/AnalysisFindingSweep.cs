// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Analysis;

/// <summary>
/// The source a saved report speaks for when it closes the findings its scanner no longer reports: the project, the
/// scanner and category, the branch, and the report path (one step can publish one report per SARIF file under the
/// same scanner key, each speaking for its own file). A scanner that found nothing to analyse
/// (<see cref="EveryReportPath"/>, a not-applicable report) speaks for every report path of that scanner: none of its
/// earlier findings can still stand. <see cref="ClosingReportId"/> is the saved report each closed finding points to.
/// With <see cref="PipelineRunId"/>, a finding the other system's agent reports in that run for the same file stays.
/// </summary>
public sealed record AnalysisFindingSweep(
    int ProjectId,
    string ScannerKey,
    AnalysisCategory Category,
    string? BranchName,
    string? ReportPath,
    int ClosingReportId,
    bool EveryReportPath = false,
    int? PipelineRunId = null);

/// <summary>
/// What a report closes once it is saved (the closing report must exist to be referenced): the findings its scanner
/// no longer reports (<see cref="StillObserved"/> lists the fingerprints it still reports; null when the report
/// carries no finding sweep, a metrics or component report), the metric-rule findings it no longer crosses, and those
/// <see cref="Superseded"/> by the one finding of their module (N24-2: one finding per separator form), and those of a
/// maximum complexity whose methods are findings of their own (<see cref="ReportedOnEachMethod"/>).
/// </summary>
internal sealed record AnalysisFindingClosure(
    IReadOnlyCollection<string>? StillObserved,
    IReadOnlyCollection<string> NoLongerCrossed,
    bool EveryReportPath = false,
    IReadOnlyCollection<string>? Superseded = null,
    IReadOnlyCollection<string>? ReportedOnEachMethod = null)
{
    public static readonly AnalysisFindingClosure None = new(null, []);

    /// <summary>The scanner ran and found no source it analyses: every finding it reported on the branch is gone.</summary>
    public static readonly AnalysisFindingClosure ScannerNotApplicable = new([], [], EveryReportPath: true);
}
