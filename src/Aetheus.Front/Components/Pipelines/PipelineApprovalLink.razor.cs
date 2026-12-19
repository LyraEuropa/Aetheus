// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Components;

namespace Aetheus.Front.Components.Pipelines;

/// <summary>
/// Recette R-24, R-65: the address an approval request mail links to. There is no intermediate page: opened with
/// <c>?action=approve</c> or <c>?action=reject</c> by a signed-in reader, it decides the approval through the
/// authenticated API, exactly once (the action is taken off the address before the request, so a reload or Back
/// never repeats it), then lands on the run page. Approving an approval that expired relaunches what it held back
/// (the server reopens or resumes the run, or starts it again) and lands on the run that now executes. The server
/// keeps every check: the reader's right to decide, an approval already decided; a refusal is said in a toast on
/// the run page. <c>?action=comment</c>, no action, or a reader who was not signed in when the link was opened (the
/// sign-in drops the action, see <see cref="LoginRedirect"/>) land on the run page at once, deciding nothing.
/// </summary>
public partial class PipelineApprovalLink
{
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private AuthStateProvider Auth { get; set; } = default!;
    [Inject] private NotifyHelper Toast { get; set; } = default!;
    [Inject] private PendingApprovalsService PendingApprovals { get; set; } = default!;

    [Parameter] public int RunId { get; set; }
    [Parameter] public int ApprovalId { get; set; }

    [SupplyParameterFromQuery(Name = LoginRedirect.OneShotActionParameter)] public string? Action { get; set; }

    private (int RunId, int ApprovalId)? _handledFor;

    protected override async Task OnParametersSetAsync()
    {
        if (_handledFor == (RunId, ApprovalId)) return;
        var target = (RunId, ApprovalId);
        _handledFor = target;
        var follow = RunId;
        if (Decision(Action) is { } wanted && Auth.IsAuthenticated)
        {
            // The action is spent the moment it is read: the address keeps no trace of it.
            Nav.NavigateTo($"/pipelines/runs/{RunId}/approvals/{ApprovalId}", replace: true);
            var decider = new PipelineRunApprovalController(Api, Toast, () => Task.CompletedTask, PendingApprovals);
            if (await decider.DecideApprovalAsync(ApprovalId, RunId, wanted) && decider.FollowRunId is { } relaunched)
                follow = relaunched;
            // F-FRONT-007: the reader moved to another approval meanwhile; that one's own pass owns the address now.
            if ((RunId, ApprovalId) != target) return;
        }
        Nav.NavigateTo($"/pipelines/runs/{follow}", replace: true);
    }

    /// <summary>The decision an action names; none for <c>comment</c> or anything else.</summary>
    internal static ApprovalStatus? Decision(string? action) => action switch
    {
        "approve" => ApprovalStatus.Approved,
        "reject" => ApprovalStatus.Rejected,
        _ => null
    };
}
