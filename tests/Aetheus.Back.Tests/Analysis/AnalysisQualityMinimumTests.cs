// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Exceptions;
using Aetheus.Back.Services;
using Aetheus.Back.Tests.Pipelines;
using Aetheus.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Analysis;

/// <summary>
/// REG-27, REG-27b and REG-27c (user decisions 2026-12-27), through the ingestion and the YAML a run keeps of the shipped
/// <c>application-quality</c> template: a measure that got worse than in the previous analysis costs nothing, only the
/// minimum counts, 85 % for an application and 95 % for a package whose pipeline states it.
/// </summary>
public sealed class AnalysisQualityMinimumTests : IDisposable
{
    private const string Application = """
        name: demo-quality
        extends: application-quality@1
        stages: []
        """;

    /// <summary>What the pipeline of a package without interface writes.</summary>
    private const string Package = """
        name: demo-quality
        extends: application-quality@1
        parameters:
          - name: minimumCoverage
            type: number
            default: "95"
        stages: []
        """;

    private const string CoverageRule = "threshold.metric.quality.coverage.line";

    private readonly AppDbContext _db;
    private readonly AnalysisService _service;
    private readonly DateTime _now = new(2026, 12, 27, 20, 0, 0, DateTimeKind.Utc);
    private int _runs;

    public AnalysisQualityMinimumTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var time = new FakeTimeProvider(new DateTimeOffset(_now));
        _db = new AppDbContext(options, time);
        var organization = new Organization { Id = 1, Name = "Aetheus", Slug = "aetheus" };
        var project = new Project { Id = 1, Name = "Demo", OrganizationId = 1, Organization = organization, DefaultBranch = "main" };
        _db.Pipelines.Add(new Pipeline { Id = 1, Name = "demo-quality", ProjectId = 1, Project = project });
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

    /// <summary>The case of 2026-12-27: 91.14 then 91.12.</summary>
    [Fact]
    public async Task ACoverageLowerThanTheOneBefore_KeepsTheA_AndOpensNoFinding()
    {
        await PublishCoverageAsync(Application, 91.14);
        var second = await PublishCoverageAsync(Application, 91.12);

        Assert.Equal((AnalysisGrade.A, AnalysisGateStatus.Passed, 0), (second.Grade, second.Status, second.WarningCount));
        Assert.Empty(await _db.AnalysisFindings.AsNoTracking().ToListAsync(Ct));
        // The previous value stays recorded, for information.
        Assert.Contains(await _db.AnalysisMetrics.AsNoTracking().ToListAsync(Ct), metric => metric.BaselineValue == 91.14);
    }

    [Theory]
    [InlineData(false, 85, AnalysisGrade.A)]
    [InlineData(false, 84.9, AnalysisGrade.B)]
    [InlineData(true, 95, AnalysisGrade.A)]
    [InlineData(true, 94.9, AnalysisGrade.B)]
    public async Task TheAStartsAtTheMinimum_AndTheFindingOpensUnderTheSameValue(bool package, double coverage, AnalysisGrade expected)
    {
        var evaluation = await PublishCoverageAsync(package ? Package : Application, coverage);

        Assert.Equal(expected, evaluation.Grade);
        var findings = await _db.AnalysisFindings.AsNoTracking().ToListAsync(Ct);
        if (expected == AnalysisGrade.A)
        {
            Assert.Empty(findings);
            Assert.Equal(AnalysisGateStatus.Passed, evaluation.Status);
            return;
        }
        var finding = Assert.Single(findings);
        Assert.Equal((CoverageRule, AnalysisFindingStatus.Open), (finding.RuleId, finding.Status));
        Assert.Contains($"the threshold is {(package ? 95 : 85)}", finding.Message, StringComparison.Ordinal);
        // The delivery goes on (user decision 2026-12-27): the coverage lowers the grade and blocks nothing.
        Assert.Equal((AnalysisGateStatus.Warning, 0), (evaluation.Status, evaluation.BlockerCount));
    }

    /// <summary>The coverage alone never goes under E, and only a rule that says "block" stops a delivery.</summary>
    [Theory]
    [InlineData("recommended", 80, AnalysisGrade.B)]
    [InlineData("strict", 80, AnalysisGrade.B)]
    [InlineData("inherit", 80, AnalysisGrade.B)]
    [InlineData("recommended", 20, AnalysisGrade.E)]
    [InlineData("recommended", 5, AnalysisGrade.E)]
    [InlineData("recommended", 0, AnalysisGrade.E)]
    public async Task ALowCoverage_LowersTheGradeDownToE_AndStopsNoDelivery(string preset, double coverage, AnalysisGrade expected)
    {
        var yaml = (await ResolvedAsync(Application)).Replace(
            "analysis_preset: recommended", $"analysis_preset: {preset}", StringComparison.Ordinal);
        Assert.Contains($"analysis_preset: {preset}", yaml, StringComparison.Ordinal);

        var evaluation = await PublishCoverageAsync(Application, coverage, yaml);

        Assert.Equal((expected, AnalysisGateStatus.Warning, 0), (evaluation.Grade, evaluation.Status, evaluation.BlockerCount));
    }

    /// <summary>Written in the pipeline or stored for the project: the explicit block stands, also over a preset.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExplicitBlockOnTheCoverage_StillBlocks(bool inThePipeline)
    {
        var yaml = await ResolvedAsync(Application);
        if (inThePipeline)
            yaml = """
                stages:
                  - name: Quality
                    steps:
                      - name: Gate
                        type: analysis-gate
                        analysis_scope: quality
                        analysis_preset: recommended
                        analysis_rules:
                          - key: quality.coverage.line
                            minimum: 85
                            behavior: block
                """;
        else
        {
            _db.AnalysisPolicies.Add(new AnalysisPolicy
            {
                PolicyKey = "quality.coverage.line",
                Name = "Line coverage",
                OrganizationId = 1,
                ProjectId = 1,
                MetricKey = "coverage.line.percent",
                Operator = AnalysisPolicyOperator.LessThan,
                Threshold = 85,
                Behavior = AnalysisGateBehavior.Block,
                Enabled = true,
                Version = 1
            });
            await _db.SaveChangesAsync(Ct);
        }

        var evaluation = await PublishCoverageAsync(Application, 80, yaml);

        Assert.Equal((AnalysisGateStatus.Blocked, 1), (evaluation.Status, evaluation.BlockerCount));
    }

    /// <summary>Another measure of the same project still falls to F.</summary>
    [Fact]
    public async Task AnotherCause_CanStillGiveAnF()
    {
        var evaluation = await PublishAsync(
            "roslyn-metrics", "complexity.cyclomatic.maximum", 60, await ResolvedAsync(Application));

        Assert.Equal(AnalysisGrade.F, evaluation.Grade);
    }

    /// <summary>A finding opened before the rule was removed closes at the next analysis of its project, whatever that
    /// analysis measures and whatever was decided on the finding, with the reason that is its own; it never comes back.</summary>
    [Theory]
    [InlineData("quality.metric.degradation", AnalysisFindingStatus.Open)]
    [InlineData("quality.complexity.high-methods", AnalysisFindingStatus.Open)]
    [InlineData("quality.complexity.average", AnalysisFindingStatus.Open)]
    [InlineData("quality.metric.degradation", AnalysisFindingStatus.Accepted)]
    public async Task AFindingOfARetiredRule_ClosesAtTheNextAnalysis_AndNeverReopens(string key, AnalysisFindingStatus status)
    {
        var retired = await SeedFindingAsync(1, $"threshold.metric.{key}", status);
        var other = await SeedFindingAsync(1, "S608", AnalysisFindingStatus.Open);

        await PublishCoverageAsync(Application, 91);

        var closed = await FindingAsync(retired);
        Assert.Equal((AnalysisFindingStatus.Fixed, AnalysisFindingResolution.RuleRetired), (closed.Status, closed.Resolution));
        Assert.Equal((_now, true), (closed.ResolvedAt, closed.ResolvedByAnalysisReportId > 0));
        Assert.Equal(AnalysisFindingStatus.Open, (await FindingAsync(other)).Status);

        await PublishCoverageAsync(Application, 90);
        Assert.Equal(AnalysisFindingStatus.Fixed, (await FindingAsync(retired)).Status);
        Assert.Equal(2, await _db.AnalysisFindings.CountAsync(Ct));
    }

    [Fact]
    public async Task AFindingOfARetiredRule_OfAnotherProject_WaitsForItsOwnAnalysis()
    {
        _db.Projects.Add(new Project { Id = 2, Name = "Other", OrganizationId = 1 });
        await _db.SaveChangesAsync(Ct);
        var other = await SeedFindingAsync(2, "threshold.metric.quality.metric.degradation", AnalysisFindingStatus.Open);

        await PublishCoverageAsync(Application, 91);

        Assert.Equal(AnalysisFindingStatus.Open, (await FindingAsync(other)).Status);
    }

    /// <summary>An override stored for the platform, the organization or the project, or written in the pipeline, does not
    /// bring a retired rule back.</summary>
    [Theory]
    [InlineData("platform")]
    [InlineData("organization")]
    [InlineData("project")]
    [InlineData("pipeline")]
    public async Task AnOverrideOfARetiredRule_AppliesNothing(string scope)
    {
        const string key = "quality.metric.degradation";
        if (scope != "pipeline")
        {
            _db.AnalysisPolicies.Add(new AnalysisPolicy
            {
                PolicyKey = key,
                Name = key,
                OrganizationId = scope == "platform" ? null : 1,
                ProjectId = scope == "project" ? 1 : null,
                MetricKey = "*",
                Operator = AnalysisPolicyOperator.Degraded,
                Threshold = 0,
                Behavior = AnalysisGateBehavior.Block,
                Enabled = true,
                Version = 1
            });
            await _db.SaveChangesAsync(Ct);
        }
        var yaml = scope == "pipeline" ? $$"""
            stages:
              - name: Quality
                steps:
                  - name: Gate
                    type: analysis-gate
                    analysis_scope: quality
                    analysis_rules:
                      - key: {{key}}
                        metric: "*"
                        operator: degraded
                        threshold: 0
                        behavior: block
            """ : null;

        await PublishCoverageAsync(Application, 95, yaml);
        var evaluation = await PublishCoverageAsync(Application, 90, yaml);

        Assert.Equal(AnalysisGateStatus.Passed, evaluation.Status);
        Assert.Empty(await _db.AnalysisFindings.AsNoTracking().ToListAsync(Ct));
        Assert.DoesNotContain(await _service.GetPoliciesAsync(1, Ct), policy => policy.PolicyKey == key);
    }

    [Fact]
    public async Task ANewRule_CannotTakeTheKeyOfARetiredOne()
    {
        var refusal = await Assert.ThrowsAsync<BadRequestException>(() => _service.CreatePolicyAsync(1, new UpsertAnalysisPolicyRequest
        {
            PolicyKey = "quality.metric.degradation",
            Name = "Back again",
            MetricKey = "*",
            Operator = AnalysisPolicyOperator.Degraded,
            Threshold = 0
        }, Ct));

        Assert.Contains("retired", refusal.Message, StringComparison.Ordinal);
    }

    private const string ComplexityRule = "threshold.metric.quality.complexity.maximum";

    [Theory]
    [InlineData(3, AnalysisGrade.A)]
    [InlineData(3.1, AnalysisGrade.B)]
    public async Task TheDuplication_LosesTheA_AndOpensItsFinding_PastTheSameValue(double percent, AnalysisGrade expected)
    {
        var evaluation = await PublishAsync("jscpd-metrics", "duplication.percentage", percent, await ResolvedAsync(Application));

        Assert.Equal(expected, evaluation.Grade);
        var rules = await _db.AnalysisFindings.AsNoTracking().Select(finding => finding.RuleId).ToListAsync(Ct);
        Assert.Equal(expected == AnalysisGrade.A ? [] : ["threshold.metric.quality.duplication.percentage"], rules);
    }

    /// <summary>A method over 15 is published as a finding with its name by the same step: the maximum adds none, still
    /// warns and still costs the A.</summary>
    [Theory]
    [InlineData("roslyn-metrics", 15, AnalysisGrade.A, 0)]
    [InlineData("roslyn-metrics", 16, AnalysisGrade.B, 0)]
    [InlineData("source-metrics", 16, AnalysisGrade.B, 0)]
    // A metrics report whose scanner names no method: the maximum is then the only finding.
    [InlineData("house-metrics", 16, AnalysisGrade.B, 1)]
    public async Task TheMaximumComplexity_LosesTheA_AndNeverDoublesTheFindingOfItsMethod(
        string scanner, double maximum, AnalysisGrade expected, int findings)
    {
        var evaluation = await PublishAsync(
            scanner, "complexity.cyclomatic.maximum", maximum, await ResolvedAsync(Application));

        Assert.Equal((expected, expected == AnalysisGrade.A ? 0 : 1), (evaluation.Grade, evaluation.WarningCount));
        var rules = await _db.AnalysisFindings.AsNoTracking().Select(finding => finding.RuleId).ToListAsync(Ct);
        Assert.Equal(Enumerable.Repeat(ComplexityRule, findings), rules);
    }

    /// <summary>A rule stricter than the platform's, crossed by a method the scanner does not report: the maximum speaks.</summary>
    [Fact]
    public async Task AStricterRule_CrossedByAMethodThatIsNoFinding_OpensItsOwn()
    {
        const string yaml = """
            stages:
              - name: Quality
                steps:
                  - name: Gate
                    type: analysis-gate
                    analysis_scope: quality
                    analysis_rules:
                      - key: quality.complexity.maximum
                        maximum: 10
            """;

        await PublishAsync("roslyn-metrics", "complexity.cyclomatic.maximum", 12, yaml);

        Assert.Equal(ComplexityRule, (await _db.AnalysisFindings.AsNoTracking().SingleAsync(Ct)).RuleId);
    }

    /// <summary>The finding of the maximum opened before: it closes with its own reason while its methods stay over the
    /// threshold, unless it was decided on, as the decision lifts the alert of the rule.</summary>
    [Theory]
    [InlineData(AnalysisFindingStatus.Open)]
    [InlineData(AnalysisFindingStatus.Accepted)]
    public async Task AnEarlierFindingOfTheMaximum_LeavesThePlaceToItsMethods_UnlessItWasDecided(AnalysisFindingStatus status)
    {
        var yaml = await ResolvedAsync(Application);
        // The identity the real ingestion gives it, taken from a scanner that names no method, then moved to the C# one.
        await PublishAsync("house-metrics", "complexity.cyclomatic.maximum", 30, yaml);
        var stored = await _db.AnalysisFindings.SingleAsync(Ct);
        var report = new AnalysisReport { ScannerKey = "roslyn-metrics", StepName = ModulePath, ReportPath = ModulePath, StageName = Stage };
        var policy = AnalysisDefaultPolicyCatalog.Policies.Single(item => item.PolicyKey == "quality.complexity.maximum");
        var metric = await _db.AnalysisMetrics.AsNoTracking().SingleAsync(Ct);
        stored.Fingerprint = AnalysisThresholdFindings.Fingerprint(report, policy, metric);
        stored.Status = status;
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();

        var evaluation = await PublishAsync("roslyn-metrics", "complexity.cyclomatic.maximum", 30, yaml);

        var finding = await _db.AnalysisFindings.AsNoTracking().SingleAsync(Ct);
        if (status == AnalysisFindingStatus.Open)
        {
            Assert.Equal((AnalysisFindingStatus.Fixed, AnalysisFindingResolution.ReportedOnEachElement), (finding.Status, finding.Resolution));
            Assert.Equal(1, evaluation.WarningCount);
            return;
        }
        Assert.Equal((AnalysisFindingStatus.Accepted, 0), (finding.Status, evaluation.WarningCount));
    }

    private const string ModulePath = ".pipeline-quality/measure.json";
    private const string Stage = "Measure quality";

    private static async Task<string> ResolvedAsync(string pipeline) => (await ShippedTemplateResolution.ResolveWithSnapshotAsync(
        "application-quality", "generic/application-quality.yaml", pipeline, [])).Yaml;

    private async Task<AnalysisEvaluation> PublishCoverageAsync(string pipeline, double percent, string? yaml = null) =>
        await PublishAsync("coverage-coverlet", "coverage.line.percent", percent, yaml ?? await ResolvedAsync(pipeline));

    private async Task<AnalysisEvaluation> PublishAsync(string scanner, string metric, double value, string yaml)
    {
        var coverage = metric.StartsWith("coverage.", StringComparison.Ordinal);
        var runId = ++_runs;
        _db.PipelineRuns.Add(new PipelineRun { Id = runId, PipelineId = 1, Status = PipelineStatus.Success, BranchName = "main", CommitHash = new string('a', 40), YamlSnapshot = yaml });
        _db.PipelineArtifacts.Add(new PipelineArtifact { Id = 100 + runId, PipelineId = 1, PipelineRunId = runId, Name = $"analysis-{runId}", FilePath = $"analysis-{runId}.zip" });
        await _db.SaveChangesAsync(Ct);
        var report = await _service.PublishReportAsync(runId, new PublishAnalysisReportRequest
        {
            ScannerKey = scanner,
            ScannerName = scanner,
            ScannerVersion = "project-lock",
            Category = coverage ? AnalysisCategory.Coverage
                : metric.StartsWith("duplication.", StringComparison.Ordinal) ? AnalysisCategory.Duplication
                : AnalysisCategory.CodeQuality,
            Status = AnalysisReportStatus.Passed,
            Format = AnalysisReportFormat.MetricsJson,
            StartedAt = _now.AddMinutes(-1),
            CompletedAt = _now,
            ReportPath = ModulePath,
            StepName = ModulePath,
            StageName = Stage,
            PipelineArtifactId = 100 + runId,
            ReportContent = $$"""
                { "metrics": [{ "key": "{{metric}}", "value": {{value.ToString(CultureInfo.InvariantCulture)}},
                  "unit": "percent", "scope": "project", "language": "multi", "toolName": "{{scanner}}", "direction": "{{(coverage ? "HigherIsBetter" : "LowerIsBetter")}}" }] }
                """
        }, Ct);
        return await _db.AnalysisEvaluations.AsNoTracking().SingleAsync(item => item.AnalysisReportId == report.Id, Ct);
    }

    /// <summary>A finding as the former rule left it: open (or decided), born of no report this test publishes.</summary>
    private async Task<int> SeedFindingAsync(int projectId, string ruleId, AnalysisFindingStatus status)
    {
        var finding = new AnalysisFinding
        {
            OrganizationId = 1,
            ProjectId = projectId,
            Fingerprint = Guid.NewGuid().ToString("N"),
            FingerprintVersion = 2,
            RuleId = ruleId,
            Category = AnalysisCategory.CodeQuality,
            Severity = AnalysisSeverity.Medium,
            Confidence = AnalysisConfidence.High,
            Title = ruleId,
            Message = ruleId,
            Status = status,
            FirstSeenAt = _now.AddDays(-1),
            LastSeenAt = _now.AddDays(-1)
        };
        _db.AnalysisFindings.Add(finding);
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
        return finding.Id;
    }

    private Task<AnalysisFinding> FindingAsync(int id) => _db.AnalysisFindings.AsNoTracking().SingleAsync(item => item.Id == id, Ct);
}
