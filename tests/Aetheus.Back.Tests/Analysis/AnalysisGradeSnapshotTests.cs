// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Analysis;

namespace Aetheus.Back.Tests.Analysis;

/// <summary>PLAN-004, lot 2: the stored grade of a report writes each deciding rule once, and reads it back on each setting
/// it decides.</summary>
public sealed class AnalysisGradeSnapshotTests
{
    [Fact]
    public void ARuleThatDecidesSeveralSettings_IsWrittenOnce_AndReadBackOnEach()
    {
        var grading = Rule("grade.own", "grade.own", QualityDecidingRuleKind.GradingRule);
        var stored = Rule("quality.coverage.line", "House", QualityDecidingRuleKind.StoredRule);
        var summary = new AnalysisGradeSummaryDto
        {
            Settings = [Setting("a", 1, grading), Setting("b", 2), Setting("c", 3, grading, stored)]
        };

        var json = AnalysisGradeSnapshot.Write(summary);
        var read = AnalysisGradeSnapshot.Read(json)!;

        Assert.Equal(json.IndexOf("grade.own", StringComparison.Ordinal), json.LastIndexOf("grade.own", StringComparison.Ordinal));
        Assert.Equal([grading], read.Settings![0].DecidedBy);
        Assert.Null(read.Settings[1].DecidedBy);
        Assert.Equal([grading, stored], read.Settings[2].DecidedBy);
        Assert.Null(read.DecidingRules);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    public void AnUnreadableSnapshot_GivesNothing(string json) => Assert.Null(AnalysisGradeSnapshot.Read(json));

    private static QualityDecidingRule Rule(string key, string name, QualityDecidingRuleKind kind) =>
        new() { Kind = kind, Key = key, Name = name, Scope = AnalysisPolicyScope.Pipeline };

    private static EffectiveQualitySetting Setting(string key, double value, params QualityDecidingRule[] rules) =>
        new() { Key = key, Value = JsonSerializer.SerializeToElement(value), DecidedBy = rules.Length == 0 ? null : rules };
}
