// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;
using System.Text;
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
/// N24-2: a report's file is its module, and the agent writes it with the separator of its OS. A Linux agent and a
/// Windows agent measure one module with one finding, and a finding opened under the Windows form is taken over instead
/// of staying open for ever (production: Ikeiros finding 7414). A degradation is read against the previous measure of
/// the same system only: the two do not measure the same code alike. No system rule compares with the previous analysis
/// any more (REG-27): the comparison is the one of a rule a user made.
/// </summary>
public sealed class AnalysisModuleSeparatorTests : IDisposable
{
    private const string Linux = ".pipeline-quality/coverage.cobertura.xml";
    private const string Windows = @".pipeline-quality\coverage.cobertura.xml";

    private const string Mixed = @"out\net/coverage.cobertura.xml";

    private readonly AppDbContext _db;
    private readonly AnalysisService _service;
    private readonly DateTime _now = new(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
    private int _published;

    public AnalysisModuleSeparatorTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var time = new FakeTimeProvider(new DateTimeOffset(_now));
        _db = new AppDbContext(options, time);
        var organization = new Organization { Id = 1, Name = "Aetheus", Slug = "aetheus" };
        var project = new Project { Id = 1, Name = "Ikeiros", OrganizationId = 1, Organization = organization, DefaultBranch = "main" };
        var pipeline = new Pipeline { Id = 1, Name = "quality", ProjectId = 1, Project = project };
        for (var runId = 1; runId <= 8; runId++)
        {
            _db.PipelineRuns.Add(new PipelineRun { Id = runId, PipelineId = 1, Pipeline = pipeline, Status = PipelineStatus.Success, BranchName = "main", CommitHash = new string('a', 40) });
            _db.PipelineArtifacts.Add(new PipelineArtifact { Id = 100 + runId, PipelineId = 1, PipelineRunId = runId, Name = $"analysis-{runId}", FilePath = $"analysis-{runId}.zip" });
        }
        _db.AnalysisPolicies.Add(new AnalysisPolicy
        {
            PolicyKey = "custom.degradation",
            Name = "custom.degradation",
            MetricKey = "*",
            Operator = AnalysisPolicyOperator.Degraded,
            Threshold = 0,
            Behavior = AnalysisGateBehavior.Warn,
            Enabled = true,
            Version = 1
        });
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

    /// <summary>Ikaeros's sequence: the gap between two systems that alternate is no degradation.</summary>
    [Fact]
    public async Task TheGapBetweenTwoSystems_OpensNothing()
    {
        await PublishCoverageAsync(1, Windows, 94.79);
        await PublishCoverageAsync(2, Linux, 95.03);
        await PublishCoverageAsync(3, Windows, 94.80);
        await PublishCoverageAsync(4, Linux, 95.03);
        await PublishCoverageAsync(5, Windows, 94.80);

        Assert.Empty(await _db.AnalysisFindings.AsNoTracking().ToListAsync(Ct));
    }

    [Theory]
    [InlineData(Linux, Windows)]
    [InlineData(Windows, Linux)]
    public async Task ARealDropOfOneSystem_IsOpenedAgainstItsOwnPreviousMeasure(string dropping, string other)
    {
        await PublishCoverageAsync(1, dropping, 95);
        await PublishCoverageAsync(2, other, 93);
        await PublishCoverageAsync(3, dropping, 94);

        var finding = await FindingAsync();
        Assert.Equal(AnalysisFindingStatus.Open, finding.Status);
        Assert.Contains("got worse", finding.Title, StringComparison.Ordinal);
        Assert.Contains("it was 95 in", finding.Message, StringComparison.Ordinal);
    }

    /// <summary>One system alone: as before N24-2, a measure not worse than the previous one closes the finding.</summary>
    [Theory]
    [InlineData(Linux, 90, true)]
    [InlineData(Windows, 90, true)]
    [InlineData(Linux, 92, true)]
    [InlineData(Linux, 89.996, true)]
    [InlineData(Linux, 89.99, false)]
    public async Task OnOneSystem_ADegradationClosesOnceNotWorseThanThePreviousMeasure(string path, double next, bool closed)
    {
        await PublishCoverageAsync(1, path, 95);
        await PublishCoverageAsync(2, path, 90);
        Assert.Equal(AnalysisFindingStatus.Open, (await FindingAsync()).Status);

        await PublishCoverageAsync(3, path, next);

        Assert.Equal(closed ? AnalysisFindingStatus.Fixed : AnalysisFindingStatus.Open, (await FindingAsync()).Status);
    }

    /// <summary>Whichever system opened the finding, each measure is judged by the previous one of its own system.</summary>
    [Fact]
    public async Task ADropOfOneSystem_IsClosedByTheOtherOnlyWhenNotWorseThanItsOwnPreviousMeasure()
    {
        await PublishCoverageAsync(1, Windows, 96);
        await PublishCoverageAsync(2, Linux, 95);
        await PublishCoverageAsync(3, Linux, 90);

        // Above every Linux figure, but worse than the previous Windows one.
        await PublishCoverageAsync(4, Windows, 95.5);
        Assert.Equal(AnalysisFindingStatus.Open, (await FindingAsync()).Status);

        await PublishCoverageAsync(5, Windows, 95.5);
        Assert.Equal(AnalysisFindingStatus.Fixed, (await FindingAsync()).Status);
    }

    [Theory]
    [InlineData(Linux, Windows)]
    [InlineData(Windows, Linux)]
    public async Task BothSystemsInOneRun_ADegradationClosesOnlyWhenNeitherIsWorse(string dropping, string steady)
    {
        await PublishCoverageAsync(1, dropping, 95);
        await PublishCoverageAsync(1, steady, 94);
        await PublishCoverageAsync(2, dropping, 90);
        await PublishCoverageAsync(2, steady, 94);
        Assert.Equal(AnalysisFindingStatus.Open, (await FindingAsync()).Status);

        await PublishCoverageAsync(3, dropping, 90);
        await PublishCoverageAsync(3, steady, 94);
        Assert.Equal(AnalysisFindingStatus.Fixed, (await FindingAsync()).Status);
    }

    /// <summary>The project moved to another agent: the first measure has no comparison, so it opens and closes nothing;
    /// the second one, not worse, closes the finding.</summary>
    [Fact]
    public async Task AFirstMeasureOfASystem_NeitherOpensNorCloses_TheSecondOneCloses()
    {
        await PublishCoverageAsync(1, Windows, 95);
        await PublishCoverageAsync(2, Windows, 90);
        await PublishCoverageAsync(3, Linux, 85);

        var finding = await FindingAsync();
        Assert.Equal(AnalysisFindingStatus.Open, finding.Status);
        Assert.Contains("is 90", finding.Message, StringComparison.Ordinal);

        await PublishCoverageAsync(4, Linux, 85);
        Assert.Equal(AnalysisFindingStatus.Fixed, (await FindingAsync()).Status);
    }

    [Theory]
    [InlineData(Linux, Windows)]
    [InlineData(Windows, Linux)]
    public async Task AnAbsoluteThreshold_IsHeldAgainstEveryMeasure(string first, string second)
    {
        await PublishCoverageAsync(1, first, 95);
        await PublishCoverageAsync(2, second, 60);

        Assert.Contains("below its threshold", (await FindingAsync()).Title, StringComparison.Ordinal);

        await PublishCoverageAsync(3, first, 95);
        Assert.Equal(AnalysisFindingStatus.Fixed, (await FindingAsync()).Status);
    }

    [Theory]
    [InlineData(Linux, Windows)]
    [InlineData(Windows, Linux)]
    public async Task BothSystemsInOneRun_TheWorstMeasureDecides(string low, string good)
    {
        var first = await PublishCoverageAsync(1, low, 60);
        var second = await PublishCoverageAsync(1, good, 92);

        Assert.Equal(AnalysisFindingStatus.Open, (await FindingAsync()).Status);
        // The gate of the run reads each report: the good one passes, the low one still warns and lists its finding.
        Assert.Equal((AnalysisGateStatus.Warning, AnalysisGateStatus.Passed), (first, second));
        var gate = await new AnalysisRepository(_db).GetRunGateAsync(1, Ct);
        Assert.Equal((2, 1, 1), (gate.ReportCount, gate.WarningCount, gate.FindingCount));

        // The low system measured again in the same run (a retried step): its new figure replaces the old one.
        await PublishCoverageAsync(1, low, 91);
        Assert.Equal(AnalysisFindingStatus.Fixed, (await FindingAsync()).Status);
    }

    /// <summary>A jscpd report closes by sweeping what it no longer reports: a degradation is swept once no worse than before.</summary>
    [Fact]
    public async Task ADuplicationDegradation_IsSweptOnceNotWorse()
    {
        await _service.PublishReportAsync(1, Jscpd(1, 1), Ct);
        await _service.PublishReportAsync(2, Jscpd(2, 3), Ct);
        Assert.Contains(await OpenTitlesAsync(), title => title.Contains("duplication.percentage", StringComparison.Ordinal));

        await _service.PublishReportAsync(3, Jscpd(3, 3), Ct);
        Assert.Empty(await OpenTitlesAsync());
    }

    [Fact]
    public async Task BothSystemsInOneRun_AFindingOneOfThemReportsIsNotFixedByTheOther()
    {
        await _service.PublishReportAsync(1, Ruff(1, "reports/ruff.sarif", finding: true), Ct);
        await _service.PublishReportAsync(1, Ruff(1, @"reports\ruff.sarif", finding: false), Ct);

        Assert.Equal(AnalysisFindingStatus.Open, (await FindingAsync()).Status);
    }

    [Theory]
    [InlineData(Mixed)]
    [InlineData("out/net/coverage.cobertura.xml")]
    [InlineData(@"out\net\coverage.cobertura.xml")]
    public async Task AFindingStoredUnderAMixedPath_IsClosedByTheNextGoodMeasure(string next)
    {
        await PublishCoverageAsync(1, Mixed, 60);
        await StoreUnderAsync("quality.coverage.line", Mixed);

        await PublishCoverageAsync(2, next, 95);

        Assert.Equal(AnalysisFindingStatus.Fixed, (await FindingAsync()).Status);
    }

    [Theory]
    [InlineData(Mixed)]
    [InlineData("out/net/coverage.cobertura.xml")]
    public async Task AFindingReportOfAMixedPath_IsSweptByTheNextReportOfTheFile(string next)
    {
        await _service.PublishReportAsync(1, Ruff(1, Mixed, finding: true), Ct);
        await _service.PublishReportAsync(2, Ruff(2, next, finding: false), Ct);

        Assert.Equal(AnalysisFindingStatus.Fixed, (await FindingAsync()).Status);
    }

    /// <summary>The code before N24-2 left one finding per form: a further drop leaves one open and closes the
    /// other as replaced.</summary>
    [Fact]
    public async Task TwoOpenFindingsOfOneModule_BecomeOneAtTheNextDrop()
    {
        var (current, former) = await SeedOneFindingPerFormAsync();

        await PublishCoverageAsync(4, Linux, 85);

        var replaced = await _db.AnalysisFindings.AsNoTracking().SingleAsync(item => item.Id == former, Ct);
        Assert.Equal((AnalysisFindingStatus.Fixed, AnalysisFindingResolution.NoLongerReported), (replaced.Status, replaced.Resolution));
        Assert.Equal(AnalysisFindingStatus.Open, (await _db.AnalysisFindings.AsNoTracking().SingleAsync(item => item.Id == current, Ct)).Status);
    }

    [Fact]
    public async Task TwoOpenFindingsOfOneModule_AreBothClosedByAMeasureNotWorse()
    {
        await SeedOneFindingPerFormAsync();

        await PublishCoverageAsync(4, Linux, 90);

        Assert.All(await _db.AnalysisFindings.AsNoTracking().ToListAsync(Ct),
            item => Assert.Equal(AnalysisFindingResolution.MetricRuleNoLongerCrossed, item.Resolution));
    }

    [Theory]
    [InlineData(Linux)]
    [InlineData(Windows)]
    public async Task AFindingStoredUnderTheWindowsForm_IsClosedByTheNextGoodMeasure(string next)
    {
        var legacy = await SeedWindowsFindingAsync();

        await PublishCoverageAsync(3, next, 95);
        // The first Linux measure has nothing to be compared with; the next one has.
        if (next == Linux) await PublishCoverageAsync(4, next, 95);

        var finding = await _db.AnalysisFindings.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(legacy, finding.Id);
        Assert.Equal(AnalysisFindingStatus.Fixed, finding.Status);
        Assert.Equal(AnalysisFindingResolution.MetricRuleNoLongerCrossed, finding.Resolution);
    }

    [Theory]
    [InlineData(Linux)]
    [InlineData(Windows)]
    public async Task AFindingStoredUnderTheWindowsForm_StaysTheOneOpenFindingOfAModuleStillDropping(string next)
    {
        var legacy = await SeedWindowsFindingAsync();

        await PublishCoverageAsync(3, next, 85);

        var finding = await _db.AnalysisFindings.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(legacy, finding.Id);
        Assert.Equal(AnalysisFindingStatus.Open, finding.Status);
        Assert.Contains(Linux, finding.Title, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAcceptedFindingStoredUnderTheWindowsForm_KeepsItsDecision()
    {
        var legacy = await SeedWindowsFindingAsync(AnalysisFindingStatus.Accepted);

        var gate = await PublishCoverageAsync(3, Linux, 85);

        var finding = await _db.AnalysisFindings.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(legacy, finding.Id);
        Assert.Equal(AnalysisFindingStatus.Accepted, finding.Status);
        Assert.Equal(AnalysisGateStatus.Passed, gate);
    }

    [Fact]
    public async Task AnotherModule_IsStillAFirstMeasurement()
    {
        await PublishCoverageAsync(1, Linux, 95);
        await PublishCoverageAsync(2, @"other\coverage.cobertura.xml", 85);

        Assert.Empty(await _db.AnalysisFindings.AsNoTracking().ToListAsync(Ct));
    }

    /// <summary>The same defect on a finding report: a SARIF file of a subfolder, analysed on the other OS.</summary>
    [Theory]
    [InlineData("reports/ruff.sarif", @"reports\ruff.sarif")]
    [InlineData(@"reports\ruff.sarif", "reports/ruff.sarif")]
    public async Task AFindingGoneFromTheSameFileAnalysedOnTheOtherOs_IsClosed(string first, string second)
    {
        await _service.PublishReportAsync(1, Ruff(1, first, finding: true), Ct);
        await _service.PublishReportAsync(2, Ruff(2, second, finding: false), Ct);

        Assert.Equal(AnalysisFindingStatus.Fixed, (await _db.AnalysisFindings.AsNoTracking().SingleAsync(Ct)).Status);
    }

    /// <summary>Two files carried one finding; each file's latest report, whichever OS wrote it, decides.</summary>
    [Fact]
    public async Task AnotherFileDroppedOnTheOtherOs_NoLongerHoldsTheFindingOpen()
    {
        await _service.PublishReportAsync(1, Ruff(1, "a/ruff.sarif", finding: true), Ct);
        await _service.PublishReportAsync(1, Ruff(1, @"b\ruff.sarif", finding: true), Ct);
        await _service.PublishReportAsync(2, Ruff(2, "b/ruff.sarif", finding: false), Ct);
        Assert.Equal(AnalysisFindingStatus.Open, (await _db.AnalysisFindings.AsNoTracking().SingleAsync(Ct)).Status);

        await _service.PublishReportAsync(2, Ruff(2, @"a\ruff.sarif", finding: false), Ct);

        Assert.Equal(AnalysisFindingStatus.Fixed, (await _db.AnalysisFindings.AsNoTracking().SingleAsync(Ct)).Status);
    }

    /// <summary>A drop opened by a Windows report, then re-keyed as the code before N24-2 stored it.</summary>
    private async Task<int> SeedWindowsFindingAsync(AnalysisFindingStatus status = AnalysisFindingStatus.Open)
    {
        await PublishCoverageAsync(1, Windows, 95);
        await PublishCoverageAsync(2, Windows, 90);
        await StoreUnderAsync("custom.degradation", Windows);
        var finding = await _db.AnalysisFindings.Include(item => item.Decisions).SingleAsync(Ct);
        finding.Status = status;
        if (status != AnalysisFindingStatus.Open)
            finding.Decisions.Add(new AnalysisFindingDecision { Status = status, Reason = "known", CreatedAt = _now });
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
        return finding.Id;
    }

    /// <summary>The open finding of a Linux drop, and the one the former code opened beside it for a Windows drop.</summary>
    private async Task<(int Current, int Former)> SeedOneFindingPerFormAsync()
    {
        await PublishCoverageAsync(1, Windows, 94.8);
        await PublishCoverageAsync(2, Windows, 89.8);
        await StoreUnderAsync("another-rule", Windows);
        var former = (await FindingAsync()).Id;
        await PublishCoverageAsync(1, Linux, 95);
        await PublishCoverageAsync(3, Linux, 90);
        var finding = await _db.AnalysisFindings.SingleAsync(item => item.Id == former, Ct);
        finding.Fingerprint = PublishedFingerprint("custom.degradation", Windows);
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
        Assert.Equal(2, await _db.AnalysisFindings.CountAsync(item => item.Status == AnalysisFindingStatus.Open, Ct));
        return ((await _db.AnalysisFindings.AsNoTracking().SingleAsync(item => item.Id != former, Ct)).Id, former);
    }

    private static string PublishedFingerprint(string policyKey, string path) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"v2|threshold|{policyKey}|coverage.line.percent|project|multi|coverage-coverlet|{path}")));

    /// <summary>Gives the one finding the fingerprint the code before N24-2 computed: the path as published.</summary>
    private async Task StoreUnderAsync(string policyKey, string path)
    {
        var finding = await _db.AnalysisFindings.SingleAsync(Ct);
        finding.Fingerprint = PublishedFingerprint(policyKey, path);
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
    }

    private Task<AnalysisFinding> FindingAsync() => _db.AnalysisFindings.AsNoTracking().SingleAsync(Ct);

    /// <summary>What PipelineCoveragePublisher sends: the file's path, both as report path and as step name.</summary>
    private async Task<AnalysisGateStatus?> PublishCoverageAsync(int runId, string path, double percent) =>
        (await _service.PublishReportAsync(runId, new PublishAnalysisReportRequest
        {
            ScannerKey = "coverage-coverlet",
            ScannerName = "Coverlet",
            ScannerVersion = "project-lock",
            Category = AnalysisCategory.Coverage,
            Status = AnalysisReportStatus.Passed,
            Format = AnalysisReportFormat.MetricsJson,
            StartedAt = _now.AddMinutes(-1),
            CompletedAt = _now.AddSeconds(++_published),
            ReportPath = path,
            StepName = path,
            StageName = "Publish coverage",
            PipelineArtifactId = 100 + runId,
            ReportContent = $$"""
                { "metrics": [{ "key": "coverage.line.percent", "value": {{percent.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
                  "unit": "percent", "scope": "project", "language": "multi", "toolName": "Coverlet", "direction": "HigherIsBetter" }] }
                """
        }, Ct)).GateStatus;

    private Task<List<string>> OpenTitlesAsync() => _db.AnalysisFindings.AsNoTracking()
        .Where(item => item.Status == AnalysisFindingStatus.Open).Select(item => item.Title).ToListAsync(Ct);

    private PublishAnalysisReportRequest Jscpd(int runId, int percentage) => new()
    {
        ScannerKey = "jscpd",
        ScannerName = "jscpd",
        ScannerVersion = "5.4.2",
        Category = AnalysisCategory.Duplication,
        Status = AnalysisReportStatus.Passed,
        Format = AnalysisReportFormat.NativeJson,
        StartedAt = _now.AddMinutes(-1),
        CompletedAt = _now.AddSeconds(++_published),
        ReportPath = "jscpd-report.json",
        PipelineArtifactId = 100 + runId,
        StageName = "Check duplication",
        StepName = "Measure duplication",
        ReportContent = $$"""
            { "statistics": { "total": { "lines": 100, "clones": 0, "duplicatedLines": {{percentage}}, "percentage": {{percentage}} } }, "duplicates": [] }
            """
    };

    private PublishAnalysisReportRequest Ruff(int runId, string path, bool finding) => new()
    {
        ScannerKey = "ruff",
        ScannerName = "Ruff",
        ScannerVersion = "0.14.0",
        Category = AnalysisCategory.CodeQuality,
        Status = finding ? AnalysisReportStatus.Failed : AnalysisReportStatus.Passed,
        Format = AnalysisReportFormat.Sarif,
        StartedAt = _now.AddMinutes(-1),
        CompletedAt = _now.AddSeconds(++_published),
        ReportPath = path,
        StepName = path,
        StageName = "Lint source",
        PipelineArtifactId = 100 + runId,
        RuleSetHash = new string('c', 64),
        ReportContent = finding
            ? """
              { "runs": [{ "tool": { "driver": { "name": "ruff" } }, "results": [{
                "ruleId": "S608", "level": "error", "message": { "text": "Possible SQL injection" },
                "locations": [{ "physicalLocation": { "artifactLocation": { "uri": "tools/export.py" }, "region": { "startLine": 12 } } }]
              }] }] }
              """
            : """{ "runs": [{ "tool": { "driver": { "name": "ruff" } }, "results": [] }] }"""
    };
}
