// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Aetheus.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Aetheus.Back.IntegrationTests;

/// <summary>R1-36 / ADR-053 on PostgreSQL, through the real ingestion: a coverage under its threshold is a
/// finding, the same finding from one run to the next, accepted it stops warning, fixed when the coverage is
/// back over the threshold, and open again when it falls under it again.</summary>
public sealed class AnalysisThresholdFindingIntegrationTests(PostgresFixture fixture) : RelationalTestBase(fixture)
{
    private const string RuleId = "threshold.metric.quality.coverage.line";

    [Fact]
    public async Task R136_ACoverageUnderItsThreshold_IsATrackedFinding_ThatCanBeDecidedAndFixed()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        var pipelineId = await SeedPipelineAsync(ct);

        // Run 1: 70 % is under the 85 % default. One finding, one warning, counted once.
        var first = await PublishAsync(pipelineId, 70, ct);
        var evaluation = await EvaluationOfAsync(first.Id, ct);
        Assert.Equal((AnalysisGateStatus.Warning, 1, 0), (evaluation.Status, evaluation.WarningCount, evaluation.BlockerCount));
        var finding = await SingleThresholdFindingAsync(ct);
        Assert.Equal(AnalysisFindingStatus.Open, finding.Status);
        Assert.Equal(AnalysisSeverity.Medium, finding.Severity);
        Assert.Equal(AnalysisCategory.Coverage, finding.Category);
        Assert.Equal(RuleId, finding.RuleId);

        // Run 2: 65 %, worse. The same finding, a second occurrence, no second finding.
        await PublishAsync(pipelineId, 65, ct);
        var again = await SingleThresholdFindingAsync(ct);
        Assert.Equal(finding.Id, again.Id);
        await using (var db = NewContext())
            Assert.Equal(2, await db.AnalysisFindingOccurrences.CountAsync(item => item.AnalysisFindingId == finding.Id, ct));

        // Accepted: the rule no longer warns for it.
        await SetStatusAsync(finding.Id, AnalysisFindingStatus.Accepted, ct);
        var accepted = await PublishAsync(pipelineId, 60, ct);
        var acceptedEvaluation = await EvaluationOfAsync(accepted.Id, ct);
        Assert.Equal((AnalysisGateStatus.Passed, 0), (acceptedEvaluation.Status, acceptedEvaluation.WarningCount));
        Assert.Equal(AnalysisFindingStatus.Accepted, (await SingleThresholdFindingAsync(ct)).Status);

        // Back over the threshold: the finding is fixed, not deleted.
        await PublishAsync(pipelineId, 91, ct);
        var fixedFinding = await SingleThresholdFindingAsync(ct);
        Assert.Equal(finding.Id, fixedFinding.Id);
        Assert.Equal(AnalysisFindingStatus.Fixed, fixedFinding.Status);
        Assert.NotNull(fixedFinding.ResolvedAt);

        // Under it again: the same finding, open again, and the rule warns once more.
        var regressed = await PublishAsync(pipelineId, 50, ct);
        var reopened = await SingleThresholdFindingAsync(ct);
        Assert.Equal(finding.Id, reopened.Id);
        Assert.Equal(AnalysisFindingStatus.Open, reopened.Status);
        Assert.Equal(1, (await EvaluationOfAsync(regressed.Id, ct)).WarningCount);
    }

    /// <summary>REG-27 on PostgreSQL: a finding a degradation rule opened, then an analysis without that rule. It closes by
    /// itself with its own reason, still lower measures never open it again, and an override stored for the former key
    /// brings nothing back.</summary>
    [Fact]
    public async Task REG27_AFindingOfTheFormerDegradationRule_ClosesAtTheNextAnalysis_AndNeverReopens()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        var pipelineId = await SeedPipelineAsync(ct);
        // The finding is opened by the real ingestion, by the former rule under a free key, then stored under its own key.
        await using (var db = NewContext())
        {
            db.AnalysisPolicies.Add(new AnalysisPolicy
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
            await db.SaveChangesAsync(ct);
        }
        await PublishAsync(pipelineId, 91.14, ct);
        await using (var db = NewContext())
            await db.PipelineRuns.ExecuteUpdateAsync(set => set.SetProperty(run => run.Status, PipelineStatus.Success), ct);
        await PublishAsync(pipelineId, 91.12, ct);
        var opened = await SingleThresholdFindingAsync(ct);
        Assert.Equal(AnalysisFindingStatus.Open, opened.Status);
        await using (var db = NewContext())
        {
            await db.AnalysisFindings.ExecuteUpdateAsync(
                set => set.SetProperty(item => item.RuleId, "threshold.metric.quality.metric.degradation"), ct);
            await db.AnalysisPolicies.ExecuteUpdateAsync(
                set => set.SetProperty(item => item.PolicyKey, "quality.metric.degradation"), ct);
        }

        foreach (var lower in new[] { 91.10, 90, 89 })
        {
            var report = await PublishAsync(pipelineId, lower, ct);
            await using (var db = NewContext())
                await db.PipelineRuns.ExecuteUpdateAsync(set => set.SetProperty(run => run.Status, PipelineStatus.Success), ct);

            Assert.Equal((AnalysisGateStatus.Passed, 0),
                ((await EvaluationOfAsync(report.Id, ct)).Status, (await EvaluationOfAsync(report.Id, ct)).WarningCount));
            var closed = await SingleThresholdFindingAsync(ct);
            Assert.Equal((opened.Id, AnalysisFindingStatus.Fixed, AnalysisFindingResolution.RuleRetired),
                (closed.Id, closed.Status, closed.Resolution));
        }
    }

    /// <summary>ADR-067: a warning of the build is a finding with its file and line, it costs the A, and it closes by itself
    /// when the next build no longer raises it. A run that measured nothing publishes no report and closes nothing.</summary>
    [Fact]
    public async Task ABuildWarning_IsAFindingThatCostsTheA_AndClosesWhenTheNextBuildIsClean()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        var pipelineId = await SeedPipelineAsync(ct, BuildWarningsYaml);

        var dirty = await PublishAsync(pipelineId, BuildWarnings("""
            { "ruleId": "CS0168", "level": "warning", "message": { "text": "The variable 'unused' is declared but never used" },
              "partialFingerprints": { "buildWarning/v1": "src/Thing.cs|unused|1" },
              "locations": [ { "physicalLocation": { "artifactLocation": { "uri": "src/Thing.cs" }, "region": { "startLine": 3 } } } ] }
            """), ct);

        Assert.Equal(AnalysisGrade.B, (await EvaluationOfAsync(dirty.Id, ct)).Grade);
        var open = await SingleBuildWarningAsync(ct);
        Assert.Equal((AnalysisFindingStatus.Open, "CS0168"), (open.Status, open.RuleId));
        await using (var db = NewContext())
        {
            var occurrence = await db.AnalysisFindingOccurrences.AsNoTracking().SingleAsync(item => item.AnalysisFindingId == open.Id, ct);
            Assert.Equal(("MSBuild", "src/Thing.cs", 3), (occurrence.ToolName, occurrence.FilePath, occurrence.StartLine));
        }

        var clean = await PublishAsync(pipelineId, BuildWarnings(string.Empty), ct);

        Assert.Equal(AnalysisGrade.A, (await EvaluationOfAsync(clean.Id, ct)).Grade);
        var closed = await SingleBuildWarningAsync(ct);
        Assert.Equal((open.Id, AnalysisFindingStatus.Fixed), (closed.Id, closed.Status));
    }

    /// <summary>ADR-067: the quality run of a CI built by an agent older than the function says so in a step output, and the
    /// grade of its next report says why the measure is missing. A step that failed says nothing.</summary>
    [Theory]
    [InlineData(TaskExecutionStatus.Success, "agent-too-old", AnalysisMeasureMissingCause.AgentTooOld)]
    [InlineData(TaskExecutionStatus.Success, "false", null)]
    [InlineData(TaskExecutionStatus.Failed, "agent-too-old", null)]
    public async Task AMeasureAnOldAgentCouldNotTake_SaysWhyInTheGrade(
        TaskExecutionStatus status, string output, AnalysisMeasureMissingCause? expected)
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        var pipelineId = await SeedPipelineAsync(ct, BuildWarningsYaml);

        var report = await PublishAsync(pipelineId, CoverageReport(91), ct, new PipelineStepRun
        {
            StageName = "Quality",
            StepName = "Run project quality commands",
            Status = status,
            OutputVariablesJson = JsonSerializer.Serialize(new Dictionary<string, string> { ["BUILD_WARNINGS_REPORT"] = output })
        });

        var snapshot = (await EvaluationOfAsync(report.Id, ct)).GradeSnapshotJson;
        var measure = Assert.Single(AnalysisGradeEngine.Aggregate([snapshot])!.Domains.SelectMany(domain => domain.Measures));
        Assert.Equal((false, expected), (measure.Observed, measure.MissingCause));
    }

    /// <summary>N24-2 on PostgreSQL: a Linux and a Windows agent write the same file's path with their own separator.
    /// They are one module with one finding, each system read against its own previous measure (the baseline
    /// query), and a finding closes when the same file, analysed on the other OS, no longer carries it (the
    /// sweep).</summary>
    [Fact]
    public async Task N242_TheSamePathFromALinuxAndAWindowsAgent_IsOneModuleAndOneSource()
    {
        await ResetAndMigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        var pipelineId = await SeedPipelineAsync(ct);
        PublishAnalysisReportRequest Coverage(string path, double percent) =>
            CoverageReport(percent) with { ReportPath = path, StepName = path };
        PublishAnalysisReportRequest Ruff(string path, string results) => BuildWarnings(results) with
        {
            ScannerKey = "ruff",
            ScannerName = "Ruff",
            Category = AnalysisCategory.CodeQuality,
            ReportPath = path,
            StepName = path
        };
        const string Result = """{ "ruleId": "S608", "level": "error", "message": { "text": "Possible SQL injection" }, "locations": [ { "physicalLocation": { "artifactLocation": { "uri": "a.py" }, "region": { "startLine": 3 } } } ] }""";
        async Task PublishOnSuccessfulRunAsync(PublishAnalysisReportRequest request)
        {
            await PublishAsync(pipelineId, request, ct);
            await using var db = NewContext();
            await db.PipelineRuns.ExecuteUpdateAsync(set => set.SetProperty(run => run.Status, PipelineStatus.Success), ct);
        }

        // No system rule compares with the previous analysis any more (REG-27): a user's rule does.
        await using (var db = NewContext())
        {
            db.AnalysisPolicies.Add(new AnalysisPolicy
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
            await db.SaveChangesAsync(ct);
        }
        const string Linux = "out/net/coverage.cobertura.xml";
        const string Windows = @"out\net\coverage.cobertura.xml";
        // Ikaeros's sequence: the gap between the two systems is no degradation.
        foreach (var (path, percent) in new[] { (Windows, 94.79), (Linux, 95.03), (Windows, 94.80), (Linux, 95.03) })
            await PublishOnSuccessfulRunAsync(Coverage(path, percent));
        await using (var none = NewContext())
            Assert.Empty(await none.AnalysisFindings.AsNoTracking().ToListAsync(ct));

        // A drop of one system opens against its own previous measure, and closes once a system is not worse than its own.
        await PublishOnSuccessfulRunAsync(Coverage(Linux, 90));
        var dropped = await SingleThresholdFindingAsync(ct);
        Assert.Equal(AnalysisFindingStatus.Open, dropped.Status);
        Assert.Contains("it was 95.03 in", dropped.Message, StringComparison.Ordinal);
        await PublishOnSuccessfulRunAsync(Coverage(Windows, 89.8));
        Assert.Equal(AnalysisFindingStatus.Open, (await SingleThresholdFindingAsync(ct)).Status);
        // A mixed path is the same module, written by a Windows agent.
        await PublishOnSuccessfulRunAsync(Coverage(@"out\net/coverage.cobertura.xml", 89.8));
        var closed = await SingleThresholdFindingAsync(ct);
        Assert.Equal((dropped.Id, AnalysisFindingStatus.Fixed), (closed.Id, closed.Status));

        await PublishOnSuccessfulRunAsync(Ruff("a/ruff.sarif", Result));
        await PublishOnSuccessfulRunAsync(Ruff(@"b\ruff.sarif", Result));
        await PublishOnSuccessfulRunAsync(Ruff("b/ruff.sarif", string.Empty));
        await PublishOnSuccessfulRunAsync(Ruff(@"a\ruff.sarif", string.Empty));
        await using var read = NewContext();
        var swept = await read.AnalysisFindings.AsNoTracking().SingleAsync(item => item.RuleId == "S608", ct);
        Assert.Equal(AnalysisFindingStatus.Fixed, swept.Status);
    }

    private async Task<AnalysisFinding> SingleBuildWarningAsync(CancellationToken ct)
    {
        await using var db = NewContext();
        return await db.AnalysisFindings.AsNoTracking().SingleAsync(item => item.Category == AnalysisCategory.BuildWarnings, ct);
    }

    /// <summary>The report the agent's lint step publishes for a log of build warnings.</summary>
    private static PublishAnalysisReportRequest BuildWarnings(string results) => new()
    {
        ScannerKey = "pipeline-sarif-lint",
        ScannerName = "Pipeline SARIF BuildWarnings",
        ScannerVersion = "2.1.0",
        Category = AnalysisCategory.BuildWarnings,
        Status = AnalysisReportStatus.Passed,
        Format = AnalysisReportFormat.Sarif,
        StartedAt = DateTime.UtcNow.AddMinutes(-1),
        CompletedAt = DateTime.UtcNow,
        ReportPath = ".pipeline-artifacts/build-evidence/build-warnings.sarif",
        StepName = "Publish the build warnings",
        ReportContent = $$"""{ "version": "2.1.0", "runs": [ { "tool": { "driver": { "name": "MSBuild" } }, "results": [ {{results}} ] } ] }"""
    };

    private const string BuildWarningsYaml = """
        name: quality
        trigger: manual
        stages:
          - name: Publish build warnings
            condition: "eq(variables['BUILD_WARNINGS_REPORT'], 'true')"
            steps:
              - name: Publish the build warnings
                type: lint
                analysis_category: build-warnings
                target_files: [build-warnings.sarif]
          - name: Quality
            depends_on: [Publish build warnings]
            steps:
              - name: Grade
                type: analysis-gate
                analysis_scope: quality
                analysis_grading:
                  version: 1
                  minimum_grade: F
                  required_domains: [code-quality]
                  rules:
                    - key: grade.build.warnings
                      domain: code-quality
                      severity: medium
                      category: build-warnings
                      direction: lower-is-better
                      a: 0
                      b: 5
                      c: 20
        """;

    private async Task<AnalysisFinding> SingleThresholdFindingAsync(CancellationToken ct)
    {
        await using var db = NewContext();
        return await db.AnalysisFindings.AsNoTracking().SingleAsync(item => item.RuleId.StartsWith("threshold.metric."), ct);
    }

    private async Task<AnalysisEvaluation> EvaluationOfAsync(int reportId, CancellationToken ct)
    {
        await using var db = NewContext();
        return await db.AnalysisEvaluations.AsNoTracking().SingleAsync(item => item.AnalysisReportId == reportId, ct);
    }

    private async Task SetStatusAsync(int findingId, AnalysisFindingStatus status, CancellationToken ct)
    {
        await using var db = NewContext();
        await db.AnalysisFindings.Where(item => item.Id == findingId)
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.Status, status), ct);
    }

    private Task<AnalysisReportDto> PublishAsync(int pipelineId, double coverage, CancellationToken ct) =>
        PublishAsync(pipelineId, CoverageReport(coverage), ct);

    private async Task<AnalysisReportDto> PublishAsync(int pipelineId, PublishAnalysisReportRequest request, CancellationToken ct,
        PipelineStepRun? step = null)
    {
        int runId;
        int artifactId;
        await using (var db = NewContext())
        {
            var run = new PipelineRun
            {
                PipelineId = pipelineId,
                Status = PipelineStatus.Running,
                StartedAt = DateTime.UtcNow,
                BranchName = "main",
                CommitHash = new string('a', 40)
            };
            if (step is not null) run.StepRuns.Add(step);
            db.PipelineRuns.Add(run);
            await db.SaveChangesAsync(ct);
            var artifact = new PipelineArtifact
            {
                PipelineId = pipelineId,
                PipelineRunId = run.Id,
                Name = $"analysis-{request.ScannerKey}",
                FilePath = request.ReportPath!
            };
            db.PipelineArtifacts.Add(artifact);
            await db.SaveChangesAsync(ct);
            (runId, artifactId) = (run.Id, artifact.Id);
        }

        await using var publish = NewContext();
        return await CreateService(publish).PublishReportAsync(runId, request with { PipelineArtifactId = artifactId }, ct);
    }

    private static PublishAnalysisReportRequest CoverageReport(double coverage) => new()
    {
        ScannerKey = "coverlet",
        ScannerName = "Coverlet",
        ScannerVersion = "1",
        Category = AnalysisCategory.Coverage,
        Status = AnalysisReportStatus.Passed,
        Format = AnalysisReportFormat.MetricsJson,
        StartedAt = DateTime.UtcNow.AddMinutes(-1),
        CompletedAt = DateTime.UtcNow,
        ReportPath = "coverage-metrics.json",
        StepName = "Back",
        ReportContent = JsonSerializer.Serialize(new
        {
            metrics = new[]
            {
                new
                {
                    key = "coverage.line.percent",
                    value = coverage,
                    unit = "percent",
                    scope = "project",
                    language = "csharp",
                    toolName = "Coverlet",
                    direction = "HigherIsBetter"
                }
            }
        })
    };

    private async Task<int> SeedPipelineAsync(CancellationToken ct, string yaml = Yaml)
    {
        await using var db = NewContext();
        var organization = new Organization { Name = "Thresholds", Slug = $"thresholds-{Guid.NewGuid():N}" };
        db.Organizations.Add(organization);
        await db.SaveChangesAsync(ct);
        var project = new Project { Name = "Project", OrganizationId = organization.Id, DefaultBranch = "main" };
        db.Projects.Add(project);
        await db.SaveChangesAsync(ct);
        var pipeline = new Pipeline { Name = "Quality", ProjectId = project.Id, YamlDefinition = yaml };
        db.Pipelines.Add(pipeline);
        await db.SaveChangesAsync(ct);
        return pipeline.Id;
    }

    private const string Yaml = """
        name: quality
        trigger: manual
        stages:
          - name: Quality
            steps:
              - name: Gate
                type: analysis-gate
                analysis_scope: quality
        """;

    private static AnalysisService CreateService(AppDbContext db)
    {
        var repository = new AnalysisRepository(db);
        var runtime = Options.Create(new AnalysisPlatformOptions());
        return new AnalysisService(
            repository,
            new AnalysisIngestGate(runtime),
            new AnalysisPolicyEngine(repository),
            RunQualitySettingsKit.ReaderOf(db),
            TimeProvider.System,
            Substitute.For<IAuditService>(),
            new DbTransactionScope(db),
            Substitute.For<IEntityChangeNotifier>(),
            Substitute.For<INotificationService>(),
            Substitute.For<IDependencyTrackOutbox>(),
            runtime,
            Options.Create(new DependencyTrackOptions()));
    }
}
