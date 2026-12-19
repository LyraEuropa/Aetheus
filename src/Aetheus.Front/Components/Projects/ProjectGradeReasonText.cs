// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Projects;

/// <summary>R-24: a reason a project grade is below A, written in plain words (the Back keeps it structured).</summary>
internal static class ProjectGradeReasonText
{
    internal static string For(IStringLocalizer<AppStrings> localizer, AnalysisGradeReasonDto reason)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(reason);
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        var grade = reason.Grade?.ToString() ?? "-";
        return reason.Kind switch
        {
            AnalysisGradeReasonKind.FlakyTests when reason.Count <= 1 => string.Format(
                culture, localizer["GradeReasonFlakyOne"], Suite(localizer, reason.Subject), reason.Detail),
            AnalysisGradeReasonKind.FlakyTests => string.Format(
                culture, localizer["GradeReasonFlakyMany"], reason.Count, Suite(localizer, reason.Subject), reason.Detail),
            AnalysisGradeReasonKind.FailedTests => string.Format(
                culture, localizer["GradeReasonFailed"], Suite(localizer, reason.Subject),
                string.IsNullOrWhiteSpace(reason.Detail) ? "-" : reason.Detail),
            AnalysisGradeReasonKind.AnalysisGrade => string.Format(
                culture, localizer["GradeReasonAnalysis"], Suite(localizer, reason.Subject), grade),
            AnalysisGradeReasonKind.NotDeployable when reason.Count > 0 => string.Format(
                culture, localizer["GradeReasonNotDeployable"], reason.Count),
            AnalysisGradeReasonKind.NotDeployable => localizer["GradeReasonNotDeployableNoTests"].Value,
            AnalysisGradeReasonKind.LimitingDomain => string.Format(
                culture, localizer["GradeReasonLimitingDomain"],
                Enum.TryParse<AnalysisGradeDomain>(reason.Subject, out var domain)
                    ? AnalysisGradeBreakdown.DomainLabel(localizer, domain)
                    : reason.Subject,
                grade),
            AnalysisGradeReasonKind.OpenFindings => string.Format(
                culture, localizer["GradeReasonOpenFindings"], reason.Count, grade),
            AnalysisGradeReasonKind.RunGrade => string.Format(culture, localizer["GradeReasonRunGrade"], grade),
            _ => string.Format(culture, localizer["GradeReasonSealWithoutDetail"], grade)
        };
    }

    /// <summary>The suite or analysis a reason names, as a person reads it; the raw name when no label exists for it.</summary>
    private static string Suite(IStringLocalizer<AppStrings> localizer, string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject)) return "-";
        var label = localizer["GradeSuite" + char.ToUpperInvariant(subject[0]) + subject[1..]];
        return label.ResourceNotFound ? subject : label.Value;
    }
}
