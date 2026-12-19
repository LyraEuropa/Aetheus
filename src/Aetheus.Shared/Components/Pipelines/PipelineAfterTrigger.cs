// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Pipelines;

/// <summary>
/// Recette R-40: the <c>after:</c> block of a pipeline whose <c>trigger: after</c> starts it once another pipeline of the
/// same organization has finished, possibly in another project:
/// <code>
/// trigger: after
/// after:
///   project: Atlas            # the project of the pipeline to follow; absent = this pipeline's own project
///   pipeline: atlas-nightly   # the pipeline to follow
///   when: completed           # completed (default: whatever the outcome) or success
/// </code>
/// The reference is resolved inside the organization of the pipeline that declares it, never elsewhere. No computed
/// property here: the definition is serialized back to YAML after template resolution, and one would come back as an
/// unknown key.
/// </summary>
public sealed record PipelineAfterTrigger
{
    /// <summary>The name of the project of the pipeline to follow; null or blank means this pipeline's own project.</summary>
    public string? Project { get; init; }

    /// <summary>The name of the pipeline to follow.</summary>
    public string Pipeline { get; init; } = string.Empty;

    /// <summary><see cref="PipelineAfterTriggers.WhenCompleted"/> (the default when absent) or
    /// <see cref="PipelineAfterTriggers.WhenSuccess"/>.</summary>
    public string? When { get; init; }
}

/// <summary>The vocabulary and the rules of <see cref="PipelineAfterTrigger"/>, shared by the engine, the validation
/// and the planner.</summary>
public static class PipelineAfterTriggers
{
    /// <summary>The <c>trigger:</c> value of a pipeline started after another one.</summary>
    public const string TriggerValue = "after";

    /// <summary>Starts once the followed run is over, whatever its outcome: a failed upstream nightly does not block the
    /// next one.</summary>
    public const string WhenCompleted = "completed";

    /// <summary>Starts only when the followed run succeeded.</summary>
    public const string WhenSuccess = "success";

    /// <summary>The longest project or pipeline name the block accepts.</summary>
    public const int MaxNameLength = 200;

    /// <summary>True when <paramref name="trigger"/> is <see cref="TriggerValue"/>.</summary>
    public static bool IsAfterTrigger(string? trigger) =>
        string.Equals(trigger?.Trim(), TriggerValue, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the <c>when:</c> value is one the engine knows (absent included).</summary>
    public static bool IsKnownWhen(string? when) =>
        string.IsNullOrWhiteSpace(when)
        || string.Equals(when.Trim(), WhenCompleted, StringComparison.OrdinalIgnoreCase)
        || string.Equals(when.Trim(), WhenSuccess, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the block asks for a successful upstream run only.</summary>
    public static bool SuccessOnly(PipelineAfterTrigger after)
    {
        ArgumentNullException.ThrowIfNull(after);
        return string.Equals(after.When?.Trim(), WhenSuccess, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether a followed run that ended in <paramref name="status"/> starts the pipeline: any terminal status for
    /// <see cref="WhenCompleted"/>, success only for <see cref="WhenSuccess"/>.</summary>
    public static bool FiresOn(PipelineAfterTrigger after, PipelineStatus status) =>
        status.IsTerminal() && (!SuccessOnly(after) || status == PipelineStatus.Success);

    /// <summary>The project named by the block, or <paramref name="ownProjectName"/> when it names none.</summary>
    public static string? ProjectOf(PipelineAfterTrigger after, string? ownProjectName)
    {
        ArgumentNullException.ThrowIfNull(after);
        return string.IsNullOrWhiteSpace(after.Project) ? ownProjectName : after.Project.Trim();
    }

    /// <summary>True when the block of a pipeline of project <paramref name="ownProjectName"/> follows pipeline
    /// <paramref name="upstreamPipelineName"/> of project <paramref name="upstreamProjectName"/>. Both names are compared
    /// exactly, as the validation finds them in the database.</summary>
    public static bool References(
        PipelineAfterTrigger after, string? ownProjectName, string upstreamProjectName, string upstreamPipelineName)
    {
        ArgumentNullException.ThrowIfNull(after);
        return string.Equals(after.Pipeline?.Trim(), upstreamPipelineName, StringComparison.Ordinal)
            && string.Equals(ProjectOf(after, ownProjectName), upstreamProjectName, StringComparison.Ordinal);
    }
}
