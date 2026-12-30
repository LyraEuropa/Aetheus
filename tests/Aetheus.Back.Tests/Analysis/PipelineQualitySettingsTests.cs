// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Components.Analysis.Quality;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;
using Aetheus.Back.Tests.Pipelines;

namespace Aetheus.Back.Tests.Analysis;

/// <summary>PLAN-004, lot 2: the <c>quality_settings</c> block of a pipeline, its merge with the template it extends, and the
/// list of the grading rules the templates shipped.</summary>
public sealed class PipelineQualitySettingsTests
{
    [Fact]
    public void ANestedBlock_AndTheSamePaths_GiveTheSameLevel()
    {
        var nested = Read("""
            coverage:
              line: { minimum: 88.5, blocking: true }
            duplication: { exclude: ["**/Generated/**"] }
            findings: { high: E }
            """);
        var flat = Read("""
            coverage.line.minimum: 88.5
            coverage.line.blocking: true
            duplication.exclude: ["**/Generated/**"]
            findings.high: E
            """);

        Assert.Empty(nested.Errors);
        Assert.Equal((AnalysisPolicyScope.Pipeline, "zz", 0), (nested.Level!.Scope, nested.Level.Name, nested.Level.Version));
        Assert.Equal("""{"coverage.line.minimum":88.5,"coverage.line.blocking":true,"duplication.exclude":["**/Generated/**"],"findings.high":"E"}""",
            nested.Level.Document.ToJson());
        Assert.Equal(nested.Level.Document.ToJson(), flat.Level!.Document.ToJson());
    }

    [Theory]
    [InlineData("coverage: { line: { minimum: high } }", "coverage.line.minimum")]
    [InlineData("coverage: { ligne: 1 }", "coverage.ligne")]
    [InlineData("coverage: 90", "coverage")]
    [InlineData("rules: { a: 1 }", "rules.a")]
    [InlineData("findings: { high: Z }", "findings.high")]
    [InlineData("duplication: { exclude: { a: b } }", "duplication.exclude.a")]
    public void AWrongValue_IsRefused_NamesItsKey_AndAppliesNothing(string block, string key)
    {
        var reading = Read(block + "\ncomplexity: { maximum: 10 }");

        Assert.Null(reading.Level);
        Assert.Contains(key, Assert.Single(reading.Errors), StringComparison.Ordinal);
    }

    /// <summary>A template read before the run gives its parameters: the value is not there yet, and nothing is wrong.</summary>
    [Fact]
    public void AParameterNotYetGiven_SaysNothing()
    {
        var reading = Read("coverage: { line: { minimum: \"${{ parameters.minimum }}\" } }");

        Assert.Empty(reading.Errors);
        Assert.Null(reading.Level);
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("85", "recommended", false)]
    [InlineData("95", "recommended", true)]
    [InlineData("nonsense", null, false)]
    [InlineData(null, "strict", true)]
    public void TheFormerFieldsOfTheGate_AreALevel_OnlyWhenTheyAreAChoice(string? minimum, string? preset, bool chosen)
    {
        var gate = new PipelineStepDefinition { Type = "analysis-gate", AnalysisMinimumCoverage = minimum, AnalysisPreset = preset };

        Assert.Equal(chosen, PipelineQualitySettings.Read(null, gate, "zz").Level is not null);
    }

    [Fact]
    public async Task ThePipeline_ChangesTheBlockOfItsTemplate_SettingBySetting()
    {
        var merged = PipelineQualitySettings.Merge(
            Block("coverage: { line: { minimum: 80, grades: { b: 60 } } }\nduplication: { exclude: [a, b] }"),
            Block("coverage.line.minimum: 90\nduplication: { exclude: [c] }"));
        var settings = QualitySettingsMerge.Merge([PipelineQualitySettings.Read(merged, null, null).Level!]);

        Assert.Equal((90d, 60d), (settings.LineCoverage.A, settings.LineCoverage.B));
        Assert.Equal(["c"], settings.DuplicationExclude);
        Assert.Null(PipelineQualitySettings.Merge(null, null));

        // Through the resolution of a real template, down to the YAML the run keeps.
        var (_, yaml) = await ShippedTemplateResolution.ResolveWithSnapshotAsync(
            "application-quality", "generic/application-quality.yaml",
            "name: zz\nextends: application-quality@1\nquality_settings: { complexity: { maximum: 10 } }\nstages: []\n", []);
        Assert.Equal(10, RunQualitySettings.Of([], yaml).Settings.Complexity.A);
    }

    /// <summary>Saving a pipeline refuses the block with the message of the page.</summary>
    [Fact]
    public void TheValidationOfAPipeline_RefusesAWrongBlock()
    {
        var valid = Errors(Pipeline("quality_settings: { coverage: { line: { minimum: 90 } } }"));
        var wrong = Errors(Pipeline("quality_settings: { coverage: { line: { minimum: 900 } } }"));

        Assert.DoesNotContain(valid, error => error.Contains("quality_settings", StringComparison.Ordinal));
        Assert.Contains(wrong, error => error.StartsWith("quality_settings: ", StringComparison.Ordinal));
    }

    /// <summary>Every grading rule a template ships and that a setting covers is in the frozen list: a template that changes one
    /// adds its new form to <c>shipped-grading-rules.json</c>, else its projects would no longer follow their settings.</summary>
    [Theory]
    [InlineData("generic/application-quality.yaml")]
    [InlineData("generic/application-security.yaml")]
    [InlineData("generic/application-security-history.yaml")]
    [InlineData("generic/application-security-external.yaml")]
    public void TheRulesOfTheCurrentTemplates_AreInTheFrozenList(string resource)
    {
        var definition = YamlParsingHelper.ParseAndValidate(DeliveryTemplateCatalog.ReadResource(resource))!;
        var gate = Assert.Single(AnalysisGates.In(YamlParsingHelper.FlattenJobs(definition)));

        Assert.All(gate.AnalysisGrading!.Rules, rule => Assert.True(ShippedGradingRules.Contains(rule), rule.Key));
        Assert.False(ShippedGradingRules.Contains(gate.AnalysisGrading.Rules[0] with { B = 3.5 }));
        Assert.Contains(gate.AnalysisPreset, new[] { null, "recommended" });
    }

    /// <summary>With a setting written, the rules of a template and those of a gate without any are the same limits.</summary>
    [Theory]
    [InlineData("generic/application-quality.yaml")]
    [InlineData("generic/application-security.yaml")]
    public void TheTemplate_AndAGateWithoutGrading_GiveTheSameLimits(string resource)
    {
        var settings = QualitySettingsMerge.Merge([new(AnalysisPolicyScope.Project, "zz", 1, PipelineQualitySettings.Read(Block("""
            coverage.line.minimum: 90
            duplication.maximum: 2
            complexity.maximum: 12
            architecture.cycles.grades.b: 3
            build_warnings.grades.b: 4
            findings.high: E
            findings.critical: F
            findings.others_b_up_to: 7
            """), null, null).Level!.Document)]);
        var definition = YamlParsingHelper.ParseAndValidate(DeliveryTemplateCatalog.ReadResource(resource))!;
        var gate = AnalysisGates.In(YamlParsingHelper.FlattenJobs(definition)).Single();
        // The template leaves the minimum to a parameter the run gives.
        gate = gate with { AnalysisMinimumCoverage = null };

        var template = Limits(QualityGradingRules.Of(gate, settings));
        var own = Limits(QualityGradingRules.Of(gate with { AnalysisGrading = null }, settings));

        Assert.Equal(own, template);
        Assert.Empty(PipelineAnalysisGradingValidator.Validate(gate.AnalysisScope, QualityGradingRules.Of(gate with { AnalysisGrading = null }, settings)));
    }

    private static List<(string, double?, double?, double?, double?, double?)> Limits(PipelineAnalysisGradingDefinition grading) =>
        [.. grading.Rules.OrderBy(rule => rule.Key, StringComparer.Ordinal).Select(rule => (rule.Key, rule.A, rule.B, rule.C, rule.D, rule.E))];

    private static PipelineQualityReading Read(string block) => PipelineQualitySettings.Read(Block(block), null, "zz");

    private static Dictionary<string, object?>? Block(string block) =>
        YamlParsingHelper.ParseAndValidate(Pipeline("quality_settings:\n" + string.Join('\n', block.Split('\n').Select(line => "  " + line))))!.QualitySettings;

    private static List<string> Errors(string yaml)
    {
        var errors = new List<string>();
        PipelineDefinitionValidator.ValidateDefinitionBasics(YamlParsingHelper.ParseAndValidate(yaml)!, errors, []);
        return errors;
    }

    private static string Pipeline(string block) =>
        $"name: zz\n{block}\nstages:\n  - name: Build\n    steps:\n      - name: Echo\n        type: script\n        command: echo zz\n";
}
