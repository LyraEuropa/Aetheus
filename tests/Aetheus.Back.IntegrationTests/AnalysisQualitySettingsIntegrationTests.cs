// SPDX-License-Identifier: EUPL-1.2
using System.Net.Http.Json;
using System.Text.Json;
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>PLAN-004, lot 2, on PostgreSQL and over HTTP, through the services the server wires: the settings saved by the
/// API grade the next run, the run keeps them, and those of another organization change nothing.</summary>
public sealed class AnalysisQualitySettingsIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private const string Minimum = QualitySettingKeys.LineCoverageMinimum;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheSettingsSavedByTheApi_GradeTheNextRun_AndThatRunKeepsThem()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "aqs");
        var other = await RbacAuditSeed.SeedTenantAsync(factory.Services, "aqo");
        await SaveAsync(admin, $"organizations/{other.OrganizationId}", 0, (Minimum, 99));

        var before = await PublishAsync(factory, admin, tenant, GateYaml(null));
        await SaveAsync(admin, $"projects/{tenant.ProjectId}", 0, (Minimum, 95));
        var project = await PublishAsync(factory, admin, tenant, GateYaml(null));
        var pipeline = await PublishAsync(factory, admin, tenant, GateYaml("quality_settings: { coverage: { line: { minimum: 88 } } }"));

        Assert.Equal([AnalysisGrade.A, AnalysisGrade.B, AnalysisGrade.A], new[] { before, project, pipeline }.Select(run => run.Grade.OverallGrade));
        Assert.Equal((AnalysisPolicyScope.System, 85d, null, 0), Origin(before.Grade));
        Assert.Equal((AnalysisPolicyScope.Project, 95d, $"{tenant.Marker}-project", 1), Origin(project.Grade));
        Assert.Equal((AnalysisPolicyScope.Pipeline, 88d, "zz-quality", 0), Origin(pipeline.Grade));

        // Changed again: the runs already graded keep their grade and their settings; the same run keeps them for its next report.
        await SaveAsync(admin, $"projects/{tenant.ProjectId}", 1, (Minimum, 50));
        var again = await GateAsync(admin, project.RunId);
        Assert.Equal((project.Grade.OverallGrade, project.Grade.SettingsHash, 95d), (again.OverallGrade, again.SettingsHash, Origin(again).Value));
        await PublishAsync(factory, admin, tenant, GateYaml(null), project.RunId, "second", 91);
        await using var scope = factory.Services.CreateAsyncScope();
        var second = await scope.ServiceProvider.GetRequiredService<AppDbContext>().AnalysisEvaluations.AsNoTracking()
            .Where(evaluation => evaluation.PipelineRunId == project.RunId).OrderByDescending(evaluation => evaluation.Id).FirstAsync(Ct);
        Assert.Equal(AnalysisGrade.B, second.Grade);
    }

    /// <summary>The findings line of a project follows its settings at once; a project of another organization keeps its
    /// own.</summary>
    [Fact]
    public async Task TheFindingsLine_FollowsTheSettingsOfItsProjectAndOrganization()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "afs");
        var other = await RbacAuditSeed.SeedTenantAsync(factory.Services, "afo");
        // Under 85: one open finding of medium severity each, a B.
        await PublishAsync(factory, admin, tenant, GateYaml(null), coverage: 80);
        await PublishAsync(factory, admin, other, GateYaml(null), coverage: 80);

        await SaveAsync(admin, $"organizations/{tenant.OrganizationId}", 0, ("findings.others_b_up_to", 0));

        Assert.Equal(AnalysisGrade.C, await FindingsAsync(admin, tenant.ProjectId));
        Assert.Equal(AnalysisGrade.B, await FindingsAsync(admin, other.ProjectId));
        await SaveAsync(admin, $"projects/{tenant.ProjectId}", 0, ("findings.others_b_up_to", 1));
        Assert.Equal(AnalysisGrade.B, await FindingsAsync(admin, tenant.ProjectId));
    }

    /// <summary>The page of the settings says which stored rule decides, and whose: never one of another organization.</summary>
    [Fact]
    public async Task TheValueInForce_NamesTheStoredRuleThatDecides()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "ars");
        var other = await RbacAuditSeed.SeedTenantAsync(factory.Services, "aro");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.AnalysisPolicies.Add(new AnalysisPolicy
            {
                OrganizationId = tenant.OrganizationId,
                PolicyKey = "quality.duplication.percentage",
                Name = "House duplication",
                MetricKey = "duplication.percentage",
                Operator = AnalysisPolicyOperator.GreaterThan,
                Threshold = 10,
                Behavior = AnalysisGateBehavior.Warn,
                Enabled = true,
                Version = 2
            });
            await db.SaveChangesAsync(Ct);
        }

        var project = await SaveAsync(admin, $"projects/{tenant.ProjectId}", 0, ("duplication.maximum", 2));
        var untouched = await SaveAsync(admin, $"projects/{other.ProjectId}", 0, ("duplication.maximum", 2));

        foreach (var key in new[] { "duplication.maximum", "duplication.blocking" })
        {
            var rule = Assert.Single(project.Effective.Single(setting => setting.Key == key).DecidedBy!);
            Assert.Equal((QualityDecidingRuleKind.StoredRule, "House duplication", AnalysisPolicyScope.Organization, 2),
                (rule.Kind, rule.Name, rule.Scope, rule.Version));
        }
        Assert.All(untouched.Effective, setting => Assert.Null(setting.DecidedBy));
        Assert.Null(project.Effective.Single(setting => setting.Key == Minimum).DecidedBy);
    }

    /// <summary>The longest grading a pipeline may write: a hundred rules, each deciding instead of the settings of the
    /// coverage. The report is kept whatever the length of its snapshot, with every measure, every rule and the settings.</summary>
    [Theory]
    [InlineData(20)]
    [InlineData(200)]
    public async Task ALongGrading_IsKeptWhole(int keyLength)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, $"alg{keyLength}");
        // Every rule gives an A but one, in the middle: a C.
        var yaml = GradingYaml("reliability", "F", true, Enumerable.Range(0, 100).Select(index =>
            $"key: {Key(index, keyLength)}, domain: reliability, category: coverage, metric: coverage.line.percent, direction: higher-is-better, a: {(index == 50 ? 99 : 70)}, b: {(index == 50 ? 98 : 60)}, c: 50, d: 30, e: 10"));

        var (runId, grade) = await PublishAsync(factory, admin, tenant, yaml);

        Assert.Equal((AnalysisGrade.C, AnalysisGradeCompleteness.Complete), (grade.OverallGrade, grade.Completeness));
        Assert.Equal(100, grade.Domains.Sum(domain => domain.Measures.Count));
        Assert.Equal(100, grade.Settings!.Single(setting => setting.Key == Minimum).DecidedBy!.Count);
        Assert.Equal(100, grade.Settings!.Single(setting => setting.Key == QualitySettingKeys.DuplicationExclude).Value.GetArrayLength());
        await using var scope = factory.Services.CreateAsyncScope();
        var length = await scope.ServiceProvider.GetRequiredService<AppDbContext>().AnalysisEvaluations.AsNoTracking()
            .Where(evaluation => evaluation.PipelineRunId == runId).Select(evaluation => evaluation.GradeSnapshotJson.Length).SingleAsync(Ct);
        Assert.InRange(length, 100_001, int.MaxValue);
    }

    /// <summary>The run adds up what its reports counted: one high finding in each of two reports is two, an F here. The
    /// length of the names and of the settings changes nothing to it.</summary>
    [Theory]
    [InlineData(8, false)]
    [InlineData(200, true)]
    public async Task TheReportsOfARun_AddUp_WhateverTheLengthOfTheirGrade(int keyLength, bool longSettings)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, $"aru{keyLength}");
        // Ninety-nine rules always at C, and the last one at C for one high finding, F for two.
        var yaml = GradingYaml("code-quality", "D", longSettings, Enumerable.Range(0, 100).Select(index =>
            $"key: {Key(index, keyLength)}, domain: code-quality, category: code-quality, direction: lower-is-better, "
            + (index == 99 ? "severity: high, a: 0, b: 0, c: 1, d: 1, e: 1" : "severity: low, a: -2, b: -1, c: 1000, d: 1000, e: 1000")));

        var (runId, first) = await PublishAsync(factory, admin, tenant, yaml, step: "one", sarif: Sarif("one"));
        await PublishAsync(factory, admin, tenant, yaml, runId, "two", sarif: Sarif("two"));

        Assert.Equal(AnalysisGrade.C, first.OverallGrade);
        var run = await ResultAsync(admin, runId);
        Assert.Equal((AnalysisGateStatus.Blocked, AnalysisGrade.F, AnalysisGradeCompleteness.Complete),
            (run.Status, run.Grade!.OverallGrade, run.Grade.Completeness));
    }

    /// <summary>The F of a domain the gate does not require never hide the measure of the one it requires.</summary>
    [Theory]
    [InlineData(8, false)]
    [InlineData(200, true)]
    public async Task TheRequiredDomain_KeepsItsGrade_WhateverTheLengthOfTheOthers(int keyLength, bool longSettings)
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, $"ard{keyLength}");
        var yaml = GradingYaml("code-quality", "E", longSettings, Enumerable.Range(0, 100).Select(index =>
            $"key: {Key(index, keyLength)}, category: code-quality, direction: lower-is-better, severity: low, "
            + (index == 99 ? "domain: code-quality, a: -3, b: -2, c: -1, d: 1000, e: 1000" : "domain: architecture, a: -5, b: -4, c: -3, d: -2, e: -1")));

        var (runId, grade) = await PublishAsync(factory, admin, tenant, yaml, sarif: Sarif("one"));

        Assert.Equal((AnalysisGrade.D, AnalysisGradeCompleteness.Complete), (grade.OverallGrade, grade.Completeness));
        var run = await ResultAsync(admin, runId);
        Assert.Empty(run.ErrorCauses);
        Assert.Equal(AnalysisGateStatus.Warning, run.Status);
    }

    /// <summary>A hundred refused rules that share one long key: the report is published, an F that says why.</summary>
    [Fact]
    public async Task AHundredRefusedRules_AreAnF_NotALostReport()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var tenant = await RbacAuditSeed.SeedTenantAsync(factory.Services, "arr");
        var yaml = GradingYaml("code-quality", "F", true, Enumerable.Range(0, 100).Select(_ =>
            $"key: \"{string.Concat(Enumerable.Repeat("🙂", 100))}\", domain: code-quality, category: code-quality, direction: sideways, severity: low, a: 0, b: 1"));

        var (_, grade) = await PublishAsync(factory, admin, tenant, yaml, sarif: Sarif("one"));

        Assert.Equal(AnalysisGrade.F, grade.OverallGrade);
        Assert.Contains("direction", Assert.Single(grade.Domains.SelectMany(domain => domain.Measures)).Rejection, StringComparison.Ordinal);
    }

    private static string Key(int index, int length) => $"r{index:D3}".PadRight(length, 'k');

    /// <summary>A gate with its own rules and, when asked, settings that are long to write: a hundred excluded patterns.</summary>
    private static string GradingYaml(string requiredDomain, string minimumGrade, bool longSettings, IEnumerable<string> rules)
    {
        var patterns = Enumerable.Range(0, 100).Select(index => $"\"**/{index}{string.Concat(Enumerable.Repeat("🙂", 60))}/**\"");
        return GateYaml(longSettings ? $"quality_settings: {{ duplication: {{ exclude: [{string.Join(", ", patterns)}] }} }}" : null)
            + $"\n        analysis_grading:\n          minimum_grade: {minimumGrade}\n          required_domains: [{requiredDomain}]\n          rules:\n"
            + string.Join('\n', rules.Select(rule => $"            - {{ {rule} }}"));
    }

    private static string Sarif(string finding) => JsonSerializer.Serialize(new
    {
        version = "2.1.0",
        runs = new[]
        {
            new
            {
                tool = new { driver = new { name = "zz", rules = Array.Empty<object>() } },
                results = new[]
                {
                    new
                    {
                        ruleId = "zz-rule",
                        level = "error",
                        message = new { text = finding },
                        partialFingerprints = new Dictionary<string, string> { ["zz/v1"] = finding },
                        locations = new[] { new { physicalLocation = new { artifactLocation = new { uri = $"src/{finding}.cs" } } } }
                    }
                }
            }
        }
    });

    private static (AnalysisPolicyScope Scope, double Value, string? Name, int Version) Origin(AnalysisGradeSummaryDto grade)
    {
        var setting = grade.Settings!.Single(item => item.Key == Minimum);
        return (setting.Scope, setting.Value.GetDouble(), setting.Name, setting.Version);
    }

    private static string GateYaml(string? settings) => $"""
        name: zz-quality
        trigger: manual
        {settings}
        stages:
          - name: Quality
            steps:
              - name: Gate
                type: analysis-gate
                analysis_scope: quality
                analysis_preset: recommended
        """;

    private static async Task<(int RunId, AnalysisGradeSummaryDto Grade)> PublishAsync(
        AetheusWebApplicationFactory factory, HttpClient client, RbacAuditSeed.Tenant tenant, string yaml, int? run = null, string step = "Back", double coverage = 90, string? sarif = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var owner = run is { } id ? await db.PipelineRuns.SingleAsync(item => item.Id == id, Ct) : new PipelineRun
        {
            PipelineId = tenant.PipelineId,
            Status = PipelineStatus.Success,
            StartedAt = DateTime.UtcNow,
            CompletedAt = DateTime.UtcNow,
            BranchName = "main",
            CommitHash = new string('a', 40),
            YamlSnapshot = yaml
        };
        if (run is null) db.PipelineRuns.Add(owner);
        var artifact = new PipelineArtifact { PipelineId = tenant.PipelineId, PipelineRun = owner, Name = $"analysis-{step}", FilePath = "coverage-metrics.json" };
        db.PipelineArtifacts.Add(artifact);
        await db.SaveChangesAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<IAnalysisService>().PublishReportAsync(owner.Id, new PublishAnalysisReportRequest
        {
            ScannerKey = sarif is null ? "coverlet" : $"zz-{step}",
            ScannerName = "Coverlet",
            ScannerVersion = "1",
            Category = sarif is null ? AnalysisCategory.Coverage : AnalysisCategory.CodeQuality,
            Status = AnalysisReportStatus.Passed,
            Format = sarif is null ? AnalysisReportFormat.MetricsJson : AnalysisReportFormat.Sarif,
            StartedAt = DateTime.UtcNow.AddMinutes(-1),
            CompletedAt = DateTime.UtcNow,
            ReportPath = "coverage-metrics.json",
            StepName = step,
            PipelineArtifactId = artifact.Id,
            ReportContent = sarif ?? JsonSerializer.Serialize(new
            {
                metrics = new[]
                {
                    new { key = "coverage.line.percent", value = coverage, unit = "percent", scope = "project", language = "csharp", toolName = "Coverlet", direction = "HigherIsBetter" }
                }
            })
        }, Ct);
        return (owner.Id, await GateAsync(client, owner.Id));
    }

    private static async Task<AnalysisGradeSummaryDto> GateAsync(HttpClient client, int runId) => (await ResultAsync(client, runId)).Grade!;

    private static async Task<AnalysisRunGateDto> ResultAsync(HttpClient client, int runId) =>
        (await client.GetFromJsonAsync<AnalysisRunGateDto>($"/api/analysis/runs/{runId}/result", IntegrationJsonOptions.Default, Ct))!;

    private static async Task<AnalysisGrade> FindingsAsync(HttpClient client, int projectId) =>
        (await client.GetFromJsonAsync<AnalysisProjectSummaryDto>($"/api/analysis/projects/{projectId}/summary", IntegrationJsonOptions.Default, Ct))!.Grade!.Findings!.Grade;

    private static async Task<QualitySettingsDto> SaveAsync(HttpClient client, string level, int version, params (string Key, object Value)[] values)
    {
        using var response = await client.PutAsJsonAsync($"/api/analysis/quality-settings/{level}", new SaveQualitySettingsRequest
        {
            Version = version,
            Settings = values.ToDictionary(value => value.Key, value => JsonSerializer.SerializeToElement(value.Value))
        }, IntegrationJsonOptions.Default, Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<QualitySettingsDto>(IntegrationJsonOptions.Default, Ct))!;
    }
}
