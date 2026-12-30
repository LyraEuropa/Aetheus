// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Pipelines;

/// <summary>The small info of a block of the planner's calendar (recette R-44): the pipeline, its average duration
/// and its latest run with its state, duration, gate and grade.</summary>
public partial class PipelineScheduleBlockInfo
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private LyraDialogService Dialog { get; set; } = default!;
    [Inject] private TimeProvider Clock { get; set; } = default!;

    /// <summary>The scheduled pipeline the block belongs to.</summary>
    [Parameter, EditorRequired] public ScheduledTaskDto Task { get; set; } = default!;

    /// <summary>Whether the reader may change what starts this pipeline (recette R-40); otherwise the actions are disabled
    /// and say why.</summary>
    [Parameter] public bool CanWrite { get; set; }

    private string? DeniedHint => CanWrite ? null : L["SchedulePermissionDenied"].Value;

    /// <summary>Closes the info with the action asked: the planner page opens the matching dialog.</summary>
    private void Ask(PipelineScheduleTaskAction action) => Dialog.Close(new PipelineScheduleTaskRequest(Task, action));

    private string DurationText => SchedulePhrases.PipelineDuration(L, Task);

    /// <summary>R-39: closes the info with the task to hide; the calendar hands it to the page.</summary>
    private void Hide() => Dialog.Close(new HiddenScheduleTask(ScheduleHiddenTasks.KeyOf(Task), Task.PipelineName));

    private string SourceText => PipelineScheduleSourceText.Label(L, Task);

    private static LyraTone GateTone(AnalysisGateStatus status) => status switch
    {
        AnalysisGateStatus.Passed => LyraTone.Success,
        AnalysisGateStatus.Warning => LyraTone.Warning,
        AnalysisGateStatus.Blocked or AnalysisGateStatus.Error => LyraTone.Danger,
        _ => LyraTone.Neutral
    };
}
