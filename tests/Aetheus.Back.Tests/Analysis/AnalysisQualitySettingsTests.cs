// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Components.Analysis.Quality;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Aetheus.Back.Tests.Pipelines;
using Aetheus.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Analysis;

/// <summary>PLAN-004, lot 2, through the ingestion and the YAML a run keeps: the grade, the findings and the delivery gate
/// read the settings in force, the run keeps them with their origin, and a stored rule wins over them.</summary>
public sealed class AnalysisQualitySettingsTests : IDisposable
{
    private const string Coverage = "coverage.line.percent";
    private const string Duplication = "duplication.percentage";
    private const string Complexity = "complexity.cyclomatic.maximum";
    private const string Minimum = QualitySettingKeys.LineCoverageMinimum;

    private readonly AppDbContext _db;
    private readonly KeptLog _log = new();
    private readonly AnalysisService _service;
    private int _runs;

    public AnalysisQualitySettingsTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 28, 1, 0, 0, TimeSpan.Zero));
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
            RunQualitySettingsKit.ReaderOf(_db, _log),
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

    /// <summary>No setting stored: the fixed values of the rules in force on 2026-12-27, for the current template and for a
    /// gate that writes the former limits. A low coverage never gives an F and never stops the delivery.</summary>
    [Theory]
    [InlineData(Coverage, 85, AnalysisGrade.A)]
    [InlineData(Coverage, 84.99, AnalysisGrade.B)]
    [InlineData(Coverage, 65, AnalysisGrade.B)]
    [InlineData(Coverage, 64.99, AnalysisGrade.C)]
    [InlineData(Coverage, 55, AnalysisGrade.C)]
    [InlineData(Coverage, 40, AnalysisGrade.D)]
    [InlineData(Coverage, 39.99, AnalysisGrade.E)]
    [InlineData(Coverage, 0, AnalysisGrade.E)]
    [InlineData(Duplication, 3, AnalysisGrade.A)]
    [InlineData(Duplication, 3.01, AnalysisGrade.B)]
    [InlineData(Duplication, 5.01, AnalysisGrade.C)]
    [InlineData(Duplication, 8.01, AnalysisGrade.D)]
    [InlineData(Duplication, 12.01, AnalysisGrade.E)]
    [InlineData(Duplication, 20.01, AnalysisGrade.F)]
    [InlineData(Complexity, 15, AnalysisGrade.A)]
    [InlineData(Complexity, 16, AnalysisGrade.B)]
    [InlineData(Complexity, 21, AnalysisGrade.C)]
    [InlineData(Complexity, 26, AnalysisGrade.D)]
    [InlineData(Complexity, 36, AnalysisGrade.E)]
    [InlineData(Complexity, 51, AnalysisGrade.F)]
    [InlineData("architecture.cycles", 0, AnalysisGrade.A)]
    [InlineData("architecture.cycles", 1, AnalysisGrade.B)]
    [InlineData("architecture.cycles", 9, AnalysisGrade.F)]
    public async Task WithoutAnySetting_TheGradeAndTheFindingAreThoseOfAetheus(string metric, double value, AnalysisGrade expected)
    {
        var evaluation = await PublishAsync(metric, value, await TemplateAsync());

        var crossed = expected != AnalysisGrade.A && metric != "architecture.cycles";
        Assert.Equal((expected, crossed ? 1 : 0, 0), (evaluation.Grade, evaluation.WarningCount, evaluation.BlockerCount));
        // The C# complexity step names each method over the maximum itself: its measure opens no finding.
        Assert.Equal(crossed && metric != Complexity ? 1 : 0, await _db.AnalysisFindings.CountAsync(Ct));
        var kept = Kept(evaluation);
        Assert.Equal(QualitySettingsCatalog.Definitions.Count, kept.Count);
        Assert.All(kept, setting => Assert.Equal(AnalysisPolicyScope.System, setting.Scope));
    }

    /// <summary>The control of the plan: 90 % is an A at 85, a B with 95 on the project, an A again with 88 in the pipeline,
    /// and the run says where the value comes from.</summary>
    [Fact]
    public async Task TheSameCoverage_FollowsTheProjectThenThePipeline_AndTheRunSaysTheOrigin()
    {
        var own = await PublishAsync(Coverage, 90, await TemplateAsync());
        await StoreAsync(AnalysisPolicyScope.Organization, (Minimum, 70));
        await StoreAsync(AnalysisPolicyScope.Project, (Minimum, 95));
        var project = await PublishAsync(Coverage, 90, await TemplateAsync());
        var finding = await _db.AnalysisFindings.AsNoTracking().SingleAsync(Ct);
        var pipeline = await PublishAsync(Coverage, 90, await TemplateAsync(settings: "{ coverage: { line: { minimum: 88 } } }"));

        Assert.Equal([AnalysisGrade.A, AnalysisGrade.B, AnalysisGrade.A], [own.Grade, project.Grade, pipeline.Grade]);
        Assert.Contains("the threshold is 95", finding.Message, StringComparison.Ordinal);
        Assert.Equal((AnalysisFindingStatus.Open, AnalysisFindingStatus.Fixed),
            (finding.Status, (await _db.AnalysisFindings.AsNoTracking().SingleAsync(Ct)).Status));
        Assert.Equal((AnalysisPolicyScope.System, 85d, null, 0), Origin(own, Minimum));
        Assert.Equal((AnalysisPolicyScope.Project, 95d, "Demo", 1), Origin(project, Minimum));
        Assert.Equal((AnalysisPolicyScope.Pipeline, 88d, "demo-quality", 0), Origin(pipeline, Minimum));
        // The stored grade is the one of its day.
        var stored = await _db.AnalysisEvaluations.AsNoTracking().SingleAsync(item => item.Id == own.Id, Ct);
        Assert.Equal((own.Grade, own.GradeSnapshotJson), (stored.Grade, stored.GradeSnapshotJson));
        Assert.Null(Kept(pipeline).Single(setting => setting.Key == Minimum).DecidedBy);
    }

    /// <summary>The first graded report freezes the settings of its run: a change made meanwhile waits for the next one.</summary>
    [Fact]
    public async Task ASettingChangedDuringARun_WaitsForTheNextRun()
    {
        var yaml = await TemplateAsync();
        var first = await PublishAsync(Coverage, 90, yaml);
        await StoreAsync(AnalysisPolicyScope.Project, (Minimum, 95));

        var same = await PublishAsync(Coverage, 90, yaml, run: _runs, step: "second");
        var next = await PublishAsync(Coverage, 90, yaml);

        Assert.Equal([AnalysisGrade.A, AnalysisGrade.A, AnalysisGrade.B], [first.Grade, same.Grade, next.Grade]);
        var merged = AnalysisGradeEngine.Aggregate([first.GradeSnapshotJson, same.GradeSnapshotJson])!;
        Assert.Equal((AnalysisGrade.A, 85d), (merged.OverallGrade, merged.Settings!.Single(setting => setting.Key == Minimum).Value.GetDouble()));
        Assert.Equal(AnalysisGradeEngine.Aggregate([first.GradeSnapshotJson])!.SettingsHash, merged.SettingsHash);
        Assert.NotEqual(AnalysisGradeEngine.Aggregate([next.GradeSnapshotJson])!.SettingsHash, merged.SettingsHash);
    }

    /// <summary>Limits a former template shipped, in the YAML of a project pinned to it: they stay while no level changes the
    /// measure, then follow the settings. Limits no template ever shipped are the pipeline's own, and the run says it.</summary>
    [Theory]
    [InlineData(75, null, 80, AnalysisGrade.A, true)]
    [InlineData(75, 90, 80, AnalysisGrade.B, false)]
    [InlineData(70, 90, 80, AnalysisGrade.A, true)]
    public async Task TheLimitsOfAGate_FollowTheSettings_OnlyWhenTheyAreACopyOfAFormerDefault(
        double a, int? minimum, double coverage, AnalysisGrade expected, bool decidedByTheRule)
    {
        if (minimum is { } value) await StoreAsync(AnalysisPolicyScope.Global, (Minimum, value));

        var evaluation = await PublishAsync(Coverage, coverage, GateYaml($$"""
                    analysis_grading:
                      minimum_grade: F
                      required_domains: [reliability]
                      rules:
                        - { key: grade.coverage.line, domain: reliability, category: coverage, metric: coverage.line.percent, direction: higher-is-better, a: {{a}}, b: 65, c: 55, d: 40, e: 20 }
            """));

        Assert.Equal(expected, evaluation.Grade);
        var deciding = Kept(evaluation).Single(setting => setting.Key == Minimum).DecidedBy;
        if (!decidedByTheRule)
        {
            Assert.Null(deciding);
            return;
        }
        var rule = Assert.Single(deciding!);
        Assert.Equal((QualityDecidingRuleKind.GradingRule, "grade.coverage.line", AnalysisPolicyScope.Pipeline), (rule.Kind, rule.Key, rule.Scope));
    }

    /// <summary>A minimum of coverage under the B of the template: its rule was refused, an F whatever the coverage. The other
    /// limits follow the minimum now, and the grade is the real one.</summary>
    [Theory]
    [InlineData(60, 60, AnalysisGrade.A)]
    [InlineData(60, 58, AnalysisGrade.C)]
    [InlineData(30, 30, AnalysisGrade.A)]
    [InlineData(30, 29, AnalysisGrade.E)]
    public async Task ALowMinimumOfCoverage_GivesTheRealGrade(int minimum, double coverage, AnalysisGrade expected)
    {
        var yaml = await TemplateAsync();
        var chosen = yaml.Replace("analysis_minimum_coverage: 85", $"analysis_minimum_coverage: {minimum}", StringComparison.Ordinal);
        Assert.NotEqual(yaml, chosen);

        var evaluation = await PublishAsync(Coverage, coverage, chosen);

        Assert.Equal(expected, evaluation.Grade);
        Assert.DoesNotContain("\"rejection\":\"", evaluation.GradeSnapshotJson, StringComparison.Ordinal);
        // Nothing observed: the rule is no longer an F of its own, and the gate says that nothing was graded.
        await PublishNotApplicableAsync(chosen, AnalysisCategory.Coverage, null, "nothing");
        var gate = await _service.GetRunGateAsync(_runs, AnalysisGateScopes.Quality, Ct);
        Assert.Equal(AnalysisGateStatus.Error, gate.Status);
        Assert.Contains(gate.ErrorCauses, cause => cause.Kind == AnalysisGateErrorCauseKind.GradeNotComputed);
    }

    /// <summary>A stored rule keeps the finding and the stop, whatever level writes the setting; the A follows the setting.
    /// The run says which rule decided, and an exception that names the rule keeps applying to it.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public async Task AStoredRule_WinsOverTheSetting_AndItsExceptionStillNamesIt(int? projectOfTheRule)
    {
        var rule = new AnalysisPolicy
        {
            PolicyKey = "quality.coverage.line",
            Name = "House coverage",
            OrganizationId = 1,
            ProjectId = projectOfTheRule,
            MetricKey = Coverage,
            Operator = AnalysisPolicyOperator.LessThan,
            Threshold = 92,
            Behavior = AnalysisGateBehavior.Block,
            Enabled = true,
            Version = 3
        };
        _db.AnalysisPolicies.Add(rule);
        await StoreAsync(AnalysisPolicyScope.Project, (Minimum, 60), ("coverage.line.blocking", false));
        var yaml = await TemplateAsync();

        var blocked = await PublishAsync(Coverage, 90, yaml);

        Assert.Equal((AnalysisGrade.A, AnalysisGateStatus.Blocked, 1), (blocked.Grade, blocked.Status, blocked.BlockerCount));
        var deciding = Assert.Single(Kept(blocked).Single(setting => setting.Key == Minimum).DecidedBy!);
        Assert.Equal((QualityDecidingRuleKind.StoredRule, "House coverage", 3, true), (deciding.Kind, deciding.Name, deciding.Version, deciding.Enabled));
        Assert.Equal(projectOfTheRule is null ? AnalysisPolicyScope.Organization : AnalysisPolicyScope.Project, deciding.Scope);
        Assert.Equal(deciding, Assert.Single(Kept(blocked).Single(setting => setting.Key == QualitySettingKeys.LineCoverageBlocking).DecidedBy!));

        _db.AnalysisPolicyExceptions.Add(new AnalysisPolicyException
        {
            OrganizationId = 1,
            ProjectId = 1,
            AnalysisPolicyId = rule.Id,
            Category = AnalysisCategory.Coverage,
            Reason = "zz",
            CreatedByUsername = "zz",
            ExpiresAt = new DateTime(2027, 6, 1, 0, 0, 0, DateTimeKind.Utc)
        });
        await _db.SaveChangesAsync(Ct);
        var excepted = await PublishAsync(Coverage, 90, yaml);
        Assert.Equal((AnalysisGateStatus.Passed, 0), (excepted.Status, excepted.BlockerCount));

        // The listing keeps the stored rule under its own identifier.
        Assert.Equal((rule.Id, 92d), (await _service.GetPoliciesAsync(1, Ct)).Where(item => item.PolicyKey == "quality.coverage.line")
            .Select(item => (item.Id, item.Threshold!.Value)).Single());
    }

    [Theory]
    [InlineData(Coverage, 80, "coverage.line.blocking")]
    [InlineData(Duplication, 4, "duplication.blocking")]
    [InlineData(Complexity, 16, "complexity.blocking")]
    public async Task ABlockingSetting_StopsTheDelivery_AndTheGradeStaysTheSame(string metric, double value, string key)
    {
        await StoreAsync(AnalysisPolicyScope.Project, (key, true));

        var evaluation = await PublishAsync(metric, value, await TemplateAsync());

        Assert.Equal((AnalysisGrade.B, AnalysisGateStatus.Blocked, 1), (evaluation.Grade, evaluation.Status, evaluation.BlockerCount));
        var listed = (await _service.GetPoliciesAsync(1, Ct)).Single(policy => policy.MetricKey == metric);
        Assert.Equal((AnalysisGateBehavior.Block, AnalysisPolicyScope.System), (listed.Behavior, listed.Scope));
    }

    [Theory]
    [InlineData(null, AnalysisGrade.F)]
    [InlineData("C", AnalysisGrade.C)]
    public async Task TheMinimumGradeOfTheDelivery_IsTheSetting(string? minimum, AnalysisGrade expected)
    {
        if (minimum is not null) await StoreAsync(AnalysisPolicyScope.Global, (QualitySettingKeys.MinimumDeliveryGrade, minimum));

        var evaluation = await PublishAsync(Coverage, 50, GateYaml(string.Empty));

        var grade = AnalysisGradeEngine.Aggregate([evaluation.GradeSnapshotJson])!;
        Assert.Equal((AnalysisGrade.D, expected), (grade.OverallGrade, grade.MinimumGrade));
        var gate = await _service.GetRunGateAsync(_runs, AnalysisGateScopes.Quality, Ct);
        Assert.Equal(expected == AnalysisGrade.C ? AnalysisGateStatus.Blocked : AnalysisGateStatus.Warning, gate.Status);
    }

    /// <summary>The findings by severity: the high ones move from the limits of the template to the setting once written.</summary>
    [Theory]
    [InlineData(null, 1, 0, AnalysisGrade.B)]
    [InlineData("E", 1, 0, AnalysisGrade.E)]
    [InlineData("A", 4, 0, AnalysisGrade.A)]
    public async Task AHighFinding_CostsTheGradeOfTheSetting(string? high, int highs, int mediums, AnalysisGrade expected)
    {
        if (high is not null) await StoreAsync(AnalysisPolicyScope.Project, (QualitySettingKeys.HighFinding, high));

        var evaluation = await PublishSarifAsync(await TemplateAsync(), Sarif("rule", highs, mediums));

        Assert.Equal(expected, evaluation.Grade);
    }

    /// <summary>A gate that writes no analysis_grading is graded with the settings of its scope.</summary>
    [Fact]
    public async Task AGateWithoutGrading_TakesItsRulesFromTheSettings()
    {
        await StoreAsync(AnalysisPolicyScope.Organization, (Minimum, 92));

        var evaluation = await PublishAsync(Coverage, 91, GateYaml(string.Empty));

        Assert.Equal(AnalysisGrade.B, evaluation.Grade);
        var grade = AnalysisGradeEngine.Aggregate([evaluation.GradeSnapshotJson])!;
        Assert.Contains(grade.Domains.SelectMany(domain => domain.Measures), measure => measure is { Key: "grade.coverage.line", AThreshold: 92 });
        Assert.DoesNotContain(grade.Domains.SelectMany(domain => domain.Measures), measure => measure.Rejection is not null);
    }

    /// <summary>Nothing to analyse, and a gate that never asked for a grade: it gives none and stays passed, whatever the
    /// category and the form of the pipeline. A gate that writes its grading keeps saying that nothing was graded.</summary>
    [Theory]
    [InlineData(AnalysisCategory.Coverage)]
    [InlineData(AnalysisCategory.Duplication)]
    [InlineData(AnalysisCategory.CodeQuality)]
    [InlineData(AnalysisCategory.Architecture)]
    [InlineData(AnalysisCategory.BuildWarnings)]
    [InlineData(AnalysisCategory.Sast)]
    [InlineData(AnalysisCategory.Secrets)]
    [InlineData(AnalysisCategory.Dependencies)]
    public async Task AGateWithoutGrading_ThatObservedNothing_GivesNoGrade(AnalysisCategory category)
    {
        var scope = AnalysisGateScopes.ForCategory(category);
        await StoreAsync(AnalysisPolicyScope.Global, (Minimum, 90));
        string[] forms =
        [
            GateYaml(string.Empty, scope),
            GateYaml(string.Empty, scope).Replace("analysis_preset: recommended", "analysis_preset: strict", StringComparison.Ordinal),
            GateYaml(string.Empty, scope).Replace("        analysis_preset: recommended\n", string.Empty, StringComparison.Ordinal),
            $"name: demo-quality\nstages:\n  - name: Quality\n    jobs:\n      - name: Gate\n        steps:\n          - {{ name: Gate, type: analysis-gate, analysis_scope: {scope} }}\n"
        ];
        foreach (var yaml in forms)
        {
            var first = await PublishNotApplicableAsync(yaml, category, null, "first");
            await PublishNotApplicableAsync(yaml, category, _runs, "second");

            var gate = await _service.GetRunGateAsync(_runs, scope, Ct);
            Assert.Equal((AnalysisGateStatus.Passed, null, 0), (gate.Status, gate.Grade, gate.ErrorCauses.Count));
            Assert.Equal((null, "{}"), (first.Grade, first.GradeSnapshotJson));
        }

        await PublishNotApplicableAsync(GateYaml($$"""
                    analysis_grading:
                      minimum_grade: F
                      required_domains: [{{(scope == AnalysisGateScopes.Quality ? "code-quality" : "security")}}]
                      rules:
                        - { key: grade.own, domain: {{(scope == AnalysisGateScopes.Quality ? "code-quality" : "security")}}, severity: high, direction: lower-is-better, a: 0, b: 2 }
            """, scope), category, null, "own");
        var written = await _service.GetRunGateAsync(_runs, scope, Ct);
        Assert.Equal((AnalysisGateStatus.Error, AnalysisGateErrorCauseKind.GradeNotComputed), (written.Status, Assert.Single(written.ErrorCauses).Kind));
    }

    /// <summary>One report observed something: the run has its grade, and the reports with nothing to say take nothing from
    /// it.</summary>
    [Fact]
    public async Task AGateWithoutGrading_IsGradedByTheReportsThatObserved()
    {
        var yaml = GateYaml(string.Empty);
        await PublishNotApplicableAsync(yaml, AnalysisCategory.Duplication, null, "nothing");
        await StoreAsync(AnalysisPolicyScope.Project, (Minimum, 95));
        await PublishAsync(Coverage, 90, yaml, run: _runs);

        var gate = await _service.GetRunGateAsync(_runs, AnalysisGateScopes.Quality, Ct);

        Assert.Equal((AnalysisGateStatus.Warning, AnalysisGrade.B), (gate.Status, gate.Grade!.OverallGrade));
        Assert.Equal(95, gate.Grade.Settings!.Single(setting => setting.Key == Minimum).Value.GetDouble());
    }

    /// <summary>A rule on a score of findings, or on a family of measures, decides the grade of what it counts: the run says
    /// it on each setting it takes the place of, and on no other.</summary>
    [Theory]
    [InlineData("finding_score: count", null, "findings.critical,findings.high,findings.others_b_up_to")]
    [InlineData("finding_score: weighted", "code-quality", "findings.critical,findings.high,findings.others_b_up_to")]
    [InlineData("finding_score: count", "build-warnings", "build_warnings.maximum,build_warnings.grades.b,build_warnings.grades.c")]
    [InlineData("metric: \"architecture.*\"", "architecture", "architecture.cycles.maximum,architecture.cycles.grades.b,architecture.cycles.grades.c,architecture.cycles.grades.d,architecture.cycles.grades.e")]
    [InlineData("severity: medium, new_findings_only: true", null, "findings.others_b_up_to", 5)]
    [InlineData("metric: complexity.cyclomatic.average", "code-quality", "")]
    public async Task ARuleOfItsOwn_IsNamedOnEverySettingItReplaces(string target, string? category, string expected, int b = 1000000)
    {
        var evaluation = await PublishSarifAsync(GateYaml($$"""
                    analysis_grading:
                      minimum_grade: F
                      required_domains: [code-quality]
                      rules:
                        - { key: grade.own, domain: code-quality, {{(category is null ? string.Empty : $"category: {category}, ")}}{{target}}, direction: lower-is-better, a: 0, b: {{b}}, c: 1000000, d: 1000000, e: 1000000 }
            """), Sarif("rule", 0, 1));

        var decided = Kept(evaluation).Where(setting => setting.DecidedBy is not null).ToList();
        Assert.Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal), decided.Select(setting => setting.Key).Order(StringComparer.Ordinal));
        Assert.All(decided, setting => Assert.Equal((QualityDecidingRuleKind.GradingRule, "grade.own"),
            (Assert.Single(setting.DecidedBy!).Kind, setting.DecidedBy![0].Key)));
    }

    /// <summary>A block that cannot be used applies nothing, and the grade says it.</summary>
    [Fact]
    public async Task ARefusedBlock_IsAnFThatSaysWhy_AndAppliesNothing()
    {
        var evaluation = await PublishAsync(Coverage, 90, await TemplateAsync(settings: "{ coverage: { line: { minimum: 850 }, ligne: 1 } }"));

        Assert.Equal(AnalysisGrade.F, evaluation.Grade);
        var measure = AnalysisGradeEngine.Aggregate([evaluation.GradeSnapshotJson])!.Domains
            .SelectMany(domain => domain.Measures).Single(item => item.Key == "quality_settings");
        Assert.Contains("coverage.line.minimum", measure.Rejection, StringComparison.Ordinal);
        Assert.Contains("coverage.ligne", measure.Rejection, StringComparison.Ordinal);
        Assert.Equal((AnalysisPolicyScope.System, 85d, null, 0), Origin(evaluation, Minimum));
    }

    /// <summary>The strict preset is a choice of the pipeline: it stops the delivery, at the threshold in force.</summary>
    [Fact]
    public async Task TheStrictPreset_Blocks_AtTheThresholdInForce()
    {
        await StoreAsync(AnalysisPolicyScope.Project, ("duplication.maximum", 6));
        var yaml = (await TemplateAsync()).Replace("analysis_preset: recommended", "analysis_preset: strict", StringComparison.Ordinal);

        var under = await PublishAsync(Duplication, 6, yaml);
        var over = await PublishAsync(Duplication, 7, yaml);

        Assert.Equal((AnalysisGrade.A, AnalysisGateStatus.Passed), (under.Grade, under.Status));
        Assert.Equal((AnalysisGrade.C, AnalysisGateStatus.Blocked), (over.Grade, over.Status));
        var blocking = Kept(over).Single(setting => setting.Key == QualitySettingKeys.DuplicationBlocking);
        Assert.Equal((AnalysisPolicyScope.Pipeline, true, null), (blocking.Scope, blocking.Value.GetBoolean(), blocking.DecidedBy));
    }

    /// <summary>What the pipeline writes setting by setting wins over the former fields of its gate, strict included: only the
    /// measure it names stops blocking.</summary>
    [Fact]
    public async Task AWrittenBlockingSetting_WinsOverTheStrictPreset()
    {
        var yaml = (await TemplateAsync(settings: "{ duplication: { blocking: false } }"))
            .Replace("analysis_preset: recommended", "analysis_preset: strict", StringComparison.Ordinal);

        var duplication = await PublishAsync(Duplication, 7, yaml);
        var complexity = await PublishAsync(Complexity, 16, yaml);

        Assert.Equal((AnalysisGateStatus.Warning, AnalysisGateStatus.Blocked), (duplication.Status, complexity.Status));
        var blocking = Kept(duplication).Single(setting => setting.Key == QualitySettingKeys.DuplicationBlocking);
        Assert.Equal((AnalysisPolicyScope.Pipeline, false, null), (blocking.Scope, blocking.Value.GetBoolean(), blocking.DecidedBy));
    }

    /// <summary>A stored key this version cannot read is told by an analysis, once for its run, never by a page.</summary>
    [Fact]
    public async Task AnUnreadKey_IsToldOnceByTheRun()
    {
        _db.QualitySettings.Add(new QualitySettings { ProjectId = 1, Version = 1, DocumentJson = """{"later.setting":1}""" });
        await _db.SaveChangesAsync(Ct);
        await _service.GetPoliciesAsync(1, Ct);
        await _service.GetProjectSummaryAsync(1, Ct);
        Assert.Empty(_log.Messages);

        var yaml = await TemplateAsync();
        await PublishAsync(Coverage, 90, yaml);
        await PublishAsync(Coverage, 90, yaml, run: _runs, step: "second");

        Assert.Contains("later.setting", Assert.Single(_log.Messages), StringComparison.Ordinal);
    }

    /// <summary>The agent names the methods over 15: a higher maximum leaves out those within it, and the others say it.</summary>
    [Fact]
    public async Task AHigherMaximumOfComplexity_LeavesOutTheMethodsWithinIt()
    {
        await StoreAsync(AnalysisPolicyScope.Project, ("complexity.maximum", 20));
        var yaml = await TemplateAsync();
        var sarif = Sarif(MethodComplexityFindings.RuleId, 0, 0,
            "A.B(int) has a cyclomatic complexity of 20, above the threshold of 15.",
            "A.C(int) has a cyclomatic complexity of 21, above the threshold of 15.");

        await PublishSarifAsync(yaml, sarif);
        await PublishAsync(Complexity, 21, yaml);

        var finding = await _db.AnalysisFindings.AsNoTracking().SingleAsync(Ct);
        Assert.Equal("A.C(int) has a cyclomatic complexity of 21, above the threshold of 20.", finding.Message);
    }

    /// <summary>The findings line of the project follows the settings at once, for the project alone.</summary>
    [Fact]
    public async Task TheFindingsLineOfTheProject_FollowsItsSettings()
    {
        await PublishSarifAsync(await TemplateAsync(), Sarif("rule", 0, 3));
        var before = (await _service.GetProjectSummaryAsync(1, Ct)).Grade!;
        await StoreAsync(AnalysisPolicyScope.Project, (QualitySettingKeys.OtherFindingsUpToB, 2));
        var after = (await _service.GetProjectSummaryAsync(1, Ct)).Grade!;

        Assert.Equal((AnalysisGrade.B, AnalysisGrade.C), (before.Findings!.Grade, after.Findings!.Grade));
    }

    private static IReadOnlyList<EffectiveQualitySetting> Kept(AnalysisEvaluation evaluation) =>
        AnalysisGradeEngine.SettingsOf(evaluation.GradeSnapshotJson)!;

    private static (AnalysisPolicyScope Scope, double Value, string? Name, int Version) Origin(AnalysisEvaluation evaluation, string key)
    {
        var setting = Kept(evaluation).Single(item => item.Key == key);
        return (setting.Scope, setting.Value.GetDouble(), setting.Name, setting.Version);
    }

    private async Task StoreAsync(AnalysisPolicyScope scope, params (string Key, object Value)[] values)
    {
        _db.QualitySettings.Add(new QualitySettings
        {
            OrganizationId = scope == AnalysisPolicyScope.Organization ? 1 : null,
            ProjectId = scope == AnalysisPolicyScope.Project ? 1 : null,
            Version = 1,
            DocumentJson = JsonSerializer.Serialize(values.ToDictionary(value => value.Key, value => value.Value))
        });
        await _db.SaveChangesAsync(Ct);
    }

    /// <summary>The YAML a run of the current template keeps.</summary>
    private static async Task<string> TemplateAsync(string? settings = null) => (await ShippedTemplateResolution.ResolveWithSnapshotAsync(
        "application-quality", "generic/application-quality.yaml",
        $"name: demo-quality\nextends: application-quality@1\n{(settings is null ? string.Empty : $"quality_settings: {settings}\n")}stages: []\n", [])).Yaml;

    private static string GateYaml(string grading, string scope = AnalysisGateScopes.Quality) => $"""
        name: demo-quality
        stages:
          - name: Quality
            steps:
              - name: Gate
                type: analysis-gate
                analysis_scope: {scope}
                analysis_preset: recommended
        {grading}
        """;

    private Task<AnalysisEvaluation> PublishAsync(string metric, double value, string yaml, int? run = null, string step = "measure")
    {
        var (category, scanner) = metric.Split('.')[0] switch
        {
            "coverage" => (AnalysisCategory.Coverage, "coverage-coverlet"),
            "duplication" => (AnalysisCategory.Duplication, "jscpd-metrics"),
            "architecture" => (AnalysisCategory.Architecture, "architecture-metrics"),
            _ => (AnalysisCategory.CodeQuality, "roslyn-metrics")
        };
        return PublishAsync(yaml, scanner, category, AnalysisReportFormat.MetricsJson, JsonSerializer.Serialize(new
        {
            metrics = new[]
            {
                new
                {
                    key = metric, value, unit = "percent", scope = "project", language = "csharp", toolName = scanner,
                    direction = category == AnalysisCategory.Coverage ? "HigherIsBetter" : "LowerIsBetter"
                }
            }
        }), run, step);
    }

    private Task<AnalysisEvaluation> PublishNotApplicableAsync(string yaml, AnalysisCategory category, int? run, string step) =>
        PublishAsync(yaml, $"zz-{step}", category, AnalysisReportFormat.Sarif, Sarif("rule", 0, 0), run, step, AnalysisReportStatus.NotApplicable);

    private Task<AnalysisEvaluation> PublishSarifAsync(string yaml, string sarif) =>
        PublishAsync(yaml, "roslyn-complexity", AnalysisCategory.CodeQuality, AnalysisReportFormat.Sarif, sarif, null, "methods");

    private async Task<AnalysisEvaluation> PublishAsync(
        string yaml, string scanner, AnalysisCategory category, AnalysisReportFormat format, string content, int? run, string step,
        AnalysisReportStatus status = AnalysisReportStatus.Passed)
    {
        var runId = run ?? ++_runs;
        if (run is null)
            _db.PipelineRuns.Add(new PipelineRun { Id = runId, PipelineId = 1, Status = PipelineStatus.Success, BranchName = "main", CommitHash = new string('a', 40), YamlSnapshot = yaml });
        var artifact = new PipelineArtifact { PipelineId = 1, PipelineRunId = runId, Name = $"analysis-{runId}-{step}", FilePath = $"analysis-{runId}-{step}.zip" };
        _db.PipelineArtifacts.Add(artifact);
        await _db.SaveChangesAsync(Ct);
        var report = await _service.PublishReportAsync(runId, new PublishAnalysisReportRequest
        {
            ScannerKey = scanner,
            ScannerName = scanner,
            ScannerVersion = "project-lock",
            Category = category,
            Status = status,
            Format = format,
            ReportContent = content,
            ReportPath = ".pipeline-quality/measure.json",
            StageName = "Measure quality",
            StepName = step,
            PipelineArtifactId = artifact.Id,
            StartedAt = new DateTime(2026, 12, 28, 0, 0, 0, DateTimeKind.Utc),
            CompletedAt = new DateTime(2026, 12, 28, 0, 1, 0, DateTimeKind.Utc)
        }, Ct);
        return await _db.AnalysisEvaluations.AsNoTracking().SingleAsync(item => item.AnalysisReportId == report.Id, Ct);
    }

    private static string Sarif(string rule, int highs, int mediums, params string[] warnings) => JsonSerializer.Serialize(new
    {
        version = "2.1.0",
        runs = new[]
        {
            new
            {
                tool = new { driver = new { name = "zz", rules = Array.Empty<object>() } },
                results = Enumerable.Range(0, highs).Select(index => Result(rule, "error", $"high {index}"))
                    .Concat(Enumerable.Range(0, mediums).Select(index => Result(rule, "warning", $"medium {index}")))
                    .Concat(warnings.Select(message => Result(rule, "warning", message)))
            }
        }
    });

    private static object Result(string rule, string level, string message) => new
    {
        ruleId = rule,
        level,
        message = new { text = message },
        partialFingerprints = new Dictionary<string, string> { ["zz/v1"] = message },
        locations = new[] { new { physicalLocation = new { artifactLocation = new { uri = "src/A.cs" } } } }
    };

    private sealed class KeptLog : ILogger<QualitySettingsService>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
