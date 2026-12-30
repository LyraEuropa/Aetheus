// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Analysis.Quality;

/// <summary>The keys of the quality settings (PLAN-004). A key is the path of the setting in the YAML file, its levels
/// joined by dots: <c>coverage: { line: { minimum: 95 } }</c> is <c>coverage.line.minimum</c>.</summary>
public static class QualitySettingKeys
{
    public const string LineCoverageMinimum = "coverage.line.minimum";
    public const string LineCoverageB = "coverage.line.grades.b";
    public const string LineCoverageC = "coverage.line.grades.c";
    public const string LineCoverageD = "coverage.line.grades.d";
    public const string LineCoverageBlocking = "coverage.line.blocking";
    public const string BranchCoverageMinimum = "coverage.branch.minimum";
    public const string DuplicationMaximum = "duplication.maximum";
    public const string DuplicationB = "duplication.grades.b";
    public const string DuplicationC = "duplication.grades.c";
    public const string DuplicationD = "duplication.grades.d";
    public const string DuplicationE = "duplication.grades.e";
    public const string DuplicationBlockIgnoredBelow = "duplication.block.ignored_below";
    public const string DuplicationBlockCostsAFrom = "duplication.block.costs_a_from";
    public const string DuplicationExclude = "duplication.exclude";
    public const string DuplicationBlocking = "duplication.blocking";
    public const string ComplexityMaximum = "complexity.maximum";
    public const string ComplexityB = "complexity.grades.b";
    public const string ComplexityC = "complexity.grades.c";
    public const string ComplexityD = "complexity.grades.d";
    public const string ComplexityE = "complexity.grades.e";
    public const string ComplexityBlocking = "complexity.blocking";
    public const string CyclesMaximum = "architecture.cycles.maximum";
    public const string CyclesB = "architecture.cycles.grades.b";
    public const string CyclesC = "architecture.cycles.grades.c";
    public const string CyclesD = "architecture.cycles.grades.d";
    public const string CyclesE = "architecture.cycles.grades.e";
    public const string BuildWarningsMaximum = "build_warnings.maximum";
    public const string BuildWarningsB = "build_warnings.grades.b";
    public const string BuildWarningsC = "build_warnings.grades.c";
    public const string CriticalFinding = "findings.critical";
    public const string HighFinding = "findings.high";
    public const string OtherFindingsUpToB = "findings.others_b_up_to";
    public const string MinimumDeliveryGrade = "delivery.minimum_grade";
}
