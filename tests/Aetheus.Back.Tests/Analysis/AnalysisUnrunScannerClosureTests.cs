// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Components.Pipelines.Events;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Aetheus.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Analysis;

/// <summary>
/// The lifecycle of a finding across complete analyses. Production case (Astranya, project 32): four High ruff findings
/// on Python files deleted on 2026-11-23 stayed open, and kept the project graded D, because the "Lint Python" step is
/// skipped once no Python is left (condition HAS_PYTHON): ruff publishes no report at all, so the per-report sweep
/// never ran. A complete, successful run of the pipeline that produced a finding now closes it when its scanner no
/// longer ran; a failed, partial or cancelled run, or a run with a failed step, closes nothing.
/// </summary>
public sealed class AnalysisUnrunScannerClosureTests : IDisposable
{
    private const int Quality = 1;
    private const int Nightly = 2;

    private readonly AppDbContext _db;
    private readonly AnalysisService _service;
    private readonly AnalysisUnrunScannerClosure _closure;
    private readonly DateTime _now = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);

    public AnalysisUnrunScannerClosureTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var time = new FakeTimeProvider(new DateTimeOffset(_now));
        _db = new AppDbContext(options, time);
        var organization = new Organization { Id = 1, Name = "Aetheus", Slug = "aetheus" };
        var project = new Project { Id = 1, Name = "Astranya", OrganizationId = 1, Organization = organization, DefaultBranch = "main" };
        var quality = new Pipeline { Id = Quality, Name = "astranya-candidate", ProjectId = 1, Project = project };
        var nightly = new Pipeline { Id = Nightly, Name = "astranya-nightly", ProjectId = 1, Project = project };
        // Runs 1 and 2 belong to the pipeline that produced the finding, run 3 to another pipeline of the project.
        _db.PipelineRuns.AddRange(
            new PipelineRun { Id = 1, PipelineId = Quality, Pipeline = quality, Status = PipelineStatus.Success, BranchName = "main", CommitHash = new string('a', 40) },
            new PipelineRun { Id = 2, PipelineId = Quality, Pipeline = quality, Status = PipelineStatus.Running, BranchName = "main", CommitHash = new string('b', 40) },
            new PipelineRun { Id = 3, PipelineId = Nightly, Pipeline = nightly, Status = PipelineStatus.Running, BranchName = "main", CommitHash = new string('b', 40) });
        _db.PipelineArtifacts.AddRange(Enumerable.Range(1, 3).Select(runId => new PipelineArtifact
        {
            Id = 100 + runId,
            PipelineId = runId == 3 ? Nightly : Quality,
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
        _closure = new AnalysisUnrunScannerClosure(
            new AnalysisUnrunScannerRepository(_db), time, NullLogger<AnalysisUnrunScannerClosure>.Instance);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The file is deleted, ruff still runs on what is left: its report no longer carries the finding.</summary>
    [Fact]
    public async Task AFindingOnADeletedFile_IsResolvedByTheNextCompleteAnalysis()
    {
        await _service.PublishReportAsync(1, Ruff(1), Ct);

        var closing = await _service.PublishReportAsync(2, Ruff(2) with { Status = AnalysisReportStatus.Passed, ReportContent = EmptyRuffSarif }, Ct);
        await CompleteAsync(2, PipelineStatus.Success, ("Lint Python", TaskExecutionStatus.Success));

        var finding = await SingleFindingAsync();
        Assert.Equal(AnalysisFindingStatus.Fixed, finding.Status);
        Assert.Equal(AnalysisFindingResolution.NoLongerReported, finding.Resolution);
        Assert.Equal(closing.Id, finding.ResolvedByAnalysisReportId);
        Assert.Null(finding.ResolvedByPipelineRunId);
    }

    /// <summary>The Astranya case: no Python left, the ruff step is skipped by its condition and publishes nothing.</summary>
    [Fact]
    public async Task AFindingOfAToolThatNoLongerRuns_IsResolvedByTheNextCompleteAnalysis()
    {
        await _service.PublishReportAsync(1, Ruff(1), Ct);

        await _service.PublishReportAsync(2, Jscpd(2), Ct);
        await CompleteAsync(2, PipelineStatus.Success,
            ("Measure duplication", TaskExecutionStatus.Success), ("Lint Python", TaskExecutionStatus.Skipped));

        var finding = await SingleFindingAsync();
        Assert.Equal(AnalysisFindingStatus.Fixed, finding.Status);
        Assert.Equal(_now, finding.ResolvedAt);
        Assert.Equal(AnalysisFindingResolution.ScannerNoLongerRun, finding.Resolution);
        Assert.Equal(2, finding.ResolvedByPipelineRunId);
        Assert.Null(finding.ResolvedByAnalysisReportId);
        // Never deleted: the finding keeps its history.
        Assert.Single(await _db.AnalysisFindingOccurrences.AsNoTracking().ToListAsync(Ct));
    }

    /// <summary>N24-2: the other pipeline's file was analysed on Windows, then on Linux without the finding: that file
    /// is one source, its latest report no longer carries the finding.</summary>
    [Theory]
    [InlineData(@"reports\ruff.sarif", "reports/ruff.sarif")]
    [InlineData(@"reports\net/ruff.sarif", "reports/net/ruff.sarif")]
    [InlineData("reports/net/ruff.sarif", @"reports\net/ruff.sarif")]
    public async Task ASourceWhoseFileMovedToTheOtherOs_IsReadFromItsLatestReport(string before, string after)
    {
        await _service.PublishReportAsync(1, Ruff(1), Ct);
        await _service.PublishReportAsync(3, Ruff(3) with { ReportPath = before }, Ct);
        await _service.PublishReportAsync(3, Ruff(3) with
        {
            ReportPath = after,
            Status = AnalysisReportStatus.Passed,
            ReportContent = EmptyRuffSarif,
            CompletedAt = _now.AddMinutes(4)
        }, Ct);
        await AssertStillOpenAsync();

        await _service.PublishReportAsync(2, Jscpd(2), Ct);
        await CompleteAsync(2, PipelineStatus.Success, ("Measure duplication", TaskExecutionStatus.Success));

        Assert.Equal(AnalysisFindingResolution.ScannerNoLongerRun, (await SingleFindingAsync()).Resolution);
    }

    [Theory]
    [InlineData(PipelineStatus.Failed)]
    [InlineData(PipelineStatus.Partial)]
    [InlineData(PipelineStatus.Cancelled)]
    [InlineData(PipelineStatus.Rejected)]
    public async Task AnAnalysisThatDidNotSucceed_ResolvesNothing(PipelineStatus status)
    {
        await _service.PublishReportAsync(1, Ruff(1), Ct);

        await _service.PublishReportAsync(2, Jscpd(2), Ct);
        await CompleteAsync(2, status, ("Measure duplication", TaskExecutionStatus.Success));

        await AssertStillOpenAsync();
    }

    [Theory]
    [InlineData(TaskExecutionStatus.Failed)]
    [InlineData(TaskExecutionStatus.Timeout)]
    [InlineData(TaskExecutionStatus.Cancelled)]
    public async Task ASuccessfulRunWithAStepThatDidNotFinish_ResolvesNothing(TaskExecutionStatus stepStatus)
    {
        await _service.PublishReportAsync(1, Ruff(1), Ct);

        await _service.PublishReportAsync(2, Jscpd(2), Ct);
        // An advisory step may fail and the run still succeed: the scanner it ran may not have published.
        await CompleteAsync(2, PipelineStatus.Success,
            ("Measure duplication", TaskExecutionStatus.Success), ("Lint Python", stepStatus));

        await AssertStillOpenAsync();
    }

    [Fact]
    public async Task ASuccessfulRunThatPublishedNoAnalysis_ResolvesNothing()
    {
        await _service.PublishReportAsync(1, Ruff(1), Ct);

        await CompleteAsync(2, PipelineStatus.Success, ("Build", TaskExecutionStatus.Success));

        await AssertStillOpenAsync();
    }

    [Fact]
    public async Task AFindingStillReported_StaysOpen()
    {
        await _service.PublishReportAsync(1, Ruff(1), Ct);

        await _service.PublishReportAsync(2, Ruff(2), Ct);
        await _service.PublishReportAsync(2, Jscpd(2), Ct);
        await CompleteAsync(2, PipelineStatus.Success,
            ("Measure duplication", TaskExecutionStatus.Success), ("Lint Python", TaskExecutionStatus.Success));

        await AssertStillOpenAsync();
    }

    /// <summary>Another pipeline that never ran ruff says nothing about the findings of the pipeline that did.</summary>
    [Fact]
    public async Task ARunOfAnotherPipeline_ResolvesNothing()
    {
        await _service.PublishReportAsync(1, Ruff(1), Ct);

        await _service.PublishReportAsync(3, Jscpd(3), Ct);
        await CompleteAsync(3, PipelineStatus.Success, ("Measure duplication", TaskExecutionStatus.Success));

        await AssertStillOpenAsync();
    }

    /// <summary>The pipeline dropped ruff, but another pipeline's latest ruff report still carries the finding.</summary>
    [Fact]
    public async Task AFindingAnotherPipelineStillReports_StaysOpen()
    {
        await _service.PublishReportAsync(1, Ruff(1), Ct);
        await _service.PublishReportAsync(3, Ruff(3), Ct);
        await CompleteAsync(3, PipelineStatus.Success, ("Lint Python", TaskExecutionStatus.Success));

        await _service.PublishReportAsync(2, Jscpd(2), Ct);
        await CompleteAsync(2, PipelineStatus.Success,
            ("Measure duplication", TaskExecutionStatus.Success), ("Lint Python", TaskExecutionStatus.Skipped));

        await AssertStillOpenAsync();
    }

    [Fact]
    public async Task AResolvedFindingThatComesBack_IsOpenAgain_AndLosesItsResolution()
    {
        await _service.PublishReportAsync(1, Ruff(1), Ct);
        await _service.PublishReportAsync(2, Jscpd(2), Ct);
        await CompleteAsync(2, PipelineStatus.Success, ("Measure duplication", TaskExecutionStatus.Success));
        Assert.Equal(AnalysisFindingStatus.Fixed, (await SingleFindingAsync()).Status);

        await _service.PublishReportAsync(3, Ruff(3), Ct);

        var finding = await SingleFindingAsync();
        Assert.Equal(AnalysisFindingStatus.Open, finding.Status);
        Assert.Null(finding.ResolvedAt);
        Assert.Null(finding.Resolution);
        Assert.Null(finding.ResolvedByPipelineRunId);
    }

    /// <summary>The scheduler completes a run it loaded with its pipeline and hands its scope over on the event: the
    /// closure uses it instead of reading the run again on the task completion path.</summary>
    [Fact]
    public async Task AScopeCarriedByTheCompletion_ClosesTheFindingsOfAToolThatNoLongerRuns()
    {
        await _service.PublishReportAsync(1, Ruff(1), Ct);

        await _service.PublishReportAsync(2, Jscpd(2), Ct);
        await CompleteAsync(2, PipelineStatus.Success, PipelineStatus.Success, new CompletedRunScope(Quality, 1, "main"),
            ("Measure duplication", TaskExecutionStatus.Success), ("Lint Python", TaskExecutionStatus.Skipped));

        var finding = await SingleFindingAsync();
        Assert.Equal(AnalysisFindingStatus.Fixed, finding.Status);
        Assert.Equal(AnalysisFindingResolution.ScannerNoLongerRun, finding.Resolution);
        Assert.Equal(2, finding.ResolvedByPipelineRunId);
    }

    /// <summary>The carried scope is the one used: a run outside a project closes nothing, and costs no query.</summary>
    [Fact]
    public async Task AScopeCarriedByTheCompletion_IsUsedInsteadOfTheStoredRun()
    {
        await _service.PublishReportAsync(1, Ruff(1), Ct);

        await _service.PublishReportAsync(2, Jscpd(2), Ct);
        await CompleteAsync(2, PipelineStatus.Success, PipelineStatus.Success, new CompletedRunScope(Quality, null, "main"),
            ("Measure duplication", TaskExecutionStatus.Success), ("Lint Python", TaskExecutionStatus.Skipped));

        await AssertStillOpenAsync();
    }

    /// <summary>A requested Success the completion stored as a Failure (an artifact never collected) closes nothing,
    /// even with the scope carried: the stored status is still the one checked.</summary>
    [Fact]
    public async Task ASuccessStoredAsAFailure_ClosesNothing_EvenWithTheScopeCarried()
    {
        await _service.PublishReportAsync(1, Ruff(1), Ct);

        await _service.PublishReportAsync(2, Jscpd(2), Ct);
        await CompleteAsync(2, PipelineStatus.Failed, PipelineStatus.Success, new CompletedRunScope(Quality, 1, "main"),
            ("Measure duplication", TaskExecutionStatus.Success), ("Lint Python", TaskExecutionStatus.Skipped));

        await AssertStillOpenAsync();
    }

    /// <summary>PIPE-28: a run whose tests failed ends Success with its result refused, and closes nothing, as when it ended
    /// Rejected: told by the completion, or read back on the stored run.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PIPE28_ASuccessWhoseResultIsRefused_ResolvesNothing(bool toldByTheCompletion, bool stored)
    {
        await _service.PublishReportAsync(1, Ruff(1), Ct);
        await _service.PublishReportAsync(2, Jscpd(2), Ct);
        var run = await _db.PipelineRuns.SingleAsync(item => item.Id == 2, Ct);
        run.Status = PipelineStatus.Success;
        run.ResultRefused = stored;
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();

        await _closure.HandleAsync(new PipelineRunCompletedEvent(2, PipelineStatus.Success, ResultRefused: toldByTheCompletion), Ct);

        await AssertStillOpenAsync();
    }

    private Task CompleteAsync(int runId, PipelineStatus status, params (string Step, TaskExecutionStatus Status)[] steps) =>
        CompleteAsync(runId, status, status, null, steps);

    private async Task CompleteAsync(
        int runId,
        PipelineStatus storedStatus,
        PipelineStatus requestedStatus,
        CompletedRunScope? scope,
        params (string Step, TaskExecutionStatus Status)[] steps)
    {
        var run = await _db.PipelineRuns.SingleAsync(item => item.Id == runId, Ct);
        run.Status = storedStatus;
        var order = 0;
        foreach (var (step, stepStatus) in steps)
        {
            _db.PipelineStepRuns.Add(new PipelineStepRun
            {
                PipelineRunId = runId,
                StageName = "Quality",
                StepName = step,
                Order = order++,
                Status = stepStatus,
                SkippedCondition = stepStatus == TaskExecutionStatus.Skipped ? "eq(variables['HAS_PYTHON'], 'true')" : null
            });
        }
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
        await _closure.HandleAsync(new PipelineRunCompletedEvent(runId, requestedStatus, scope), Ct);
    }

    private async Task<AnalysisFinding> SingleFindingAsync() =>
        await _db.AnalysisFindings.AsNoTracking().SingleAsync(finding => finding.RuleId == "F401", Ct);

    private async Task AssertStillOpenAsync()
    {
        var finding = await SingleFindingAsync();
        Assert.Equal(AnalysisFindingStatus.Open, finding.Status);
        Assert.Null(finding.ResolvedAt);
        Assert.Null(finding.Resolution);
        Assert.Null(finding.ResolvedByPipelineRunId);
    }

    private const string EmptyRuffSarif = """{ "runs": [{ "tool": { "driver": { "name": "ruff" } }, "results": [] }] }""";

    private PublishAnalysisReportRequest Ruff(int runId) => new()
    {
        ScannerKey = "ruff",
        ScannerName = "Ruff",
        ScannerVersion = "0.14.0",
        Category = AnalysisCategory.CodeQuality,
        Status = AnalysisReportStatus.Failed,
        Format = AnalysisReportFormat.Sarif,
        StartedAt = _now.AddMinutes(-1),
        CompletedAt = _now.AddMinutes(runId),
        ReportPath = "report.sarif",
        PipelineArtifactId = 100 + runId,
        RuleSetHash = new string('c', 64),
        StageName = "Lint source",
        StepName = "Lint Python",
        ReportContent = """
            { "runs": [{ "tool": { "driver": { "name": "ruff" } }, "results": [{
              "ruleId": "F401",
              "level": "error",
              "message": { "text": "`os` imported but unused" },
              "locations": [{ "physicalLocation": { "artifactLocation": { "uri": "docs/audit/archive/360/_build_html.py" }, "region": { "startLine": 3 } } }]
            }] }] }
            """
    };

    private PublishAnalysisReportRequest Jscpd(int runId) => new()
    {
        ScannerKey = "jscpd",
        ScannerName = "jscpd",
        ScannerVersion = "5.4.2",
        Category = AnalysisCategory.Duplication,
        Status = AnalysisReportStatus.Passed,
        Format = AnalysisReportFormat.NativeJson,
        StartedAt = _now.AddMinutes(-1),
        CompletedAt = _now.AddMinutes(runId),
        ReportPath = "jscpd-report.json",
        PipelineArtifactId = 100 + runId,
        StageName = "Check duplication",
        StepName = "Measure duplication",
        ReportContent = """
            { "statistics": { "total": { "lines": 70, "clones": 0, "duplicatedLines": 0, "percentage": 0 } }, "duplicates": [] }
            """
    };
}
