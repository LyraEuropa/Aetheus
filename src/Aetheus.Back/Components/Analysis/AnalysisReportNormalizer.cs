// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Analysis;

internal static class AnalysisReportNormalizer
{
    /// <summary>Reads a completed report into its findings, metrics or components, and returns what it closes once
    /// saved (<see cref="CloseAsync"/>): a closed finding points to the report that closed it, so the report must
    /// exist first.</summary>
    public static async Task<AnalysisFindingClosure> AddAsync(
        IAnalysisRepository repository,
        AnalysisReport report,
        AnalysisRunContext context,
        string content,
        DateTime now,
        CancellationToken ct)
    {
        if (report.IsTruncated)
            throw new BadRequestException("A truncated report cannot be published as passed or failed.");
        if (string.IsNullOrWhiteSpace(content))
            throw new BadRequestException("A completed scanner report cannot be empty.");
        if (report.Format == AnalysisReportFormat.NativeJson && report.Category == AnalysisCategory.Dast)
            return await AddFindingResultsAsync(repository, report, context, ZapAnalysisParser.Parse(content), now, ct).ConfigureAwait(false);
        if (report.Format == AnalysisReportFormat.NativeJson
            && string.Equals(report.ScannerKey, "eslint", StringComparison.OrdinalIgnoreCase))
            return await AddFindingResultsAsync(repository, report, context, EslintAnalysisParser.Parse(content), now, ct).ConfigureAwait(false);
        if (report.Format == AnalysisReportFormat.NativeJson
            && string.Equals(report.ScannerKey, "jscpd", StringComparison.OrdinalIgnoreCase))
        {
            var parsedJscpd = JscpdAnalysisParser.Parse(content);
            await AddMetricResultsAsync(repository, report, context, parsedJscpd.Metrics, now, ct).ConfigureAwait(false);
            // The clones and the crossed duplication rules are one report's findings, swept together.
            var thresholds = await EvaluateThresholdsAsync(repository, report, context, now, ct).ConfigureAwait(false);
            return await AddFindingResultsAsync(
                repository, report, context, [.. parsedJscpd.Findings, .. thresholds.Crossed], now, ct, thresholds.Uncrossed).ConfigureAwait(false);
        }
        if (report.Format == AnalysisReportFormat.NativeJson
            && string.Equals(report.ScannerKey, "eslint-complexity", StringComparison.OrdinalIgnoreCase))
        {
            var parsedComplexity = EslintComplexityAnalysisParser.Parse(content, context.Quality.Settings.Complexity.A);
            await AddMetricResultsAsync(repository, report, context, parsedComplexity.Metrics, now, ct).ConfigureAwait(false);
            // The functions above the threshold and the crossed complexity rules are one report's findings, swept together.
            var thresholds = await EvaluateThresholdsAsync(repository, report, context, now, ct).ConfigureAwait(false);
            var closure = await AddFindingResultsAsync(
                repository, report, context, [.. parsedComplexity.Findings, .. thresholds.Crossed], now, ct, thresholds.Uncrossed).ConfigureAwait(false);
            return closure with { ReportedOnEachMethod = thresholds.OnEachMethod };
        }
        if (report.Format == AnalysisReportFormat.MetricsJson)
        {
            await AddMetricResultsAsync(repository, report, context, AnalysisMetricParser.Parse(content), now, ct).ConfigureAwait(false);
            return await AddThresholdFindingsAsync(repository, report, context, now, ct).ConfigureAwait(false);
        }
        if (report.Format != AnalysisReportFormat.Sarif)
        {
            AddComponentResults(report, content);
            return AnalysisFindingClosure.None;
        }

        return await AddFindingResultsAsync(
            repository, report, context,
            MethodComplexityFindings.Over(SarifAnalysisParser.Parse(content, report.Category), context.Quality.Settings.Complexity.A), now, ct).ConfigureAwait(false);
    }

    /// <summary>Closes, once the report is saved, the findings its scanner no longer reports on the branch (for its
    /// own report path, or every path of the scanner when it found nothing to analyse) and the metric-rule findings
    /// it no longer crosses; each closed finding points to <paramref name="report"/>. Every report also closes the
    /// project's findings of the retired rules, whatever its scanner: no measure can close them any more.</summary>
    public static async Task CloseAsync(
        IAnalysisRepository repository,
        AnalysisReport report,
        AnalysisRunContext context,
        AnalysisFindingClosure closure,
        DateTime now,
        CancellationToken ct)
    {
        if (report.Id == 0)
            throw new InvalidOperationException("A report closes findings only once it is saved.");
        // First, so that the sweep below does not close them with a reason that is not theirs.
        await repository.CloseRetiredRuleFindingsAsync(context.ProjectId, report.Id, now, ct).ConfigureAwait(false);
        if (closure.ReportedOnEachMethod is { Count: > 0 } onEachMethod)
            await repository.MarkFindingsFixedAsync(
                context.ProjectId, onEachMethod, report.Id, now, ct, AnalysisFindingResolution.ReportedOnEachElement).ConfigureAwait(false);
        if (closure.StillObserved is { } stillObserved)
            await repository.MarkMissingFindingsFixedAsync(
                new AnalysisFindingSweep(
                    context.ProjectId, report.ScannerKey, report.Category, context.BranchName, report.ReportPath,
                    report.Id, closure.EveryReportPath, report.PipelineRunId),
                stillObserved, now, ct).ConfigureAwait(false);
        await repository.MarkFindingsFixedAsync(context.ProjectId, closure.NoLongerCrossed, report.Id, now, ct).ConfigureAwait(false);
        if (closure.Superseded is { Count: > 0 } superseded)
            await repository.MarkFindingsFixedAsync(
                context.ProjectId, superseded, report.Id, now, ct, AnalysisFindingResolution.NoLongerReported).ConfigureAwait(false);
    }

    private static async Task AddMetricResultsAsync(
        IAnalysisRepository repository,
        AnalysisReport report,
        AnalysisRunContext context,
        IReadOnlyList<ParsedAnalysisMetric> parsed,
        DateTime now,
        CancellationToken ct)
    {
        var baseline = await repository.GetBaselineMetricValuesAsync(
            context.ProjectId, BaselineBranch(context), context.PipelineRunId,
            report.ScannerKey, AnalysisMetricIdentity.PublishedModuleOf(report),
            parsed.Select(metric => metric.Key).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), ct).ConfigureAwait(false);
        foreach (var metric in parsed.DistinctBy(
            item => $"{item.Key}|{item.Scope}|{item.Language}|{item.FilePath}|{item.Symbol}", StringComparer.OrdinalIgnoreCase))
        {
            report.Metrics.Add(new AnalysisMetric
            {
                OrganizationId = context.OrganizationId,
                ProjectId = context.ProjectId,
                Key = metric.Key,
                Value = metric.Value,
                Unit = metric.Unit,
                Scope = metric.Scope,
                Language = metric.Language,
                FilePath = metric.FilePath,
                Symbol = metric.Symbol,
                ToolName = metric.ToolName,
                BaselineValue = baseline.TryGetValue(AnalysisMetricIdentity.Build(
                    metric.Key, metric.Scope, metric.Language, metric.FilePath, metric.Symbol), out var baselineValue)
                    ? baselineValue
                    : null,
                Direction = metric.Direction,
                CreatedAt = now
            });
        }
    }

    private static string BaselineBranch(AnalysisRunContext context) =>
        string.IsNullOrWhiteSpace(context.DefaultBranch) ? "main" : context.DefaultBranch;

    /// <summary>ADR-056: the metric rules the report's metrics cross, read against the thresholds in force, and what
    /// becomes of the findings of the rules they do not cross.</summary>
    private static async Task<(IReadOnlyList<ParsedAnalysisFinding> Crossed, AnalysisThresholdDecision Uncrossed, IReadOnlyList<string> OnEachMethod)> EvaluateThresholdsAsync(
        IAnalysisRepository repository,
        AnalysisReport report,
        AnalysisRunContext context,
        DateTime now,
        CancellationToken ct)
    {
        var policies = await AnalysisPolicyEngine.ResolveEffectivePoliciesAsync(
            repository, context, report.Category, now, ct).ConfigureAwait(false);
        var forms = await repository.GetStoredModuleFormsAsync(report, ct).ConfigureAwait(false);
        var outcome = AnalysisThresholdEvaluator.Evaluate(report, context, policies, forms);
        var decision = await repository.DecideUncrossedRulesAsync(
            report, outcome.Uncrossed, ct).ConfigureAwait(false);
        // A finding of the maximum complexity that was decided on stays: the decision is what lifts its rule's alert. The
        // others leave the place to the findings of their methods.
        var stored = await repository.GetFindingsByFingerprintsAsync(
            context.ProjectId, AnalysisFindingIdentityResolver.CandidateFingerprints(outcome.ReportedOnEachMethod), ct).ConfigureAwait(false);
        var decided = outcome.ReportedOnEachMethod.ToLookup(
            item => AnalysisFindingIdentityResolver.Resolve(stored, item)?.Status.IsDecision() == true);
        return (
            [.. outcome.Crossed, .. decided[true]],
            decision,
            [.. decided[false].SelectMany(item => item.FormerFingerprints.Append(item.Fingerprint))]);
    }

    /// <summary>A metrics report's crossed rules become findings, and the findings of the rules it no longer
    /// crosses are closed: by identity, never by sweeping the scanner, as several reports of one scanner
    /// (a coverage report per product) each speak for their own module only.</summary>
    private static async Task<AnalysisFindingClosure> AddThresholdFindingsAsync(
        IAnalysisRepository repository,
        AnalysisReport report,
        AnalysisRunContext context,
        DateTime now,
        CancellationToken ct)
    {
        var (crossed, uncrossed, onEachMethod) = await EvaluateThresholdsAsync(repository, report, context, now, ct).ConfigureAwait(false);
        if (crossed.Count > 0)
            await AddFindingResultsAsync(repository, report, context, crossed, now, ct).ConfigureAwait(false);
        return new AnalysisFindingClosure(
            null, uncrossed.Closed, Superseded: [.. crossed.SelectMany(finding => finding.FormerFingerprints)],
            ReportedOnEachMethod: onEachMethod);
    }

    internal static AnalysisFindingStatus? StandingDecisionStatus(AnalysisFinding finding, DateTime now) =>
        finding.Decisions
            .Where(decision => decision.RevokedAt == null && (decision.ExpiresAt == null || decision.ExpiresAt > now))
            .OrderByDescending(decision => decision.CreatedAt)
            .ThenByDescending(decision => decision.Id)
            .Select(decision => (AnalysisFindingStatus?)decision.Status)
            .FirstOrDefault();

    /// <summary>Records the report's findings and returns the closure that sweeps the ones its source no longer
    /// reports (a metrics report ignores it: it closes by rule identity only). The sweep leaves the metric-rule
    /// findings <paramref name="thresholds"/> keeps open.</summary>
    private static async Task<AnalysisFindingClosure> AddFindingResultsAsync(
        IAnalysisRepository repository,
        AnalysisReport report,
        AnalysisRunContext context,
        IReadOnlyList<ParsedAnalysisFinding> parsed,
        DateTime now,
        CancellationToken ct,
        AnalysisThresholdDecision? thresholds = null)
    {
        await repository.ReopenExpiredFindingDecisionsAsync(context.ProjectId, now, ct).ConfigureAwait(false);
        var baseline = await repository.GetBaselineFingerprintsAsync(
            context.ProjectId, BaselineBranch(context), context.PipelineRunId,
            report.ScannerKey, report.Category, ct).ConfigureAwait(false);
        var findings = new Dictionary<string, AnalysisFinding>(
            await repository.GetFindingsByFingerprintsAsync(
                context.ProjectId, AnalysisFindingIdentityResolver.CandidateFingerprints(parsed), ct).ConfigureAwait(false),
            StringComparer.Ordinal);
        // What the closing sweep treats as still seen: the fingerprints the findings are stored under, which are not
        // always the parsed ones (a vulnerability another scanner stored under an alias keeps its fingerprint).
        var fingerprints = new List<string>();

        foreach (var item in parsed.DistinctBy(finding => finding.LocationHash))
        {
            var finding = AnalysisFindingIdentityResolver.Resolve(findings, item);
            if (finding is null)
            {
                finding = new AnalysisFinding
                {
                    OrganizationId = context.OrganizationId,
                    ProjectId = context.ProjectId,
                    Fingerprint = item.Fingerprint,
                    FingerprintVersion = 2,
                    RuleId = item.RuleId,
                    Category = item.Category,
                    Severity = item.Severity,
                    Confidence = item.Confidence,
                    Cwe = item.Cwe,
                    Title = item.Title,
                    Message = item.Message,
                    HelpUri = item.HelpUri,
                    FirstSeenAt = now,
                    LastSeenAt = now
                };
                findings.Add(item.Fingerprint, finding);
            }
            else
            {
                finding.LastSeenAt = now;
                // The finding says what its latest occurrence says: a measured value or a wording that moved since
                // the first run must not keep showing the first one (Ats finding 5450 kept 2394 lines for 55).
                finding.Title = item.Title;
                finding.Message = item.Message;
                if (item.Severity > finding.Severity) finding.Severity = item.Severity;
                if (finding.Status == AnalysisFindingStatus.Fixed)
                {
                    // A fixed finding drops out of the active ones whatever was decided; when it
                    // comes back, the decision still standing (not revoked, not expired) applies
                    // again, otherwise it is open.
                    finding.Status = StandingDecisionStatus(finding, now) ?? AnalysisFindingStatus.Open;
                    finding.ResolvedAt = null;
                    finding.ResolvedByAnalysisReportId = null;
                    finding.ResolvedByPipelineRunId = null;
                    finding.Resolution = null;
                }
            }

            fingerprints.Add(finding.Fingerprint);
            report.Occurrences.Add(new AnalysisFindingOccurrence
            {
                AnalysisFinding = finding,
                LocationHash = item.LocationHash,
                ToolName = item.ToolName,
                ScannerKey = report.ScannerKey,
                RuleId = item.RuleId,
                FilePath = item.FilePath,
                StartLine = item.StartLine,
                EndLine = item.EndLine,
                Symbol = item.Symbol,
                Message = item.Message,
                BranchName = context.BranchName,
                CommitHash = context.CommitHash,
                IsNew = !AnalysisFindingIdentityResolver.WasInBaseline(baseline, item, finding)
            });
        }

        fingerprints.AddRange(thresholds?.KeptOpen ?? []);
        return new AnalysisFindingClosure(fingerprints, []);
    }

    private static void AddComponentResults(AnalysisReport report, string content)
    {
        IReadOnlyList<ParsedAnalysisComponent> parsed = report.Format switch
        {
            AnalysisReportFormat.CycloneDxJson or AnalysisReportFormat.CycloneDxXml
                => CycloneDxParser.Parse(content, report.Format),
            AnalysisReportFormat.SpdxJson => SpdxJsonParser.Parse(content),
            _ => throw new BadRequestException($"Report format {report.Format} is not handled by an analysis adapter.")
        };

        foreach (var component in parsed.DistinctBy(
            item => item.PackageUrl ?? $"{item.Name}|{item.Version}", StringComparer.OrdinalIgnoreCase))
        {
            report.Components.Add(new AnalysisComponent
            {
                OrganizationId = report.OrganizationId,
                ProjectId = report.ProjectId,
                Name = Truncate(component.Name, 500),
                Version = Truncate(component.Version, 200),
                PackageUrl = TruncateNullable(component.PackageUrl, 2000),
                ComponentType = TruncateNullable(component.ComponentType, 100),
                LicensesJson = JsonSerializer.Serialize(component.Licenses),
                Hash = TruncateNullable(component.Hash, 256),
                IsDirect = component.IsDirect
            });
        }
    }

    private static string Truncate(string value, int maxLength) => value.Length <= maxLength ? value : value[..maxLength];
    private static string? TruncateNullable(string? value, int maxLength) => value is null ? null : Truncate(value, maxLength);
}
