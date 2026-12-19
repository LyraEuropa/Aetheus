// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Projects.ProjectDetailSections;

public partial class ProjectPipelinesSection
{
    [Parameter, EditorRequired] public List<PipelineDto>? Pipelines { get; set; }
    [Parameter, EditorRequired] public int ProjectId { get; set; }

    /// <summary>How long the list waits for the readiness verdict before it is drawn without it (R3-68, bounded).</summary>
    [Parameter] public TimeSpan ReadinessWait { get; set; } = TimeSpan.FromSeconds(2);

    private bool _listShown;
    private int? _armedProjectId;
    private CancellationTokenSource? _waitCts;

    protected override void OnParametersSet()
    {
        if (Pipelines is null || _armedProjectId == ProjectId) return;
        _armedProjectId = ProjectId;
        _listShown = false;
        _waitCts?.Cancel();
        _waitCts?.Dispose();
        _waitCts = new CancellationTokenSource();
        _ = ShowListAfterWaitAsync(_waitCts.Token);
    }

    // The verdict (any outcome) shows the list at once; this is the bound for a verdict that has not come.
    private async Task ShowListAfterWaitAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(ReadinessWait, ct);
        }
        catch (OperationCanceledException)
        {
            // Disposed or re-armed for another project: nothing to show for this wait.
            return;
        }

        await InvokeAsync(() =>
        {
            if (ct.IsCancellationRequested || _listShown) return;
            _listShown = true;
            StateHasChanged();
        });
    }

    private void OnReadinessLoaded()
    {
        _listShown = true;
        _waitCts?.Cancel();
    }

    public void Dispose()
    {
        _waitCts?.Cancel();
        _waitCts?.Dispose();
        // The verdict can still answer after the page was left (OnReadinessLoaded): nothing left to cancel then.
        _waitCts = null;
    }
}
