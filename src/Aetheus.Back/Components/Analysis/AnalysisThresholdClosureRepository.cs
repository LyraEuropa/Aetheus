// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Analysis;

/// <summary>
/// Decides whether a metric rule a report does not cross closes its open finding (N24-2). It does, with two exceptions:
/// - the other system's agent measured the same module on the wrong side of the rule in the same run (the worst decides);
/// - the rule compares with the previous measure and this system has none for the module: no comparison was made, so its
///   absence closes nothing. The next measure of that system has one.
/// </summary>
internal sealed class AnalysisThresholdClosureRepository(AppDbContext db)
{
    /// <summary>The forms, separators as stored, under which the module was published in the project.</summary>
    public async Task<List<string>> GetStoredModuleFormsAsync(AnalysisReport report, CancellationToken ct)
    {
        var module = AnalysisMetricIdentity.ModuleOf(report);
        if (module?.Contains('/') != true) return [];
        return await db.AnalysisReports.AsNoTracking()
            .Where(item => item.ProjectId == report.ProjectId && item.ScannerKey == report.ScannerKey)
            .Where(AnalysisMetricIdentity.SpeaksFor(module))
            .Select(item => (string.IsNullOrWhiteSpace(item.StepName) ? item.ReportPath : item.StepName)!)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<AnalysisThresholdDecision> DecideUncrossedRulesAsync(
        AnalysisReport report,
        IReadOnlyList<AnalysisUncrossedRule> rules,
        CancellationToken ct)
    {
        var fingerprints = rules.SelectMany(rule => rule.Fingerprints).Distinct(StringComparer.Ordinal).ToList();
        if (fingerprints.Count == 0) return new AnalysisThresholdDecision([], []);
        var open = await db.AnalysisFindings.AsNoTracking()
            .Where(finding => finding.ProjectId == report.ProjectId
                && finding.Status != AnalysisFindingStatus.Fixed
                && fingerprints.Contains(finding.Fingerprint))
            .Select(finding => new { finding.Id, finding.Fingerprint })
            .ToDictionaryAsync(finding => finding.Fingerprint, finding => finding.Id, StringComparer.Ordinal, ct)
            .ConfigureAwait(false);
        if (open.Count == 0) return new AnalysisThresholdDecision([], []);

        var crossedByTheOtherSystem = await CrossedByTheOtherSystemAsync(report, [.. open.Values], ct).ConfigureAwait(false);
        var closed = new HashSet<string>(StringComparer.Ordinal);
        var kept = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            // One module, one finding: the ones stored under several forms of its path are decided together.
            var stored = rule.Fingerprints.Where(open.ContainsKey).ToList();
            var isFixed = rule.WasJudged && !stored.Exists(fingerprint => crossedByTheOtherSystem.Contains(open[fingerprint]));
            (isFixed ? closed : kept).UnionWith(stored);
        }
        return new AnalysisThresholdDecision(closed, kept);
    }

    private async Task<HashSet<int>> CrossedByTheOtherSystemAsync(AnalysisReport report, List<int> findingIds, CancellationToken ct)
    {
        var other = await AnalysisOtherSystemReport.LatestIdAsync(
            db, report.PipelineRunId, report.Id, report.ScannerKey, AnalysisMetricIdentity.PublishedModuleOf(report),
            AnalysisMetricIdentity.PublishedModuleOf, ct).ConfigureAwait(false);
        if (other is null) return [];
        return (await db.AnalysisFindingOccurrences.AsNoTracking()
            .Where(occurrence => occurrence.AnalysisReportId == other && findingIds.Contains(occurrence.AnalysisFindingId))
            .Select(occurrence => occurrence.AnalysisFindingId)
            .ToListAsync(ct)
            .ConfigureAwait(false)).ToHashSet();
    }
}
