// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Analysis;

/// <summary>R-24: a reason the grade of a project or of a release is below A, written in plain words (the Back keeps it
/// structured).</summary>
internal static class GradeReasonText
{
    /// <summary>The tooltip of a release's grade badge: what the letter is, then each reason it is below A.</summary>
    internal static string Tooltip(IStringLocalizer<AppStrings> localizer, ReleaseDto release)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(release);
        return string.Join("\n", [localizer["AssuranceGrade"].Value, .. Of(localizer, release)]);
    }

    /// <summary>The reasons recorded on a release, in plain words; the letter stands for one the record left out.</summary>
    internal static IEnumerable<string> Of(IStringLocalizer<AppStrings> localizer, ReleaseDto release) =>
        release.AssuranceReasons.Select(reason => For(localizer, reason with { Grade = reason.Grade ?? release.AssuranceGrade }));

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
            AnalysisGradeReasonKind.GradeCapped => string.Format(
                culture, localizer["GradeReasonCapped"], grade, CapReason(localizer, reason.Detail)),
            _ => string.Format(culture, localizer["GradeReasonSealWithoutDetail"], grade)
        };
    }

    /// <summary>Why a grade is capped: a known code (<see cref="GradeCapReasons"/>) in the user's language, else the text
    /// itself.</summary>
    private static string CapReason(IStringLocalizer<AppStrings> localizer, string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return "-";
        var label = localizer["GradeCapReason_" + reason];
        return label.ResourceNotFound ? reason : label.Value;
    }

    /// <summary>The suite or analysis a reason names, as a person reads it; the raw name when no label exists for it.</summary>
    private static string Suite(IStringLocalizer<AppStrings> localizer, string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject)) return "-";
        var label = localizer["GradeSuite" + char.ToUpperInvariant(subject[0]) + subject[1..]];
        return label.ResourceNotFound ? subject : label.Value;
    }
}
