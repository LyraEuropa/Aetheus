// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Analysis;

internal sealed class AnalysisInsightsRepository(AppDbContext db)
{
    public Task<AnalysisTrackingProject?> GetTrackingProjectAsync(int projectId, CancellationToken ct) =>
        db.AnalysisTrackingProjects.FirstOrDefaultAsync(item => item.ProjectId == projectId, ct);

    public Task<List<AnalysisTrackingProject>> GetActiveTrackingProjectsAsync(int limit, CancellationToken ct) =>
        db.AnalysisTrackingProjects
            .Where(item => item.Active)
            .OrderBy(item => item.LastSyncAt)
            .Take(Math.Clamp(limit, 1, 1000))
            .ToListAsync(ct);

    public async Task SaveTrackingSnapshotAsync(
        AnalysisTrackingProject trackingProject,
        IReadOnlyCollection<AnalysisVulnerabilityObservation> observations,
        CancellationToken ct)
    {
        if (trackingProject.Id == 0) db.AnalysisTrackingProjects.Add(trackingProject);
        if (observations.Count > 0) db.AnalysisVulnerabilityObservations.AddRange(observations);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<(List<AnalysisVulnerabilityObservation> Items, int TotalCount)> GetVulnerabilityObservationsAsync(
        int projectId,
        PaginationRequest request,
        CancellationToken ct)
    {
        var (page, pageSize) = request.Normalize();
        var query = db.AnalysisVulnerabilityObservations.AsNoTracking().Where(item => item.ProjectId == projectId);
        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var search = request.Search.Trim().ToLowerInvariant();
            // A null package URL never matches (NULL LIKE is not true): no per-row COALESCE needed.
            query = query.Where(item => item.VulnerabilityId.ToLower().Contains(search)
                || item.ComponentName.ToLower().Contains(search)
                || (item.PackageUrl != null && item.PackageUrl.ToLower().Contains(search)));
        }
        // Every observation of a snapshot shares its ObservedAt, and a severity or an id repeats: the id as the
        // last key keeps a page from repeating or skipping rows of the next one.
        var ordered = (request.SortBy, request.SortDescending) switch
        {
            ("Severity", false) => query.OrderBy(item => item.Severity),
            ("Severity", true) => query.OrderByDescending(item => item.Severity),
            ("VulnerabilityId", false) => query.OrderBy(item => item.VulnerabilityId),
            ("VulnerabilityId", true) => query.OrderByDescending(item => item.VulnerabilityId),
            ("ObservedAt", false) => query.OrderBy(item => item.ObservedAt),
            _ => query.OrderByDescending(item => item.ObservedAt)
        };
        var items = await ordered.ThenByKey(item => item.Id, descending: true)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct).ConfigureAwait(false);
        var total = await query.CountGivenPageAsync(page, pageSize, items.Count, ct).ConfigureAwait(false);
        return (items, total);
    }

    public async Task<(int Count, long Bytes)> GetProjectIngestUsageAsync(
        int projectId,
        DateTime since,
        CancellationToken ct)
    {
        var query = db.AnalysisReports.AsNoTracking()
            .Where(report => report.ProjectId == projectId && report.CreatedAt >= since);
        return (await query.CountAsync(ct).ConfigureAwait(false),
            await query.SumAsync(report => (long?)report.ContentSize, ct).ConfigureAwait(false) ?? 0);
    }

    public async Task<AnalysisOperationalSnapshot> GetOperationalSnapshotAsync(DateTime since, CancellationToken ct)
    {
        var tracking = await db.AnalysisTrackingProjects.AsNoTracking()
            .Where(item => item.Active)
            .Select(item => new AnalysisTrackingHealthRow(
                item.OrganizationId, item.ProjectId, item.SyncStatus, item.LastSyncAt, item.LastError))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        // Use only current reports because stored capabilities persist after a server goes offline
        // or retires and must not generate ongoing workspace alerts.
        var servers = await db.Servers.AsNoTracking()
            .Where(server => server.ScannerCapabilitiesJson != null && server.LastHeartbeat >= since)
            .Select(server => new AnalysisServerHealthRow(
                server.OrganizationId, server.Id, server.Name, server.ScannerCapabilitiesJson))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var storage = await db.AnalysisReports.AsNoTracking()
            .Where(report => report.CreatedAt >= since)
            .GroupBy(report => new { report.OrganizationId, report.ProjectId })
            .Select(group => new AnalysisStorageHealthRow(
                group.Key.OrganizationId, group.Key.ProjectId, group.Count(), group.Sum(report => report.ContentSize)))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return new AnalysisOperationalSnapshot(tracking, servers, storage);
    }

    public async Task MarkMissingFindingsFixedAsync(
        AnalysisFindingSweep sweep,
        IReadOnlyCollection<string> observedFingerprints,
        DateTime now,
        CancellationToken ct)
    {
        var (projectId, scannerKey, category, branchName, reportPath, closingReportId, everyReportPath, runId) = sweep;
        // A report only speaks for its own source: one step can publish one report per SARIF file under the
        // same scanner key, so the sweep covers the findings an earlier report of the same file carried, never
        // those of another file of the same run or project. A scanner that found nothing to analyse speaks for
        // every file it ever reported (a language gone from the repository takes all its findings with it).
        // A file is one source whichever separators its path was written with.
        var slashPath = AnalysisMetricIdentity.WithSlashes(reportPath);
        var candidates = await db.AnalysisFindings
            .Where(finding => finding.ProjectId == projectId
                && finding.Category == category
                // A finding the scanner no longer sees is fixed whatever was decided on it
                // (accepted, false positive, mitigated); its decisions stay in its history.
                && finding.Status != AnalysisFindingStatus.Fixed
                && !observedFingerprints.Contains(finding.Fingerprint)
                && finding.Occurrences.Any(occurrence => occurrence.ScannerKey == scannerKey
                    && occurrence.BranchName == branchName
                    && (everyReportPath || (occurrence.AnalysisReport.ReportPath == null
                        ? null
                        : occurrence.AnalysisReport.ReportPath.Replace("\\", "/")) == slashPath)))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (candidates.Count == 0) return;

        var candidateIds = candidates.Select(item => item.Id).ToList();
        var historicalSources = await db.AnalysisFindingOccurrences.AsNoTracking()
            .Where(occurrence => candidateIds.Contains(occurrence.AnalysisFindingId)
                && occurrence.BranchName == branchName
                && occurrence.AnalysisFinding.Category == category)
            .Select(occurrence => new { occurrence.ScannerKey, occurrence.AnalysisReport.ReportPath })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var otherSources = historicalSources
            .Where(source => !(string.Equals(source.ScannerKey, scannerKey, StringComparison.OrdinalIgnoreCase)
                && (everyReportPath || string.Equals(
                    AnalysisMetricIdentity.WithSlashes(source.ReportPath), slashPath, StringComparison.Ordinal))))
            .Select(source => (source.ScannerKey, ReportPath: AnalysisMetricIdentity.WithSlashes(source.ReportPath)))
            .ToHashSet();
        var otherScannerKeys = otherSources.Select(source => source.ScannerKey).Distinct().ToList();
        var latestReports = await db.AnalysisReports.AsNoTracking()
            .Where(report => report.ProjectId == projectId
                && report.Category == category
                && report.BranchName == branchName
                && otherScannerKeys.Contains(report.ScannerKey))
            .GroupBy(report => new { report.ScannerKey, report.ReportPath })
            .Select(group => new
            {
                group.Key.ScannerKey,
                group.Key.ReportPath,
                Id = group
                    .OrderByDescending(report => report.CompletedAt)
                    .ThenByDescending(report => report.Id)
                    .Select(report => report.Id)
                    .First(),
                CompletedAt = group.Max(report => report.CompletedAt)
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        // One latest report per file: the newest of the separator forms of its path.
        var latestReportIds = latestReports
            .GroupBy(report => (report.ScannerKey, ReportPath: AnalysisMetricIdentity.WithSlashes(report.ReportPath)))
            .Where(source => otherSources.Contains(source.Key))
            .Select(source => source.OrderByDescending(report => report.CompletedAt)
                .ThenByDescending(report => report.Id)
                .First().Id)
            .ToList();
        // The same file analysed on both systems in this run: what the other one still reports is not fixed.
        if (!everyReportPath && await AnalysisOtherSystemReport.LatestIdAsync(
            db, runId, closingReportId, scannerKey, reportPath, report => report.ReportPath, ct).ConfigureAwait(false) is { } otherSystem)
            latestReportIds.Add(otherSystem);
        var stillObservedByAnotherSource = (await db.AnalysisFindingOccurrences.AsNoTracking()
            .Where(occurrence => latestReportIds.Contains(occurrence.AnalysisReportId)
                && candidateIds.Contains(occurrence.AnalysisFindingId))
            .Select(occurrence => occurrence.AnalysisFindingId)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false)).ToHashSet();
        foreach (var finding in candidates)
        {
            if (stillObservedByAnotherSource.Contains(finding.Id)) continue;
            finding.Status = AnalysisFindingStatus.Fixed;
            finding.ResolvedAt = now;
            finding.ResolvedByAnalysisReportId = closingReportId;
            finding.ResolvedByPipelineRunId = null;
            finding.Resolution = everyReportPath
                ? AnalysisFindingResolution.ScannerFoundNothingToAnalyse
                : AnalysisFindingResolution.NoLongerReported;
            finding.UpdatedAt = now;
        }
        if (db.ChangeTracker.HasChanges()) await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task MarkFindingsFixedAsync(
        int projectId,
        IReadOnlyCollection<string> fingerprints,
        int closingReportId,
        DateTime now,
        CancellationToken ct,
        AnalysisFindingResolution resolution = AnalysisFindingResolution.MetricRuleNoLongerCrossed)
    {
        if (fingerprints.Count == 0) return;
        var findings = await db.AnalysisFindings
            .Where(finding => finding.ProjectId == projectId
                && finding.Status != AnalysisFindingStatus.Fixed
                && fingerprints.Contains(finding.Fingerprint))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        await CloseAsync(findings, closingReportId, now, resolution, ct).ConfigureAwait(false);
    }

    /// <summary>Closes the project's findings of the retired system rules (REG-27), decided on or not.</summary>
    public async Task CloseRetiredRuleFindingsAsync(int projectId, int closingReportId, DateTime now, CancellationToken ct)
    {
        var retired = AnalysisDefaultPolicyCatalog.RetiredPolicyKeys
            .Select(key => AnalysisThresholdFindings.RulePrefix + key).ToList();
        var findings = await db.AnalysisFindings
            .Where(finding => finding.ProjectId == projectId
                && finding.Status != AnalysisFindingStatus.Fixed
                && retired.Contains(finding.RuleId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        await CloseAsync(findings, closingReportId, now, AnalysisFindingResolution.RuleRetired, ct).ConfigureAwait(false);
    }

    private async Task CloseAsync(
        List<AnalysisFinding> findings, int closingReportId, DateTime now, AnalysisFindingResolution resolution, CancellationToken ct)
    {
        foreach (var finding in findings)
        {
            finding.Status = AnalysisFindingStatus.Fixed;
            finding.ResolvedAt = now;
            finding.ResolvedByAnalysisReportId = closingReportId;
            finding.ResolvedByPipelineRunId = null;
            finding.Resolution = resolution;
            finding.UpdatedAt = now;
        }
        if (db.ChangeTracker.HasChanges()) await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The previous value of each metric of a report, keyed by <see cref="AnalysisMetricIdentity.Build"/>: read in the
    /// newest successful run of the baseline branch where the same scanner measured the same module
    /// (<see cref="AnalysisMetricIdentity.ModuleOf(string?, string?)"/>) on the same system: two systems do not
    /// measure the same code alike (95.03 on Linux, 94.80 on Windows), so the gap between them is no degradation.
    /// The system is not stored, it is read from the separators of <paramref name="module"/>, the module as published
    /// (<see cref="AnalysisMetricIdentity.IsWindowsForm"/>). Another scanner, or another module of the
    /// same scanner (a coverage or mutation report of another product), never stands for this one: a metric whose
    /// module was never measured before has no previous value, it is a first measurement, not a fall from the other
    /// module's figure.
    /// </summary>
    public async Task<Dictionary<string, double>> GetBaselineMetricValuesAsync(
        int projectId,
        string baselineBranch,
        int currentRunId,
        string scannerKey,
        string? module,
        IReadOnlyCollection<string> keys,
        CancellationToken ct)
    {
        if (keys.Count == 0) return [];
        var measures = db.AnalysisReports.AsNoTracking()
            .Where(report => report.ProjectId == projectId && report.ScannerKey == scannerKey)
            .Where(AnalysisMetricIdentity.SpeaksFor(module))
            .Where(AnalysisMetricIdentity.IsFromTheSystemOf(module));
        var baselineRunId = await measures
            .Where(report => report.PipelineRunId != null
                && report.PipelineRunId != currentRunId
                && report.BranchName == baselineBranch
                // PIPE-28: a run whose tests failed ends Success, and what it measured (a partial coverage) is no reference.
                && report.PipelineRun!.Status == PipelineStatus.Success && !report.PipelineRun.ResultRefused
                && report.Metrics.Any(metric => keys.Contains(metric.Key)))
            .OrderByDescending(report => report.CompletedAt)
            .Select(report => report.PipelineRunId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (!baselineRunId.HasValue) return [];
        var metrics = await measures
            .Where(report => report.PipelineRunId == baselineRunId)
            .SelectMany(report => report.Metrics)
            .Where(metric => keys.Contains(metric.Key))
            .OrderByDescending(metric => metric.CreatedAt)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return metrics.GroupBy(metric => AnalysisMetricIdentity.Build(
                metric.Key, metric.Scope, metric.Language, metric.FilePath, metric.Symbol),
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Value, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<(List<AnalysisMetric> Items, int TotalCount)> GetMetricsAsync(
        int projectId,
        AnalysisMetricPaginationRequest request,
        CancellationToken ct)
    {
        var (page, pageSize) = request.Normalize();
        var query = db.AnalysisMetrics.AsNoTracking().Where(metric => metric.ProjectId == projectId);
        if (!string.IsNullOrWhiteSpace(request.Key)) query = query.Where(metric => metric.Key == request.Key);
        if (!string.IsNullOrWhiteSpace(request.Language)) query = query.Where(metric => metric.Language == request.Language);
        if (!string.IsNullOrWhiteSpace(request.Branch)) query = query.Where(metric => metric.AnalysisReport.BranchName == request.Branch);
        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var search = request.Search.Trim().ToLowerInvariant();
            query = query.Where(metric => metric.Key.ToLower().Contains(search)
                || metric.ToolName.ToLower().Contains(search)
                || (metric.FilePath ?? string.Empty).ToLower().Contains(search));
        }
        if (request.LatestReportOnly)
        {
            var latestReportId = await query
                .OrderByDescending(metric => metric.AnalysisReport.CompletedAt)
                .ThenByDescending(metric => metric.AnalysisReportId)
                .Select(metric => (int?)metric.AnalysisReportId)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (!latestReportId.HasValue) return ([], 0);
            query = query.Where(metric => metric.AnalysisReportId == latestReportId.Value);
        }
        var total = await query.CountAsync(ct).ConfigureAwait(false);
        query = (request.SortBy, request.SortDescending) switch
        {
            ("Key", false) => query.OrderBy(metric => metric.Key),
            ("Key", true) => query.OrderByDescending(metric => metric.Key),
            ("Value", false) => query.OrderBy(metric => metric.Value),
            ("Value", true) => query.OrderByDescending(metric => metric.Value),
            ("CreatedAt", false) => query.OrderBy(metric => metric.CreatedAt),
            _ => query.OrderByDescending(metric => metric.CreatedAt)
        };
        return (await query.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct).ConfigureAwait(false), total);
    }

    public async Task<(List<AnalysisComponent> Items, int TotalCount)> GetComponentsAsync(
        int projectId,
        AnalysisComponentPaginationRequest request,
        CancellationToken ct)
    {
        var (page, pageSize) = request.Normalize();
        var query = db.AnalysisComponents.AsNoTracking().Where(component => component.ProjectId == projectId);
        if (!string.IsNullOrWhiteSpace(request.ComponentType)) query = query.Where(component => component.ComponentType == request.ComponentType);
        if (!string.IsNullOrWhiteSpace(request.Branch)) query = query.Where(component => component.AnalysisReport.BranchName == request.Branch);
        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var search = request.Search.Trim().ToLowerInvariant();
            query = query.Where(component => component.Name.ToLower().Contains(search)
                || component.Version.ToLower().Contains(search)
                || (component.PackageUrl ?? string.Empty).ToLower().Contains(search));
        }
        var total = await query.CountAsync(ct).ConfigureAwait(false);
        query = (request.SortBy, request.SortDescending) switch
        {
            ("Name", false) => query.OrderBy(component => component.Name),
            ("Name", true) => query.OrderByDescending(component => component.Name),
            ("Version", false) => query.OrderBy(component => component.Version),
            ("Version", true) => query.OrderByDescending(component => component.Version),
            _ => query.OrderBy(component => component.Name).ThenBy(component => component.Version)
        };
        return (await query.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct).ConfigureAwait(false), total);
    }

    /// <param name="findingLimit">when set, only the most severe findings are listed and the counts
    /// are worked out by the database over all of them (the run page reads the rest page by page);
    /// unset, every finding is listed, as the agent's gate report needs.</param>
    public async Task<AnalysisRunGateDto> GetRunGateAsync(
        int runId,
        string? scope,
        CancellationToken ct,
        int? findingLimit = null)
    {
        var normalizedScope = AnalysisGateScopes.Normalize(scope);
        var categoryFilter = AnalysisGateScopes.IsValid(normalizedScope)
            ? AnalysisGateScopes.Categories(normalizedScope).ToList()
            : null;
        var expectedProducers = await db.Tasks.AsNoTracking()
            .Where(task => task.PipelineRunId == runId
                && (task.Operation == OperationKind.PipelineRunScanner
                    || task.Operation == OperationKind.PipelinePublishCoverage
                    || task.Operation == OperationKind.PipelinePublishLint
                    || task.Operation == OperationKind.PipelinePublishComplexity
                    || task.Operation == OperationKind.PipelinePublishMutation))
            .OrderBy(task => task.Id)
            .Select(task => new ExpectedAnalysisProducer(task.Id, task.Operation, task.Command, task.Name))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (categoryFilter is not null)
            expectedProducers = expectedProducers
                .Where(producer => IsProducerForScope(producer, normalizedScope))
                .ToList();
        var reportQuery = db.AnalysisReports.AsNoTracking()
            .Where(report => report.PipelineRunId == runId);
        if (categoryFilter is not null)
            reportQuery = reportQuery.Where(report => categoryFilter.Contains(report.Category));
        var reports = await reportQuery
            .OrderBy(report => report.Id)
            .Select(report => new AnalysisRunGateReportDto
            {
                ReportId = report.Id,
                PipelineArtifactId = report.PipelineArtifactId,
                ScannerKey = report.ScannerKey,
                ScannerName = report.ScannerName,
                ScannerVersion = report.ScannerVersion,
                StageName = report.StageName,
                StepName = report.StepName,
                Category = report.Category,
                ReportStatus = report.Status,
                GateStatus = report.Evaluation == null ? null : report.Evaluation.Status,
                Grade = report.Evaluation == null ? null : report.Evaluation.Grade,
                GradeCompleteness = report.Evaluation == null
                     ? AnalysisGradeCompleteness.Incomplete
                     : report.Evaluation.GradeCompleteness,
                FindingCount = report.Occurrences.Select(occurrence => occurrence.AnalysisFindingId).Distinct().Count(),
                NewFindingCount = report.Occurrences.Count(occurrence => occurrence.IsNew),
                ComponentCount = report.Components.Count,
                MetricCount = report.Metrics.Count,
                BlockerCount = report.Evaluation == null ? 0 : report.Evaluation.BlockerCount,
                WarningCount = report.Evaluation == null ? 0 : report.Evaluation.WarningCount,
                ReportPath = report.ReportPath,
                ErrorMessage = report.ErrorMessage
            })
            .ToListAsync(ct).ConfigureAwait(false);

        var findingQuery = db.AnalysisFindingOccurrences.AsNoTracking()
            .Where(occurrence => occurrence.AnalysisReport.PipelineRunId == runId
                // A fixed finding is no decision and nothing left to do: it is neither listed nor counted (recette R1-35).
                && occurrence.AnalysisFinding.Status != AnalysisFindingStatus.Fixed);
        if (categoryFilter is not null)
            findingQuery = findingQuery.Where(occurrence =>
                categoryFilter.Contains(occurrence.AnalysisReport.Category));
        var orderedFindings = AnalysisRunResultRepository.GroupFindings(findingQuery)
            .OrderByDescending(finding => finding.Severity)
            .ThenBy(finding => finding.FindingId);
        var findings = await (findingLimit is { } limit ? orderedFindings.Take(limit) : orderedFindings)
            .ToListAsync(ct).ConfigureAwait(false);
        var findingCounts = findingLimit is null
            ? (Open: findings.Count(finding => finding.Status == AnalysisFindingStatus.Open),
                NewOpen: findings.Count(finding => finding.IsNew && finding.Status == AnalysisFindingStatus.Open),
                Decided: findings.Count(finding => finding.Status.IsDecision()))
            : await AnalysisRunResultRepository.CountFindingsAsync(findingQuery, ct).ConfigureAwait(false);
        var openByCategory = await AnalysisRunResultRepository.CountOpenFindingsByCategoryAsync(findingQuery, ct).ConfigureAwait(false);
        var evaluationQuery = db.AnalysisEvaluations.AsNoTracking()
            .Where(evaluation => evaluation.PipelineRunId == runId);
        if (categoryFilter is not null)
            evaluationQuery = evaluationQuery.Where(evaluation =>
                categoryFilter.Contains(evaluation.AnalysisReport.Category));
        var evaluationSnapshots = await evaluationQuery
            .OrderBy(evaluation => evaluation.AnalysisReportId)
             .Select(evaluation => new AnalysisEvaluationSnapshot(
                 evaluation.AnalysisReportId,
                 evaluation.PolicySnapshotJson,
                 evaluation.GradeSnapshotJson))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var violations = await NameViolationsAsync(
            AnalysisGateViolationParser.Parse(evaluationSnapshots), evaluationQuery, ct).ConfigureAwait(false);
        var grade = AnalysisGradeEngine.Aggregate(
            evaluationSnapshots.Select(snapshot => snapshot.GradeSnapshotJson),
            pipelineRunId: runId);

        var missingProducers = AnalysisProducerMatcher.FindMissing(expectedProducers, reports);
        // Recette R-21: a producer that published nothing is named with what became of its task.
        var producerTaskDetails = await AnalysisGateProducerStates.DescribeAsync(
            db, missingProducers.Where(missing => missing.TaskId.HasValue).Select(missing => missing.TaskId!.Value), ct)
            .ConfigureAwait(false);
        var errorCauses = AnalysisGateVerdict.ErrorCauses(runId, reports, missingProducers, grade, producerTaskDetails);
        var status = AnalysisGateVerdict.Resolve(reports, errorCauses, grade);
        var runNumber = await db.PipelineRuns.AsNoTracking()
            .Where(run => run.Id == runId)
            .Select(run => run.BuildNumber)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return new AnalysisRunGateDto
        {
            PipelineRunId = runId,
            PipelineRunNumber = runNumber,
            Status = status,
            ReportCount = reports.Count,
            // Count findings rather than report occurrences so multiple producers cannot inflate
            // grid totals. Count decided findings separately and hide them unless requested.
            FindingCount = findingCounts.Open,
            NewFindingCount = findingCounts.NewOpen,
            DecidedFindingCount = findingCounts.Decided,
            OpenFindingCounts = openByCategory,
            ComponentCount = reports.Sum(report => report.ComponentCount),
            MetricCount = reports.Sum(report => report.MetricCount),
            BlockerCount = reports.Sum(report => report.BlockerCount),
            WarningCount = reports.Sum(report => report.WarningCount),
            Grade = grade,
            MissingProducers = [.. missingProducers.Select(missing => missing.Token)],
            ErrorCauses = errorCauses,
            UnreadableEvidence = AnalysisGateUnreadableEvidence.Find(evaluationSnapshots, reports),
            Reports = reports,
            Findings = findings,
            Violations = violations
        };
    }

    /// <summary>R-17: the violations with the human name of the policy each came from. Only the policies of the
    /// run's own organization and project (and the global ones) are read, so a name never crosses a tenant.</summary>
    private async Task<IReadOnlyList<AnalysisRunGateViolationDto>> NameViolationsAsync(
        IReadOnlyList<AnalysisRunGateViolationDto> violations,
        IQueryable<AnalysisEvaluation> evaluationQuery,
        CancellationToken ct)
    {
        if (violations.Count == 0) return violations;
        var owner = await evaluationQuery
            .Select(evaluation => new { evaluation.OrganizationId, evaluation.ProjectId })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var keys = AnalysisGatePolicyNames.KeysOf(violations);
        List<AnalysisPolicy> stored = owner is null
            ? []
            : await db.AnalysisPolicies.AsNoTracking()
                .Where(policy => keys.Contains(policy.PolicyKey)
                    && (policy.OrganizationId == null || policy.OrganizationId == owner.OrganizationId)
                    && (policy.ProjectId == null || policy.ProjectId == owner.ProjectId))
                .ToListAsync(ct).ConfigureAwait(false);
        return AnalysisGatePolicyNames.Apply(violations, [.. stored, .. AnalysisDefaultPolicyCatalog.Policies]);
    }

    private static bool IsProducerForScope(ExpectedAnalysisProducer producer, string scope)
    {
        if (producer.Operation is OperationKind.PipelinePublishCoverage
            or OperationKind.PipelinePublishLint
            or OperationKind.PipelinePublishComplexity
            or OperationKind.PipelinePublishMutation)
            return scope == AnalysisGateScopes.Quality;
        if (producer.Operation != OperationKind.PipelineRunScanner) return false;
        return AnalysisGateScopes.ForScannerCategory(
            ScannerManifestCatalog.Find(producer.Command)?.Category) == scope;
    }

    public Task<int?> GetLatestProjectRunIdAsync(int projectId, CancellationToken ct) =>
        db.PipelineRuns.AsNoTracking()
            .Where(run => run.Pipeline.ProjectId == projectId)
            .OrderByDescending(run => run.StartedAt)
            .ThenByDescending(run => run.Id)
            .Select(run => (int?)run.Id)
            .FirstOrDefaultAsync(ct);

    public async Task<DependencyTrackGateState> GetDependencyTrackGateStateAsync(
        int runId,
        CancellationToken ct)
    {
        var hasSbom = await db.AnalysisReports.AsNoTracking()
            .AnyAsync(report => report.PipelineRunId == runId
                && report.Category == AnalysisCategory.Sbom
                && (report.Status == AnalysisReportStatus.Passed
                    || report.Status == AnalysisReportStatus.Failed), ct)
            .ConfigureAwait(false);
        var statuses = await db.DependencyTrackOutboxItems.AsNoTracking()
            .Where(item => item.AnalysisReport.PipelineRunId == runId)
            .Select(item => item.Status)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return new DependencyTrackGateState(hasSbom, statuses);
    }
}

public sealed record DependencyTrackGateState(bool HasSbom, IReadOnlyList<string> Statuses);
