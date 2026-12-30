// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Shared;

public static class AnalysisPresentation
{
    public static LyraTone SeverityBadge(AnalysisSeverity severity) => severity switch
    {
        AnalysisSeverity.Critical => LyraTone.Danger,
        AnalysisSeverity.High => LyraTone.Warning,
        AnalysisSeverity.Medium => LyraTone.Accent,
        AnalysisSeverity.Low => LyraTone.Neutral,
        _ => LyraTone.Neutral
    };

    /// <summary>The badge colour of a finding's status, the same in the findings list and in a finding's
    /// decision history.</summary>
    public static LyraTone FindingStatusBadge(AnalysisFindingStatus status) => status switch
    {
        AnalysisFindingStatus.Accepted => LyraTone.Warning,
        AnalysisFindingStatus.FalsePositive => LyraTone.Accent,
        AnalysisFindingStatus.Mitigated => LyraTone.Success,
        _ => LyraTone.Neutral
    };
}
