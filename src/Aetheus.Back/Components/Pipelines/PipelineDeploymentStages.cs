// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Which stages start a deployment and which undo it. A typed step says it (<c>bluegreen-up</c>,
/// <c>bluegreen-rollback</c>); a stage that does the same by a script says it with
/// <c>deployment_role</c> (recette R-14). The run status, the cancellation and the dispatch all read
/// these two answers, so a script deployment is judged like a typed one.
/// </summary>
internal static class PipelineDeploymentStages
{
    /// <summary>The step types that change the host by themselves, beside every <c>bluegreen-*</c>.</summary>
    private static readonly HashSet<string> HostChangingTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "deploy", "apache-proxy", "apache-config", "certbot", "restore-backup"
    };

    /// <summary>The step types that read or write the run's own workspace and nothing else on the host.</summary>
    private static readonly HashSet<string> WorkspaceTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "restore-artifacts", "artifacts"
    };

    /// <summary>The stage starts the new deployment.</summary>
    public static bool IsStart(PipelineStageDefinition stage) =>
        RunsStep(stage, "bluegreen-up") || HasRole(stage, PipelineDeploymentRoles.Start);

    /// <summary>A failure handler (<c>condition: failed()</c>) that undoes the deployment; a failure
    /// handler that only notifies never counts.</summary>
    public static bool IsRollback(PipelineStageDefinition stage) => IsFailureHandler(stage) && UndoesDeployment(stage);

    /// <summary>The stage undoes the deployment, whatever its condition.</summary>
    public static bool UndoesDeployment(PipelineStageDefinition stage) =>
        RunsStep(stage, "bluegreen-rollback") || HasRole(stage, PipelineDeploymentRoles.Rollback);

    /// <summary>D21-27: the stage belongs to a deployment: its role or its steps deploy, or its <c>deployment_role</c> says
    /// it starts or undoes one.</summary>
    public static bool Deploys(PipelineStageDefinition stage) =>
        PipelineStageApprovalGate.IsDeploymentStage(stage) || IsStart(stage) || UndoesDeployment(stage);

    /// <summary>
    /// D21-27: a deployment has begun once the agent was handed a step of a stage for which this is true; until then it keeps
    /// no server. Never read from a name:
    /// <list type="number">
    /// <item>a stage that starts or undoes a deployment, or holds a step that changes the host by its type, does;</item>
    /// <item>otherwise the stage's own <c>changes_host</c> decides;</item>
    /// <item>without it, only a stage whose every step stays in the workspace by its type (artifacts restored or published, a
    /// catalog function that touches nothing deployed) does not. A script may do anything: it counts as a change.</item>
    /// </list>
    /// </summary>
    public static bool ChangesHost(PipelineStageDefinition stage) =>
        Deploys(stage)
        && (ChangesHostByItself(stage) || (stage.ChangesHost ?? !stage.Steps.TrueForAll(StaysInWorkspace)));

    /// <summary>Refuses <c>changes_host: false</c> on a stage that changes its host whatever it says.</summary>
    internal static void ValidateChangesHost(PipelineStageDefinition stage, List<string> errors)
    {
        if (stage.ChangesHost == false && ChangesHostByItself(stage))
            errors.Add($"Stage '{stage.Name}': changes_host: false contradicts a stage that deploys or undoes a deployment by its deployment_role or by the type of its steps.");
    }

    /// <summary>D21-27: everything the run starts with deploys, so preparing its workspace is already the deployment and is
    /// not held behind the runs in progress. A run that builds first prepares its workspace like any other.</summary>
    public static bool OpensWithDeployment(PipelineYamlDefinition definition)
    {
        var first = YamlParsingHelper.FlattenJobs(definition)
            .Where(stage => stage.DependsOn.Count == 0 && !IsFailureHandler(stage))
            .ToList();
        return first.Count > 0 && first.TrueForAll(Deploys);
    }

    /// <summary>The names of the stages that start the new colour (a <c>bluegreen-up</c> step, or
    /// <c>deployment_role: start</c>).</summary>
    public static List<string> StartNames(PipelineYamlDefinition definition) =>
        [.. YamlParsingHelper.FlattenJobs(definition).Where(IsStart).Select(stage => stage.Name)];

    /// <summary>The names of the failure handlers that undo the deployment (<see cref="IsRollback"/>): recognised by
    /// what they do rather than by a name, so a failure handler that only notifies never turns a failed run into a
    /// rolled-back one.</summary>
    public static List<string> RollbackNames(PipelineYamlDefinition definition) =>
        [.. YamlParsingHelper.FlattenJobs(definition).Where(IsRollback).Select(stage => stage.Name)];

    private static bool ChangesHostByItself(PipelineStageDefinition stage) =>
        IsStart(stage) || UndoesDeployment(stage)
        || stage.Steps.Exists(step => step.Type is { } type
            && (HostChangingTypes.Contains(type) || type.StartsWith("bluegreen-", StringComparison.OrdinalIgnoreCase)));

    private static bool StaysInWorkspace(PipelineStepDefinition step) =>
        step.Type is { } type
        && (WorkspaceTypes.Contains(type)
            || (string.Equals(type, PipelineFunctionCatalog.StepType, StringComparison.OrdinalIgnoreCase)
                && PipelineFunctionCatalog.Find(step.Function)?.Access == PipelineFunctionAccess.Build));

    private static bool IsFailureHandler(PipelineStageDefinition stage) =>
        string.Equals(stage.Condition?.Trim(), "failed()", StringComparison.OrdinalIgnoreCase);

    private static bool RunsStep(PipelineStageDefinition stage, string stepType) =>
        stage.Steps.Any(step => string.Equals(step.Type, stepType, StringComparison.OrdinalIgnoreCase));

    private static bool HasRole(PipelineStageDefinition stage, string role) =>
        string.Equals(stage.DeploymentRole?.Trim(), role, StringComparison.OrdinalIgnoreCase);
}
