// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

public sealed class PipelineAnalysisGateRuleValidatorTests
{
    [Fact]
    public void Validate_AcceptsCompactQualityOverrides()
    {
        var rules = new List<PipelineAnalysisGateRuleDefinition>
        {
            new() { Key = "quality.coverage.line", Minimum = 82, Behavior = "block" },
            new() { Key = "quality.duplication.percentage", Maximum = 4, Behavior = "warn" }
        };

        var errors = PipelineAnalysisGateRuleValidator.Validate("quality", "strict", rules);

        Assert.Empty(errors);
    }

    [Fact]
    public void Validate_RejectsAmbiguousAndDuplicateRules()
    {
        var rules = new List<PipelineAnalysisGateRuleDefinition>
        {
            new() { Key = "quality.coverage.line", Minimum = 80, Maximum = 90 },
            new() { Key = "quality.coverage.line", Behavior = "ignore" }
        };

        var errors = PipelineAnalysisGateRuleValidator.Validate("quality", null, rules);

        Assert.Contains(errors, error => error.Contains("both minimum and maximum", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("declared more than once", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("behavior must be warn or block", StringComparison.Ordinal));
    }

    [Fact]
    public void ParseAndValidate_DeserializesFriendlyYamlContract()
    {
        const string yaml = """
            stages:
              - name: Analyze
                steps:
                  - name: Quality gate
                    type: analysis-gate
                    analysis_scope: quality
                    analysis_preset: recommended
                    analysis_rules:
                      - key: quality.coverage.line
                        minimum: 82
                        behavior: block
            """;

        var definition = YamlParsingHelper.ParseAndValidate(yaml);
        var gate = Assert.Single(Assert.Single(definition!.Stages).Steps);

        Assert.Equal("recommended", gate.AnalysisPreset);
        var rule = Assert.Single(gate.AnalysisRules);
        Assert.Equal("quality.coverage.line", rule.Key);
        Assert.Equal(82, rule.Minimum);
    }

    /// <summary>REG-27b: a percentage, on a quality gate only; the message names the field.</summary>
    [Theory]
    [InlineData("quality", "95", null)]
    [InlineData("quality", "\"${{ parameters.minimumCoverage }}\"", null)]
    [InlineData("quality", "0", "must be a percentage")]
    [InlineData("quality", "101", "must be a percentage")]
    [InlineData("quality", "high", "must be a percentage")]
    [InlineData("security", "95", "only for quality gates")]
    public void ValidateStages_AcceptsOnlyAPercentageAsTheMinimumCoverageOfAQualityGate(
        string scope, string value, string? refusal)
    {
        var yaml = $"""
            stages:
              - name: Analyze
                steps:
                  - name: Gate
                    type: analysis-gate
                    analysis_scope: {scope}
                    analysis_minimum_coverage: {value}
            """;

        var definition = YamlParsingHelper.ParseAndValidate(yaml)!;
        List<string> errors = [];

        PipelineDefinitionValidator.ValidateStages(definition, errors, []);

        var ofTheField = errors.Where(error => error.Contains("analysis_minimum_coverage", StringComparison.Ordinal)).ToList();
        if (refusal is null)
            Assert.Empty(ofTheField);
        else
            Assert.Contains(refusal, Assert.Single(ofTheField), StringComparison.Ordinal);
    }
}
