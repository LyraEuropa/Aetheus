// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Analysis;

/// <summary>What the open findings of a project give: the grade left with one critical finding, with one high finding, and
/// the most other findings that still give a B.</summary>
public sealed record AnalysisFindingsScale(AnalysisGrade Critical, AnalysisGrade High, int MaximumForB);
