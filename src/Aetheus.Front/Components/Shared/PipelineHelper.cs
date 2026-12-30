// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Shared;

internal static class PipelineHelper
{
    internal static LyraTone GetRunBadge(PipelineStatus status) => status switch
    {
        PipelineStatus.Success => LyraTone.Success,
        PipelineStatus.Failed => LyraTone.Danger,
        PipelineStatus.Running => LyraTone.Accent,
        PipelineStatus.Partial => LyraTone.Warning,
        // Use warning styling when rollback restored the previous serving version; the label
        // distinguishes it from a partially successful run.
        PipelineStatus.RolledBack => LyraTone.Warning,
        // Use warning styling for a refused result so it remains distinct from a technical
        // execution failure.
        PipelineStatus.Rejected => LyraTone.Warning,
        // Owner decision of 2026-10-24 (recette R-38): a cancelled run is orange like a rolled-back
        // one, not blue, even if that makes it close to the partial and rejected colours.
        PipelineStatus.Cancelled => LyraTone.Warning,
        PipelineStatus.AwaitingResume => LyraTone.Warning,
        _ => LyraTone.Neutral
    };

    /// <summary>The icon that precedes the status name in a run badge (recette R-37), chosen once here
    /// so every status reads the same wherever badges are given an icon. Null for an unknown value, which
    /// keeps the text-only badge.</summary>
    internal static LyraIconName? GetRunIcon(PipelineStatus status) => status switch
    {
        PipelineStatus.Success => LyraIconName.Check,
        PipelineStatus.Failed => LyraIconName.Close,
        PipelineStatus.Cancelled => LyraIconName.Prohibit,
        PipelineStatus.RolledBack => LyraIconName.Reset,
        PipelineStatus.Running => LyraIconName.Sync,
        PipelineStatus.Pending => LyraIconName.Timer,
        PipelineStatus.WaitingForApproval => LyraIconName.Hourglass,
        PipelineStatus.Partial => LyraIconName.Warning,
        // A refusal by the assurance seal is a verdict, not a tolerated failure: a shield with a bar
        // keeps it apart from Partial's warning triangle.
        PipelineStatus.Rejected => LyraIconName.ShieldSlash,
        PipelineStatus.AwaitingResume => LyraIconName.Pause,
        _ => null
    };

    /// <summary>Colour for an analysis gate letter: A and B read as healthy, C as a warning, D and
    /// below as a problem. Same scale the gate overview uses, so the compact badge in a run table and
    /// the detailed view never tell two different stories.</summary>
    internal static LyraTone GetGradeBadge(AnalysisGrade grade) => grade switch
    {
        AnalysisGrade.A or AnalysisGrade.B => LyraTone.Success,
        AnalysisGrade.C => LyraTone.Warning,
        _ => LyraTone.Danger
    };

    /// <summary>M: the step a non-terminal run is currently on, as "Stage · Step" (the running step,
    /// else the next pending non-system step). Null for terminal runs (the status badge conveys the
    /// outcome) or when no step data is loaded. The "System:" stage prefix is stripped for display.</summary>
    internal static string? GetCurrentStepLabel(PipelineRunDto run)
    {
        if (run.Status is not (PipelineStatus.Running or PipelineStatus.Pending or PipelineStatus.WaitingForApproval)) return null;

        var step = run.Steps.FirstOrDefault(s => s.Status == TaskExecutionStatus.Running)
                   ?? run.Steps.FirstOrDefault(s => s.Status == TaskExecutionStatus.Assigned)
                   ?? run.Steps.FirstOrDefault(s => s.Status == TaskExecutionStatus.Pending && !s.IsSystem);
        if (step is null) return null;

        var stage = step.StageName.StartsWith("System:", StringComparison.Ordinal)
            ? step.StageName["System:".Length..]
            : step.StageName;
        return $"{stage} · {step.StepName}";
    }

    internal static string GetTriggerIcon(PipelineTriggerType type) => type switch
    {
        PipelineTriggerType.Webhook => "webhook",
        PipelineTriggerType.Schedule => "schedule",
        _ => "touch_app"
    };
}
