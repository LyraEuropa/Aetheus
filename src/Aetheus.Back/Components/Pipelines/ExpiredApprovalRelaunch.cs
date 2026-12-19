// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Pipelines;

/// <summary>R-65: how the approval of an expired approval relaunches what it held back.</summary>
public enum ExpiredApprovalRelaunchKind
{
    /// <summary>An environment approval expired before anything it guards ran: the run failed with its
    /// remaining steps still pending. The approval is recorded as approved and the same run goes on from the
    /// stage that waited, its preparation replayed first like a retry (its workspace may be gone).</summary>
    ReopenRun,

    /// <summary>A stage confirmation expired, the deployment was rolled back and the run waits for a resume
    /// (R-39): the run is resumed, which replays the deployment and asks the confirmation again, since what it
    /// confirms was taken offline by the rollback.</summary>
    ResumeRun,

    /// <summary>The run ended in a state that cannot go on: a new run of the same pipeline starts, with the
    /// definition, commit, branch and parameters of the old one (its captured snapshot).</summary>
    NewRun
}

/// <summary>R-65: the relaunch an expired approval leads to, resolved before it is authorized.
/// <paramref name="TargetServerIds"/> are the servers the relaunch executes on, which the approver must
/// administer on top of the approval right, like a resume or a rerun of the run; null for
/// <see cref="ExpiredApprovalRelaunchKind.ReopenRun"/>, which only does what the approval would have let
/// through on time. <paramref name="Plan"/> is the launch plan of a new run, authorized as such.</summary>
public sealed record ExpiredApprovalRelaunch(
    ExpiredApprovalRelaunchKind Kind,
    int RunId,
    IReadOnlyCollection<int>? TargetServerIds,
    PipelineRerunPlan? Plan = null);
