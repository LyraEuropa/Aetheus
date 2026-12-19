// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// R-4: what the completion of an agent task records for a <c>type: trigger</c> step instead of preparing its child run:
/// the step is persisted Running with no child and no task (the persisted intent, which the recovery sweep releases back to
/// Pending when no worker took it), and this carries what the background start needs and the database does not hold (the
/// matrix leg's variables and the secret names, as the dispatching pass resolved them). It lives in memory only; a lost one
/// is rebuilt by the recovery sweep, which makes the step Pending so the scheduler dispatches it again.
/// </summary>
public sealed record PipelineDeferredTriggerStep(
    int RunId,
    int StepRunId,
    string StageName,
    PipelineStepDefinition StepDefinition,
    Dictionary<string, string> LegVariables,
    HashSet<string> SecretKeys,
    string? InitiatedBy,
    bool CancellationRequestedWhenRecorded);
