// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Recette R-40: the checks of <c>trigger: after</c> and its <c>after:</c> block that need nothing but the definition. A
/// pipeline is either scheduled or started after another one, never both; it names the pipeline it follows; it does not
/// follow itself. Whether the followed pipeline exists in the organization is checked where the organization is known
/// (<see cref="PipelineAfterReferenceValidator"/>).
/// </summary>
internal static class PipelineAfterTriggerValidator
{
    internal const string ScheduleAndAfterError =
        "A pipeline is either scheduled or started after another one: remove schedule: or the after: block.";

    internal const string SelfReferenceError = "A pipeline cannot start after itself (after.pipeline names this pipeline).";

    internal static void Validate(PipelineYamlDefinition definition, ICollection<string> errors, ICollection<string> warnings)
    {
        var after = definition.After;
        var isAfter = PipelineAfterTriggers.IsAfterTrigger(definition.Trigger);
        if (after is not null && !string.IsNullOrWhiteSpace(definition.Schedule))
            errors.Add(ScheduleAndAfterError);
        if (!isAfter)
        {
            if (after is not null)
                warnings.Add("`after:` only applies to `trigger: after`; it will be ignored for this trigger type.");
            return;
        }

        if (after is null || string.IsNullOrWhiteSpace(after.Pipeline))
        {
            errors.Add("`trigger: after` needs an after: block naming the pipeline it follows (after.pipeline).");
            return;
        }

        if (after.Pipeline.Trim().Length > PipelineAfterTriggers.MaxNameLength
            || (after.Project?.Trim().Length ?? 0) > PipelineAfterTriggers.MaxNameLength)
            errors.Add($"after.project and after.pipeline hold at most {PipelineAfterTriggers.MaxNameLength} characters.");
        if (!PipelineAfterTriggers.IsKnownWhen(after.When))
            errors.Add($"after.when must be '{PipelineAfterTriggers.WhenCompleted}' or '{PipelineAfterTriggers.WhenSuccess}'.");
        // D21-29: the night window of a chained nightly (latest start, optional opening, time zone).
        if (PipelineAfterTriggers.StartWindowError(after) is { } windowError)
            errors.Add(windowError);
        if (string.IsNullOrWhiteSpace(after.Project)
            && string.Equals(after.Pipeline.Trim(), definition.Name.Trim(), StringComparison.Ordinal))
            errors.Add(SelfReferenceError);
    }
}
