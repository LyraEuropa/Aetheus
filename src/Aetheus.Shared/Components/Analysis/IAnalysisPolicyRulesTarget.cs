// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Analysis;

/// <summary>
/// A shape whose rule of a quality gate policy can be written property by property (the editor's form). The setters
/// mirror the getters of <see cref="IAnalysisPolicyRules"/>; <see cref="AnalysisPolicyRules.CopyRulesTo"/> fills them.
/// </summary>
public interface IAnalysisPolicyRulesTarget
{
    string? PolicyKey { set; }
    string Name { set; }
    AnalysisCategory? Category { set; }
    string? ScannerKey { set; }
    string? RuleId { set; }
    AnalysisSeverity? SeverityThreshold { set; }
    bool NewFindingsOnly { set; }
    string? MetricKey { set; }
    AnalysisPolicyOperator? Operator { set; }
    double? Threshold { set; }
    string? BranchPattern { set; }
    string? EnvironmentPattern { set; }
    AnalysisGateBehavior Behavior { set; }
    int Priority { set; }
    bool Enabled { set; }
}
