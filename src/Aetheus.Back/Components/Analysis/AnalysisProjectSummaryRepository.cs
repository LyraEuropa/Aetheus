// SPDX-License-Identifier: EUPL-1.2

using System.Linq.Expressions;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore.Query;

namespace Aetheus.Back.Components.Analysis;

internal sealed class AnalysisProjectSummaryRepository(AppDbContext db)
{
    public async Task<AnalysisProjectSummaryDto> GetAsync(
        int projectId,
        CancellationToken ct)
    {
        // One bounded SQL projection replaces the former nine sequential aggregate commands.
        // Scalar subqueries keep the result defined for projects with no reports/findings.
        var aggregate = await db.Projects.AsNoTracking()
            .Where(project => project.Id == projectId)
            .Select(project => new
            {
                OpenCount = db.AnalysisFindings.Count(finding =>
                    finding.ProjectId == projectId && finding.Status == AnalysisFindingStatus.Open),
                CriticalCount = db.AnalysisFindings.Count(finding =>
                    finding.ProjectId == projectId
                    && finding.Status == AnalysisFindingStatus.Open
                    && finding.Severity == AnalysisSeverity.Critical),
                HighCount = db.AnalysisFindings.Count(finding =>
                    finding.ProjectId == projectId
                    && finding.Status == AnalysisFindingStatus.Open
                    && finding.Severity == AnalysisSeverity.High),
                MediumCount = db.AnalysisFindings.Count(finding =>
                    finding.ProjectId == projectId
                    && finding.Status == AnalysisFindingStatus.Open
                    && finding.Severity == AnalysisSeverity.Medium),
                LowCount = db.AnalysisFindings.Count(finding =>
                    finding.ProjectId == projectId
                    && finding.Status == AnalysisFindingStatus.Open
                    && finding.Severity == AnalysisSeverity.Low),
                AcceptedCount = db.AnalysisFindings.Count(finding =>
                    finding.ProjectId == projectId && finding.Status == AnalysisFindingStatus.Accepted),
                FixedCount = db.AnalysisFindings.Count(finding =>
                    finding.ProjectId == projectId && finding.Status == AnalysisFindingStatus.Fixed),
                Latest = db.AnalysisReports
                    .Where(report => report.ProjectId == projectId)
                    .Max(report => (DateTime?)report.CompletedAt),
                // What the quality page links to, read in this same command so the summary keeps
                // its budget. The latest release follows every release list: published first,
                // newest first.
                LastAnalysisRunNumber = db.AnalysisEvaluations
                    .Where(evaluation => evaluation.ProjectId == projectId && evaluation.PipelineRunId.HasValue)
                    .OrderByDescending(evaluation => evaluation.EvaluatedAt)
                    .ThenByDescending(evaluation => evaluation.Id)
                    .Select(evaluation => (int?)evaluation.PipelineRun!.BuildNumber)
                    .FirstOrDefault(),
                LastAnalysisRunId = db.AnalysisEvaluations
                    .Where(evaluation => evaluation.ProjectId == projectId && evaluation.PipelineRunId.HasValue)
                    .OrderByDescending(evaluation => evaluation.EvaluatedAt)
                    .ThenByDescending(evaluation => evaluation.Id)
                    .Select(evaluation => evaluation.PipelineRunId)
                    .FirstOrDefault(),
                LatestReleaseId = db.Releases
                    .Where(release => release.ProjectId == projectId)
                    .OrderByDescending(release => release.PublishedAt != null)
                    .ThenByDescending(release => release.PublishedAt)
                    .ThenByDescending(release => release.Id)
                    .Select(release => (int?)release.Id)
                    .FirstOrDefault(),
                LatestReleaseVersion = db.Releases
                    .Where(release => release.ProjectId == projectId)
                    .OrderByDescending(release => release.PublishedAt != null)
                    .ThenByDescending(release => release.PublishedAt)
                    .ThenByDescending(release => release.Id)
                    .Select(release => release.Version)
                    .FirstOrDefault(),
                // The application version (series, a dot, release number) the run that published the
                // latest release allocated, read in the same command.
                LatestReleaseSeries = db.PipelineRuns
                    .Where(run => run.Id == db.Releases
                        .Where(release => release.ProjectId == projectId)
                        .OrderByDescending(release => release.PublishedAt != null)
                        .ThenByDescending(release => release.PublishedAt)
                        .ThenByDescending(release => release.Id)
                        .Select(release => release.CreatedByPipelineRunId ?? release.PipelineRunId)
                        .FirstOrDefault())
                    .Select(run => run.ReleaseSeries)
                    .FirstOrDefault(),
                LatestReleaseNumber = db.PipelineRuns
                    .Where(run => run.Id == db.Releases
                        .Where(release => release.ProjectId == projectId)
                        .OrderByDescending(release => release.PublishedAt != null)
                        .ThenByDescending(release => release.PublishedAt)
                        .ThenByDescending(release => release.Id)
                        .Select(release => release.CreatedByPipelineRunId ?? release.PipelineRunId)
                        .FirstOrDefault())
                    .Select(run => run.ReleaseNumber)
                    .FirstOrDefault(),
                NewCount = db.AnalysisFindingOccurrences
                    .Where(occurrence =>
                        occurrence.AnalysisReport.ProjectId == projectId
                        && occurrence.AnalysisReport.BranchName == project.DefaultBranch
                        && occurrence.IsNew
                        && occurrence.AnalysisReportId == db.AnalysisReports
                            .Where(report => report.ProjectId == projectId
                                && report.BranchName == project.DefaultBranch
                                && report.ScannerKey == occurrence.ScannerKey
                                && report.Category == occurrence.AnalysisReport.Category
                                && (report.Status == AnalysisReportStatus.Passed
                                    || report.Status == AnalysisReportStatus.Failed))
                            .OrderByDescending(report => report.CompletedAt)
                            .ThenByDescending(report => report.Id)
                            .Select(report => report.Id)
                            .FirstOrDefault())
                    .Select(occurrence => occurrence.AnalysisFindingId)
                    .Distinct()
                    .Count()
            })
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false);
        var grades = await GetGradesAsync([projectId], ct).ConfigureAwait(false);
        var grade = grades.GetValueOrDefault(projectId);

        // The commit the grade was measured on. The grade is only known now, so this is the
        // summary's one conditional command.
        int? gradeCommitId = null;
        if (grade?.CommitHash is { Length: > 0 } commitHash)
        {
            gradeCommitId = await db.GitCommits.AsNoTracking()
                .Where(commit => commit.ProjectId == projectId && commit.Sha == commitHash)
                .Select(commit => (int?)commit.Id)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
        }

        // R-66: a graded project shows the counts of its grade's findings line (the open findings of the graded
        // branch, plus those without branch); a project without grade counts all its open findings.
        var counted = grade?.Findings?.Counts;
        return new AnalysisProjectSummaryDto
        {
            ProjectId = projectId,
            OpenCount = counted is null ? aggregate?.OpenCount ?? 0 : AnalysisFindingScore.Total(counted),
            NewCount = aggregate?.NewCount ?? 0,
            CriticalCount = counted?.Critical ?? aggregate?.CriticalCount ?? 0,
            HighCount = counted?.High ?? aggregate?.HighCount ?? 0,
            MediumCount = counted?.Medium ?? aggregate?.MediumCount ?? 0,
            LowCount = counted?.Low ?? aggregate?.LowCount ?? 0,
            AcceptedCount = aggregate?.AcceptedCount ?? 0,
            FixedCount = aggregate?.FixedCount ?? 0,
            LastAnalysisAt = aggregate?.Latest,
            Grade = grade,
            GradeCommitId = gradeCommitId,
            LastAnalysisRunId = aggregate?.LastAnalysisRunId,
            LastAnalysisRunNumber = aggregate?.LastAnalysisRunNumber,
            LatestReleaseId = aggregate?.LatestReleaseId,
            LatestReleaseVersion = aggregate?.LatestReleaseVersion,
            LatestReleaseApplicationVersion = ApplicationVersion(aggregate?.LatestReleaseSeries, aggregate?.LatestReleaseNumber)
        };
    }

    /// <summary>The short application version of a release ("1.5.24"); null when its run allocated no number
    /// or the code declares no series.</summary>
    private static string? ApplicationVersion(string? series, int? number) =>
        number is { } n && !string.IsNullOrWhiteSpace(series)
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{series}.{n}")
            : null;

    // A trigger chain deeper than this is not walked further up; real chains are two or three levels.
    private const int MaxChainDepth = 8;

    /// <summary>R-29: each project's grade. The overall letter is the build grade: the grade of the project's latest
    /// finished graded run (<see cref="GetAnalysisGradesAsync"/>: any pipeline, a nightly included) lowered by its open
    /// findings. Beside it, <see cref="AnalysisGradeSummaryDto.Qualification"/> is the deployed grade, the sealed
    /// verdict of the release deployed in production (<see cref="AnalysisDeployedQualification"/>), which no longer
    /// sets the overall letter. A project with neither a graded run nor a sealed verdict has no entry.</summary>
    internal async Task<Dictionary<int, AnalysisGradeSummaryDto>> GetGradesAsync(
        IReadOnlyCollection<int> projectIds,
        CancellationToken ct)
    {
        if (projectIds.Count == 0) return [];

        var trees = await GetGradedTreesAsync(projectIds, ct).ConfigureAwait(false);
        var analysis = trees.ToDictionary(tree => tree.Key, tree => tree.Value.Grade);
        var (deployed, openFindings, settings) = await GetDeployedReleasesAndOpenFindingCountsAsync(
            projectIds, GradedBranches(trees), ct).ConfigureAwait(false);
        var lastKnown = await GetLastKnownVerdictsAsync(deployed, ct).ConfigureAwait(false);

        var result = new Dictionary<int, AnalysisGradeSummaryDto>();
        foreach (var projectId in projectIds.Distinct())
        {
            var qualification = AnalysisDeployedQualification.Qualify(
                deployed.GetValueOrDefault(projectId), lastKnown.GetValueOrDefault(projectId));
            var grade = AnalysisDeployedQualification.Compose(
                analysis.GetValueOrDefault(projectId), qualification,
                openFindings.GetValueOrDefault(projectId) ?? new AnalysisGradeFindingCountsDto(),
                settings.GetValueOrDefault(projectId)?.Findings ?? AnalysisFindingsGrade.AetheusScale);
            if (grade is not null) result[projectId] = grade;
        }
        return result;
    }

    /// <summary>R-66 (option A): the branch of each project whose grade comes from a run tree whose root run names its
    /// branch. A project absent from it has no graded branch and counts all its open findings.</summary>
    private static Dictionary<int, string> GradedBranches(Dictionary<int, GradedTree> trees) =>
        trees
            .Where(tree => !string.IsNullOrEmpty(tree.Value.BranchName))
            .ToDictionary(tree => tree.Key, tree => tree.Value.BranchName!);

    /// <summary>The release currently deployed of each project (the newest when several rows carry the Deployed status),
    /// with the run whose seal published its verdict and that run's number, and R-7: each project's open findings by
    /// severity (pipeline scans and vulnerability watch alike; a finding without a severity counts as info). R-66
    /// (option A): for a project whose grade comes from a branch (<paramref name="gradedBranchKeys"/>), only the open
    /// findings with an occurrence on that branch count, plus the branchless ones (the CVE watch publishes its
    /// occurrences with no branch and no run); a finding seen only on another branch, or on none, stays open but does not count.
    /// The quality settings the findings line is graded with (PLAN-004) come with them. All is read in ONE command over the
    /// projects, so none of it adds a command to the bounded budget of the callers. A project without finding has all-zero counts.</summary>
    private async Task<(Dictionary<int, DeployedRelease> Deployed, Dictionary<int, AnalysisGradeFindingCountsDto> Findings,
        Dictionary<int, EffectiveQualitySettings> Settings)>
        GetDeployedReleasesAndOpenFindingCountsAsync(
            IReadOnlyCollection<int> projectIds, Dictionary<int, string> gradedBranches, CancellationToken ct)
    {
        var ids = projectIds.Distinct().ToArray();
        // Composed into the command below (not run on its own): the open findings that count.
        var counted = db.AnalysisFindings
            .Where(finding => finding.Status == AnalysisFindingStatus.Open)
            .Where(CountsBesideItsGrade(gradedBranches));
        var rows = await db.Projects.AsNoTracking()
            .Where(project => ids.Contains(project.Id))
            .Select(project => new
            {
                ProjectId = project.Id,
                PlatformSettings = db.QualitySettings
                    .Where(level => level.OrganizationId == null && level.ProjectId == null)
                    .Select(level => level.DocumentJson).FirstOrDefault(),
                OrganizationSettings = db.QualitySettings
                    .Where(level => level.OrganizationId == project.OrganizationId)
                    .Select(level => level.DocumentJson).FirstOrDefault(),
                ProjectSettings = db.QualitySettings
                    .Where(level => level.ProjectId == project.Id)
                    .Select(level => level.DocumentJson).FirstOrDefault(),
                // One grouped read of the project's counted findings: the branch filter is evaluated once, each
                // severity is a filtered count of that one group.
                Findings = counted
                    .Where(finding => finding.ProjectId == project.Id)
                    .GroupBy(finding => finding.ProjectId)
                    .Select(group => new FindingCountsRow(
                        group.Count(finding => finding.Severity == AnalysisSeverity.Critical),
                        group.Count(finding => finding.Severity == AnalysisSeverity.High),
                        group.Count(finding => finding.Severity == AnalysisSeverity.Medium),
                        group.Count(finding => finding.Severity == AnalysisSeverity.Low),
                        group.Count(finding => finding.Severity == AnalysisSeverity.Info
                            || finding.Severity == AnalysisSeverity.None)))
                    .FirstOrDefault(),
                Newest = db.Releases
                    .Where(release => release.ProjectId == project.Id && release.Status == ReleaseStatus.Deployed)
                    .OrderByDescending(release => release.PublishedAt != null)
                    .ThenByDescending(release => release.PublishedAt)
                    .ThenByDescending(release => release.Id)
                    .Select(release => new ReleaseVerdictRow(
                        release.ProjectId,
                        release.Id,
                        release.Version,
                        release.CommitHash,
                        release.AssuranceGrade,
                        release.Deployable,
                        release.BlockingTestCount,
                        release.PublishedAt,
                        release.CreatedByPipelineRunId ?? release.PipelineRunId,
                        release.AssuranceReasonsJson))
                    .FirstOrDefault()
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var findings = rows.ToDictionary(
            row => row.ProjectId,
            row => new AnalysisGradeFindingCountsDto
            {
                Critical = row.Findings?.Critical ?? 0,
                High = row.Findings?.High ?? 0,
                Medium = row.Findings?.Medium ?? 0,
                Low = row.Findings?.Low ?? 0,
                Info = row.Findings?.Info ?? 0
            });
        // A key this version cannot read is told by the analyses, not at every page.
        var settings = rows.ToDictionary(
            row => row.ProjectId,
            row => QualitySettingsMerge.Merge(
            [
                .. Level(AnalysisPolicyScope.Global, row.PlatformSettings),
                .. Level(AnalysisPolicyScope.Organization, row.OrganizationSettings),
                .. Level(AnalysisPolicyScope.Project, row.ProjectSettings)
            ]));
        var newest = rows.Select(row => row.Newest).OfType<ReleaseVerdictRow>().ToList();
        if (newest.Count == 0) return ([], findings, settings);

        var runs = await GetRunNumbersAsync(newest, ct).ConfigureAwait(false);
        var deployed = newest.ToDictionary(
            row => row.ProjectId,
            row =>
            {
                var run = row.RunId is { } runId ? runs.GetValueOrDefault(runId) : null;
                return new DeployedRelease(
                    row.ProjectId,
                    row.Id,
                    ApplicationVersion(run?.ReleaseSeries, run?.ReleaseNumber) ?? row.Version,
                    row.CommitHash,
                    row.AssuranceGrade,
                    row.Deployable,
                    row.BlockingTestCount,
                    row.RunId,
                    run?.BuildNumber,
                    AnalysisGradeReasonsJson.Parse(row.ReasonsJson));
            });
        return (deployed, findings, settings);
    }

    // Only the values count here, not where they come from.
    private static IEnumerable<QualitySettingsLevel> Level(AnalysisPolicyScope scope, string? documentJson) =>
        documentJson is null ? [] : [new(scope, null, 0, QualitySettingsDocument.FromJson(documentJson))];

    /// <summary>R-12, R-20 (option B): for each project whose deployed release carries no sealed verdict, the newest
    /// sealed verdict among its other releases. Projects whose deployed release has a verdict are not read.</summary>
    private async Task<Dictionary<int, LastKnownVerdict>> GetLastKnownVerdictsAsync(
        Dictionary<int, DeployedRelease> deployed, CancellationToken ct)
    {
        var withoutVerdict = deployed.Values
            .Where(release => AnalysisDeployedQualification.VerdictGrade(release.Deployable, release.AssuranceGrade) is null)
            .ToDictionary(release => release.ProjectId, release => release.ReleaseId);
        if (withoutVerdict.Count == 0) return [];

        var projectIds = withoutVerdict.Keys.ToList();
        var rows = await QueryReleaseRowsAsync(
            release => projectIds.Contains(release.ProjectId)
                && (release.Deployable == false || release.AssuranceGrade != null),
            ct).ConfigureAwait(false);

        var newest = NewestPerProject(rows.Where(row => row.Id != withoutVerdict[row.ProjectId]));
        var runs = await GetRunNumbersAsync(newest, ct).ConfigureAwait(false);

        return newest.ToDictionary(
            row => row.ProjectId,
            row =>
            {
                var run = row.RunId is { } runId ? runs.GetValueOrDefault(runId) : null;
                return new LastKnownVerdict(
                    row.Id,
                    ApplicationVersion(run?.ReleaseSeries, run?.ReleaseNumber) ?? row.Version,
                    row.CommitHash,
                    AnalysisDeployedQualification.VerdictGrade(row.Deployable, row.AssuranceGrade)!.Value,
                    row.RunId,
                    run?.BuildNumber,
                    row.BlockingTestCount,
                    row.PublishedAt,
                    AnalysisGradeReasonsJson.Parse(row.ReasonsJson),
                    row.Deployable == false);
            });
    }

    /// <summary>R-66 (option A): whether an open finding counts beside its project's grade. A project without graded
    /// branch counts all its open findings. A graded project counts a finding seen at least once on its graded branch,
    /// or a branchless finding: one with occurrences, none of them on a branch (the CVE watch's). A finding without any
    /// occurrence has been seen on no branch and does not count. The branch test is one plain equality per graded
    /// branch (projects graded on the same branch share it), so it stays a filter on the finding's own occurrences.</summary>
    private static Expression<Func<AnalysisFinding, bool>> CountsBesideItsGrade(Dictionary<int, string> gradedBranches)
    {
        var gradedProjectIds = gradedBranches.Keys.ToArray();
        Expression<Func<AnalysisFinding, bool>> counts = finding => !gradedProjectIds.Contains(finding.ProjectId)
            || (finding.Occurrences.Any()
                && finding.Occurrences.All(occurrence => occurrence.BranchName == null));
        foreach (var branch in gradedBranches.GroupBy(graded => graded.Value, StringComparer.Ordinal))
        {
            var branchName = branch.Key;
            var branchProjectIds = branch.Select(graded => graded.Key).ToArray();
            Expression<Func<AnalysisFinding, bool>> onBranch = finding => branchProjectIds.Contains(finding.ProjectId)
                && finding.Occurrences.Any(occurrence => occurrence.BranchName == branchName);
            counts = Expression.Lambda<Func<AnalysisFinding, bool>>(
                Expression.OrElse(
                    counts.Body,
                    ReplacingExpressionVisitor.Replace(onBranch.Parameters[0], counts.Parameters[0], onBranch.Body)),
                counts.Parameters);
        }
        return counts;
    }

    private sealed record FindingCountsRow(int Critical, int High, int Medium, int Low, int Info);

    private sealed record ReleaseVerdictRow(
        int ProjectId,
        int Id,
        string Version,
        string? CommitHash,
        AnalysisGrade? AssuranceGrade,
        bool? Deployable,
        int? BlockingTestCount,
        DateTime? PublishedAt,
        int? RunId,
        string? ReasonsJson);

    private sealed record RunNumbers(int Id, int BuildNumber, string? ReleaseSeries, int? ReleaseNumber);

    private async Task<List<ReleaseVerdictRow>> QueryReleaseRowsAsync(
        Expression<Func<Release, bool>> filter, CancellationToken ct) =>
        await db.Releases.AsNoTracking()
            .Where(filter)
            .Select(release => new ReleaseVerdictRow(
                release.ProjectId,
                release.Id,
                release.Version,
                release.CommitHash,
                release.AssuranceGrade,
                release.Deployable,
                release.BlockingTestCount,
                release.PublishedAt,
                release.CreatedByPipelineRunId ?? release.PipelineRunId,
                release.AssuranceReasonsJson))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    private static List<ReleaseVerdictRow> NewestPerProject(IEnumerable<ReleaseVerdictRow> rows) =>
        [.. rows
            .GroupBy(row => row.ProjectId)
            .Select(group => group.OrderByDescending(row => row.PublishedAt).ThenByDescending(row => row.Id).First())];

    private async Task<Dictionary<int, RunNumbers>> GetRunNumbersAsync(
        IEnumerable<ReleaseVerdictRow> rows, CancellationToken ct)
    {
        var runIds = rows.Where(row => row.RunId.HasValue).Select(row => row.RunId!.Value).Distinct().ToList();
        if (runIds.Count == 0) return [];
        return await db.PipelineRuns.AsNoTracking()
            .Where(run => runIds.Contains(run.Id))
            .Select(run => new RunNumbers(run.Id, run.BuildNumber, run.ReleaseSeries, run.ReleaseNumber))
            .ToDictionaryAsync(run => run.Id, ct)
            .ConfigureAwait(false);
    }

    /// <summary>R-29: the analysis grade of each project's latest finished graded run: among the latest 20 graded
    /// finished runs (any pipeline: CI, quality, security, candidate, nightly), the newest run tree whose root run is
    /// finished (a tree whose root still runs is partial and skipped), whatever its pipeline. Triggered runs of that tree are merged domain by domain, and the root run is exposed through
    /// <see cref="AnalysisGradeSummaryDto.PipelineRunId"/>. This is the build grade before the open findings
    /// lower it: <see cref="GetGradesAsync"/> sets the overall letter.</summary>
    internal async Task<Dictionary<int, AnalysisGradeSummaryDto>> GetAnalysisGradesAsync(
        IReadOnlyCollection<int> projectIds,
        CancellationToken ct) =>
        (await GetGradedTreesAsync(projectIds, ct).ConfigureAwait(false))
            .ToDictionary(tree => tree.Key, tree => tree.Value.Grade);

    /// <summary>Each project's graded run tree (<see cref="GetAnalysisGradesAsync"/>) with the branch of its root run,
    /// the branch whose open findings the grade counts (R-66).</summary>
    private async Task<Dictionary<int, GradedTree>> GetGradedTreesAsync(
        IReadOnlyCollection<int> projectIds,
        CancellationToken ct)
    {
        if (projectIds.Count == 0) return [];

        var graded = await GetLatestRunGradesAsync(projectIds, ct).ConfigureAwait(false);
        if (graded.Count == 0) return [];

        var rootOf = await GetRootRunIdsAsync([.. graded.Select(run => run.RunId)], ct).ConfigureAwait(false);
        var rootIds = rootOf.Values.Distinct().ToList();
        var roots = await db.PipelineRuns.AsNoTracking()
            .Where(run => rootIds.Contains(run.Id))
            .Select(run => new RootRun(run.Id, run.StartedAt, run.Status, run.BranchName))
            .ToDictionaryAsync(run => run.Id, ct)
            .ConfigureAwait(false);

        var result = new Dictionary<int, GradedTree>();
        foreach (var project in graded.GroupBy(run => run.ProjectId))
            if (LatestRunGrade(project, rootOf, roots) is { } tree)
                result[project.Key] = tree;
        return result;
    }

    // The grade of the newest run tree whose ROOT run is finished: a root still running or waiting (a candidate or
    // nightly whose Quality child is already graded) makes a partial tree, not the build grade yet. Null when the
    // project has no finished tree at all, so it has no analysis grade until one finishes.
    private static GradedTree? LatestRunGrade(
        IEnumerable<GradedRun> runs,
        Dictionary<int, int> rootOf,
        Dictionary<int, RootRun> roots)
    {
        var tree = runs
            .GroupBy(run => rootOf.GetValueOrDefault(run.RunId, run.RunId))
            .Where(group => roots.TryGetValue(group.Key, out var root) && FinishedStatuses.Contains(root.Status))
            .OrderByDescending(group => roots[group.Key].StartedAt)
            .ThenByDescending(group => group.Key)
            .FirstOrDefault();
        if (tree is null) return null;
        // Merge each domain using its worst measured grade so domains absent from one run remain
        // represented by other runs.
        return new GradedTree(
            AnalysisGradeEngine.MergeRuns([.. tree.Select(run => run.Summary)], tree.Key),
            roots[tree.Key].BranchName);
    }

    private sealed record RootRun(int Id, DateTime StartedAt, PipelineStatus Status, string? BranchName);

    private sealed record GradedTree(AnalysisGradeSummaryDto Grade, string? BranchName);

    private sealed record GradedRun(int ProjectId, int RunId, AnalysisGradeSummaryDto Summary);

    // R-29: a run still pending, running, waiting or cancelled is not finished: its grade is not the build grade yet.
    private static readonly PipelineStatus[] FinishedStatuses =
        [PipelineStatus.Success, PipelineStatus.Failed, PipelineStatus.Partial, PipelineStatus.RolledBack, PipelineStatus.Rejected];

    /// <summary>The grade of each of the project's 20 latest graded finished runs, one summary per run.</summary>
    private async Task<List<GradedRun>> GetLatestRunGradesAsync(IReadOnlyCollection<int> projectIds, CancellationToken ct)
    {
        var latestRuns = await db.AnalysisEvaluations.AsNoTracking()
            .Where(evaluation => projectIds.Contains(evaluation.ProjectId)
                && evaluation.PipelineRun != null
                && FinishedStatuses.Contains(evaluation.PipelineRun.Status)
                && evaluation.GradeSnapshotJson != "{}")
            .GroupBy(evaluation => new
            {
                evaluation.ProjectId,
                RunId = evaluation.PipelineRunId!.Value
            })
            .Select(group => new
            {
                group.Key.ProjectId,
                group.Key.RunId,
                EvaluatedAt = group.Max(evaluation => evaluation.EvaluatedAt)
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (latestRuns.Count == 0) return [];

        var runIds = latestRuns
            .GroupBy(run => run.ProjectId)
            .SelectMany(group => group
                .OrderByDescending(run => run.EvaluatedAt)
                .Take(20))
            .Select(run => run.RunId)
            .ToArray();
        var rows = await db.AnalysisEvaluations.AsNoTracking()
            .Where(evaluation => evaluation.PipelineRunId.HasValue
                && runIds.Contains(evaluation.PipelineRunId.Value)
                && evaluation.PipelineRun != null
                && FinishedStatuses.Contains(evaluation.PipelineRun.Status)
                && evaluation.GradeSnapshotJson != "{}")
            .Select(evaluation => new
            {
                evaluation.ProjectId,
                RunId = evaluation.PipelineRunId!.Value,
                evaluation.GradeSnapshotJson
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. rows
            .GroupBy(row => (row.ProjectId, row.RunId))
            .Select(run => (run.Key, Summary: AnalysisGradeEngine.Aggregate(
                run.Select(row => row.GradeSnapshotJson), pipelineRunId: run.Key.RunId)))
            .Where(run => run.Summary is not null)
            .Select(run => new GradedRun(run.Key.ProjectId, run.Key.RunId, run.Summary!))];
    }

    /// <summary>
    /// The root of each run: the run whose <c>trigger</c> step started it, walked up to the run nobody
    /// triggered (the same parent link as the pipeline lineage). A run nobody triggered is its own root.
    /// </summary>
    private async Task<Dictionary<int, int>> GetRootRunIdsAsync(IReadOnlyCollection<int> runIds, CancellationToken ct)
    {
        var rootOf = runIds.Distinct().ToDictionary(runId => runId, runId => runId);
        for (var depth = 0; depth < MaxChainDepth; depth++)
        {
            var current = rootOf.Values.Distinct().ToList();
            var links = await db.PipelineStepRuns.AsNoTracking()
                .Where(step => step.TriggeredRunId.HasValue && current.Contains(step.TriggeredRunId.Value))
                .Select(step => new { Child = step.TriggeredRunId!.Value, Parent = step.PipelineRunId })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            var parentOf = links
                .Where(link => link.Parent != link.Child)
                .GroupBy(link => link.Child)
                .ToDictionary(group => group.Key, group => group.Min(link => link.Parent));
            if (!MoveUp(rootOf, parentOf)) break;
        }
        return rootOf;
    }

    private static bool MoveUp(Dictionary<int, int> rootOf, Dictionary<int, int> parentOf)
    {
        var moved = false;
        foreach (var runId in rootOf.Keys.ToList())
        {
            if (!parentOf.TryGetValue(rootOf[runId], out var parent)) continue;
            rootOf[runId] = parent;
            moved = true;
        }
        return moved;
    }
}

internal sealed class ProjectAnalysisGradeRepository(AppDbContext db) : IProjectAnalysisGradeReader
{
    private readonly AnalysisProjectSummaryRepository _summary = new(db);

    public Task<Dictionary<int, AnalysisGradeSummaryDto>> GetGradesAsync(
        IReadOnlyCollection<int> projectIds,
        CancellationToken ct = default) =>
        _summary.GetGradesAsync(projectIds, ct);
}
