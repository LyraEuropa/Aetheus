// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Components.Pipelines.Events;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// The closing of the findings of a scanner a pipeline no longer runs, against PostgreSQL: the correlated queries of
/// <see cref="AnalysisUnrunScannerRepository"/> are translated and close only what no other source still reports.
/// </summary>
public sealed class AnalysisUnrunScannerClosureIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    /// <summary>Both paths: the scope carried by the completion event, and the run read when no scope came.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASuccessfulRunWithoutRuff_ClosesTheRuffFindingsNoOtherPipelineStillReports(bool scopeCarried)
    {
        var ct = TestContext.Current.CancellationToken;
        await fixture.ResetAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(fixture.ConnectionString).Options;
        var now = DateTime.UtcNow;
        int closingRunId, goneId, elsewhereId;
        CompletedRunScope scope;
        await using (var seed = new AppDbContext(options))
        {
            await seed.Database.MigrateAsync(ct);
            var organizationId = await seed.Organizations.OrderBy(item => item.Id).Select(item => item.Id).FirstAsync(ct);
            var project = new Project { Name = "Unrun scanner", OrganizationId = organizationId, DefaultBranch = "main" };
            var repository = new GitInternalRepo { Name = "unrun-scanner", Slug = "unrun-scanner", Project = project };
            var candidate = new Pipeline { Name = "candidate", Project = project, SourceRepository = repository, YamlDefinition = "stages: []" };
            var nightly = new Pipeline { Name = "nightly", Project = project, SourceRepository = repository, YamlDefinition = "stages: []" };
            seed.AddRange(project, repository, candidate, nightly);
            var producing = Run(candidate, now.AddHours(-3));
            var nightlyRun = Run(nightly, now.AddHours(-2));
            var closing = Run(candidate, now.AddHours(-1));
            seed.PipelineRuns.AddRange(producing, nightlyRun, closing);
            closing.StepRuns.Add(new PipelineStepRun { StageName = "Quality", StepName = "Measure duplication", Status = TaskExecutionStatus.Success });
            closing.StepRuns.Add(new PipelineStepRun
            {
                StageName = "Quality",
                StepName = "Lint Python",
                Order = 1,
                Status = TaskExecutionStatus.Skipped,
                SkippedCondition = "eq(variables['HAS_PYTHON'], 'true')"
            });
            await seed.SaveChangesAsync(ct);

            var gone = Finding(organizationId, project.Id, 'a', now);
            var elsewhere = Finding(organizationId, project.Id, 'b', now);
            var producingRuff = Report(organizationId, project.Id, producing.Id, "ruff", now.AddHours(-3));
            producingRuff.Occurrences.Add(Occurrence(gone, "ruff", 'c'));
            producingRuff.Occurrences.Add(Occurrence(elsewhere, "ruff", 'd'));
            var nightlyRuff = Report(organizationId, project.Id, nightlyRun.Id, "ruff", now.AddHours(-2));
            nightlyRuff.Occurrences.Add(Occurrence(elsewhere, "ruff", 'd'));
            var closingJscpd = Report(organizationId, project.Id, closing.Id, "jscpd", now.AddHours(-1));
            seed.AnalysisReports.AddRange(producingRuff, nightlyRuff, closingJscpd);
            await seed.SaveChangesAsync(ct);
            (closingRunId, goneId, elsewhereId) = (closing.Id, gone.Id, elsewhere.Id);
            scope = new CompletedRunScope(candidate.Id, project.Id, closing.BranchName);
        }

        await using (var db = new AppDbContext(options))
        {
            var closed = await new AnalysisUnrunScannerRepository(db).CloseFindingsOfScannersNoLongerRunAsync(
                closingRunId, scopeCarried ? scope : null, now, ct);
            Assert.Equal(1, closed);
        }

        await using var read = new AppDbContext(options);
        var findings = await read.AnalysisFindings.AsNoTracking()
            .Where(item => item.Id == goneId || item.Id == elsewhereId)
            .ToDictionaryAsync(item => item.Id, ct);
        Assert.Equal(AnalysisFindingStatus.Fixed, findings[goneId].Status);
        Assert.Equal(AnalysisFindingResolution.ScannerNoLongerRun, findings[goneId].Resolution);
        Assert.Equal(closingRunId, findings[goneId].ResolvedByPipelineRunId);
        Assert.Equal(AnalysisFindingStatus.Open, findings[elsewhereId].Status);
        Assert.Null(findings[elsewhereId].Resolution);
    }

    private static PipelineRun Run(Pipeline pipeline, DateTime startedAt) => new()
    {
        Pipeline = pipeline,
        Status = PipelineStatus.Success,
        StartedAt = startedAt,
        CompletedAt = startedAt.AddMinutes(20),
        BranchName = "main",
        CommitHash = new string('e', 40)
    };

    private static AnalysisFinding Finding(int organizationId, int projectId, char fingerprint, DateTime now) => new()
    {
        OrganizationId = organizationId,
        ProjectId = projectId,
        Fingerprint = new string(fingerprint, 64),
        RuleId = "F401",
        Category = AnalysisCategory.CodeQuality,
        Severity = AnalysisSeverity.High,
        Confidence = AnalysisConfidence.High,
        Title = "Unused import",
        Message = "Unused import",
        Status = AnalysisFindingStatus.Open,
        FirstSeenAt = now.AddHours(-3),
        LastSeenAt = now.AddHours(-2),
        CreatedAt = now.AddHours(-3),
        UpdatedAt = now.AddHours(-2)
    };

    private static AnalysisReport Report(int organizationId, int projectId, int runId, string scannerKey, DateTime completedAt) => new()
    {
        OrganizationId = organizationId,
        ProjectId = projectId,
        PipelineRunId = runId,
        BranchName = "main",
        ScannerKey = scannerKey,
        ScannerName = scannerKey,
        ScannerVersion = "1.0",
        Category = scannerKey == "ruff" ? AnalysisCategory.CodeQuality : AnalysisCategory.Duplication,
        Status = AnalysisReportStatus.Passed,
        Format = AnalysisReportFormat.Sarif,
        ReportPath = "report.sarif",
        ContentHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
        StartedAt = completedAt.AddMinutes(-1),
        CompletedAt = completedAt,
        CreatedAt = completedAt
    };

    private static AnalysisFindingOccurrence Occurrence(AnalysisFinding finding, string scannerKey, char location) => new()
    {
        AnalysisFinding = finding,
        LocationHash = new string(location, 64),
        ToolName = scannerKey,
        ScannerKey = scannerKey,
        BranchName = "main",
        RuleId = finding.RuleId,
        FilePath = "docs/audit/archive/360/_build_html.py",
        Message = finding.Message,
        IsNew = false
    };
}
