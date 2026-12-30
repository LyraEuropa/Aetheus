// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Analysis;

/// <summary>
/// The rule of a quality gate policy, as one set of properties shared by every shape that carries it: the policy read
/// from the API (<see cref="AnalysisPolicyDto"/>), the rule written to it or to an export file
/// (<see cref="UpsertAnalysisPolicyRequest"/>) and the editor's form. Implementing it adds no member, so the JSON of
/// those shapes does not change. Copies between them go through <see cref="AnalysisPolicyRules"/>.
/// </summary>
public interface IAnalysisPolicyRules
{
    string? PolicyKey { get; }
    string Name { get; }
    AnalysisCategory? Category { get; }
    string? ScannerKey { get; }
    string? RuleId { get; }
    AnalysisSeverity? SeverityThreshold { get; }
    bool NewFindingsOnly { get; }
    string? MetricKey { get; }
    AnalysisPolicyOperator? Operator { get; }
    double? Threshold { get; }
    string? BranchPattern { get; }
    string? EnvironmentPattern { get; }
    AnalysisGateBehavior Behavior { get; }
    int Priority { get; }
    bool Enabled { get; }
}
