// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Aetheus.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Analysis;

/// <summary>
/// A finding closes when a later analysis of its scanner, on the same project and branch, no longer reports it, and
/// the finding points to the report that closed it, including when the scanner reports "not applicable" (no source
/// left). Production case: a Lexaidos project kept jscpd clones. A scanner that failed, timed out or was unavailable closes nothing: it did not
/// look. A scanner whose step no longer runs at all publishes no report: that case (Astranya's ruff findings on
/// deleted Python files) is closed at the end of the run, see AnalysisUnrunScannerClosureTests.
/// </summary>
public sealed class AnalysisFindingClosureTests : IDisposable
{
    private readonly AppDbContext _db;
    private readonly AnalysisService _service;
    private readonly DateTime _now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    public AnalysisFindingClosureTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var time = new FakeTimeProvider(new DateTimeOffset(_now));
        _db = new AppDbContext(options, time);
        var organization = new Organization { Id = 1, Name = "Aetheus", Slug = "aetheus" };
        var project = new Project { Id = 1, Name = "Project", OrganizationId = 1, Organization = organization, DefaultBranch = "main" };
        var pipeline = new Pipeline { Id = 1, Name = "quality", ProjectId = 1, Project = project };
        _db.PipelineRuns.AddRange(
            new PipelineRun { Id = 1, PipelineId = 1, Pipeline = pipeline, Status = PipelineStatus.Success, BranchName = "main", CommitHash = new string('a', 40) },
            new PipelineRun { Id = 2, PipelineId = 1, Pipeline = pipeline, Status = PipelineStatus.Running, BranchName = "main", CommitHash = new string('b', 40) },
            new PipelineRun { Id = 3, PipelineId = 1, Pipeline = pipeline, Status = PipelineStatus.Running, BranchName = "feature", CommitHash = new string('c', 40) });
        _db.PipelineArtifacts.AddRange(Enumerable.Range(1, 3).Select(runId => new PipelineArtifact
        {
            Id = 100 + runId,
            PipelineId = 1,
            PipelineRunId = runId,
            Name = $"analysis-{runId}",
            FilePath = $"analysis-{runId}.zip"
        }));
        _db.SaveChanges();
        var repository = new AnalysisRepository(_db);
        _service = new AnalysisService(
            repository,
            new AnalysisIngestGate(Options.Create(new AnalysisPlatformOptions())),
            new AnalysisPolicyEngine(repository),
            RunQualitySettingsKit.ReaderOf(_db),
            time,
            Substitute.For<IAuditService>(),
            Substitute.For<IDbTransactionScope>(),
            Substitute.For<IEntityChangeNotifier>(),
            Substitute.For<INotificationService>(),
            Substitute.For<IDependencyTrackOutbox>(),
            Options.Create(new AnalysisPlatformOptions()),
            Options.Create(new DependencyTrackOptions()));
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Case 1 (Astranya): the Python files are gone, the next ruff run finds no Python source and says so.</summary>
    [Fact]
    public async Task ANotApplicableRuffReport_ClosesTheFindingsOfTheDeletedPythonFiles_AndPointsToIt()
    {
        await _service.PublishReportAsync(1, Ruff(), Ct);
        Assert.Equal(AnalysisFindingStatus.Open, Assert.Single(_db.AnalysisFindings).Status);

        var closing = await _service.PublishReportAsync(2, NotApplicable(Ruff(runId: 2)), Ct);

        var finding = await _db.AnalysisFindings.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(AnalysisFindingStatus.Fixed, finding.Status);
        Assert.Equal(_now, finding.ResolvedAt);
        Assert.Equal(closing.Id, finding.ResolvedByAnalysisReportId);
    }

    /// <summary>Case 2 (Lexaidos): a later successful jscpd report without the clones closes them.</summary>
    [Fact]
    public async Task ALaterJscpdReportWithoutTheClones_ClosesThem_AndPointsToIt()
    {
        await _service.PublishReportAsync(1, Jscpd(runId: 1, clones: true), Ct);
        Assert.Equal(AnalysisFindingStatus.Open, Assert.Single(_db.AnalysisFindings).Status);

        var closing = await _service.PublishReportAsync(2, Jscpd(runId: 2, clones: false), Ct);

        var finding = await _db.AnalysisFindings.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(AnalysisFindingStatus.Fixed, finding.Status);
        Assert.Equal(closing.Id, finding.ResolvedByAnalysisReportId);
    }

    /// <summary>Case 2 (Lexaidos), the other way the clones can leave: no source jscpd reads is left.</summary>
    [Fact]
    public async Task ANotApplicableJscpdReport_ClosesTheClones()
    {
        await _service.PublishReportAsync(1, Jscpd(runId: 1, clones: true), Ct);

        var closing = await _service.PublishReportAsync(2, NotApplicable(Jscpd(runId: 2, clones: false)), Ct);

        var finding = await _db.AnalysisFindings.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(AnalysisFindingStatus.Fixed, finding.Status);
        Assert.Equal(closing.Id, finding.ResolvedByAnalysisReportId);
    }

    /// <summary>A scanner that found nothing to analyse speaks for every file it ever reported, not only one.</summary>
    [Fact]
    public async Task ANotApplicableReport_ClosesTheFindingsOfEveryReportPathOfTheScanner()
    {
        await _service.PublishReportAsync(1, Ruff(), Ct);
        await _service.PublishReportAsync(1, Ruff() with
        {
            ReportPath = "backend/report.sarif",
            StepName = "Check Python quality (backend)",
            // Another rule: a finding's identity is its rule and message, not its file.
            ReportContent = Ruff().ReportContent.Replace("\"S608\"", "\"S307\"", StringComparison.Ordinal)
        }, Ct);
        Assert.Equal(2, await _db.AnalysisFindings.CountAsync(finding => finding.Status == AnalysisFindingStatus.Open, Ct));

        await _service.PublishReportAsync(2, NotApplicable(Ruff(runId: 2)), Ct);

        Assert.All(
            await _db.AnalysisFindings.AsNoTracking().ToListAsync(Ct),
            finding => Assert.Equal(AnalysisFindingStatus.Fixed, finding.Status));
    }

    [Theory]
    [InlineData(AnalysisReportStatus.Error)]
    [InlineData(AnalysisReportStatus.TimedOut)]
    [InlineData(AnalysisReportStatus.Unavailable)]
    public async Task AScannerThatDidNotLook_ClosesNothing(AnalysisReportStatus status)
    {
        await _service.PublishReportAsync(1, Ruff(), Ct);

        await _service.PublishReportAsync(2, Ruff(runId: 2) with
        {
            Status = status,
            ReportContent = string.Empty,
            ReportPath = null,
            PipelineArtifactId = null,
            ErrorMessage = "Scanner exited with code 2."
        }, Ct);

        var finding = await _db.AnalysisFindings.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(AnalysisFindingStatus.Open, finding.Status);
        Assert.Null(finding.ResolvedByAnalysisReportId);
    }

    [Fact]
    public async Task ANotApplicableReportOnAnotherBranch_LeavesTheBranchsFindingsOpen()
    {
        await _service.PublishReportAsync(1, Ruff(), Ct);

        await _service.PublishReportAsync(3, NotApplicable(Ruff(runId: 3)), Ct);

        Assert.Equal(AnalysisFindingStatus.Open, (await _db.AnalysisFindings.AsNoTracking().SingleAsync(Ct)).Status);
    }

    [Fact]
    public async Task ANotApplicableReportOfAnotherScanner_LeavesTheFindingsOpen()
    {
        await _service.PublishReportAsync(1, Ruff(), Ct);

        await _service.PublishReportAsync(2, NotApplicable(Ruff(runId: 2) with
        {
            ScannerKey = "pmd-java",
            ScannerName = "PMD",
            StepName = "Check Java quality"
        }), Ct);

        Assert.Equal(AnalysisFindingStatus.Open, (await _db.AnalysisFindings.AsNoTracking().SingleAsync(Ct)).Status);
    }

    [Fact]
    public async Task AClosedFindingThatComesBack_IsOpenAgain_AndNoLongerPointsToTheClosingReport()
    {
        await _service.PublishReportAsync(1, Ruff(), Ct);
        await _service.PublishReportAsync(2, NotApplicable(Ruff(runId: 2)), Ct);

        await _service.PublishReportAsync(2, Ruff(runId: 2) with { CompletedAt = _now.AddMinutes(5) }, Ct);

        var finding = await _db.AnalysisFindings.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(AnalysisFindingStatus.Open, finding.Status);
        Assert.Null(finding.ResolvedAt);
        Assert.Null(finding.ResolvedByAnalysisReportId);
    }

    /// <summary>What the agent publishes when the scanner finds no source it analyses (ScannerOperationExecutor).</summary>
    private static PublishAnalysisReportRequest NotApplicable(PublishAnalysisReportRequest request) => request with
    {
        Status = AnalysisReportStatus.NotApplicable,
        ReportContent = string.Empty,
        ReportPath = null,
        PipelineArtifactId = null,
        RuleSetHash = null,
        ErrorMessage = null
    };

    private PublishAnalysisReportRequest Ruff(int runId = 1) => new()
    {
        ScannerKey = "ruff",
        ScannerName = "Ruff",
        ScannerVersion = "0.14.0",
        Category = AnalysisCategory.CodeQuality,
        Status = AnalysisReportStatus.Failed,
        Format = AnalysisReportFormat.Sarif,
        StartedAt = _now.AddMinutes(-1),
        CompletedAt = _now,
        ReportPath = "report.sarif",
        PipelineArtifactId = 100 + runId,
        RuleSetHash = new string('c', 64),
        StageName = "Lint source",
        StepName = "Check Python quality",
        ReportContent = """
            { "runs": [{ "tool": { "driver": { "name": "ruff" } }, "results": [{
              "ruleId": "S608",
              "level": "error",
              "message": { "text": "Possible SQL injection vector through string-based query construction" },
              "locations": [{ "physicalLocation": { "artifactLocation": { "uri": "tools/export.py" }, "region": { "startLine": 12 } } }]
            }] }] }
            """
    };

    private PublishAnalysisReportRequest Jscpd(int runId, bool clones) => new()
    {
        ScannerKey = "jscpd",
        ScannerName = "jscpd",
        ScannerVersion = "5.4.2",
        Category = AnalysisCategory.Duplication,
        Status = AnalysisReportStatus.Passed,
        Format = AnalysisReportFormat.NativeJson,
        StartedAt = _now.AddMinutes(-1),
        CompletedAt = _now,
        ReportPath = "jscpd-report.json",
        PipelineArtifactId = 100 + runId,
        StageName = "Check duplication",
        StepName = "Measure duplication",
        ReportContent = clones
            ? """
              {
                "statistics": { "total": { "lines": 80, "clones": 1, "duplicatedLines": 10, "percentage": 1.5 } },
                "duplicates": [{
                  "format": "typescript", "lines": 10,
                  "firstFile": { "name": "src/a.ts", "start": 2, "end": 11 },
                  "secondFile": { "name": "src/b.ts", "start": 4, "end": 13 }
                }]
              }
              """
            : """
              { "statistics": { "total": { "lines": 70, "clones": 0, "duplicatedLines": 0, "percentage": 0 } }, "duplicates": [] }
              """
    };
}
