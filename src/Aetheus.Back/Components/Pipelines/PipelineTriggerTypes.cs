// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>The stored trigger type of a YAML <c>trigger:</c> value: <c>webhook</c>, <c>schedule</c>, <c>after</c>
/// (recette R-40, stored as <see cref="PipelineTriggerType.Downstream"/>) or <c>manual</c>; anything else is
/// <paramref name="fallback"/>.</summary>
internal static class PipelineTriggerTypes
{
    public static PipelineTriggerType Parse(string? trigger, PipelineTriggerType fallback = PipelineTriggerType.Manual) =>
        trigger?.Trim().ToLowerInvariant() switch
        {
            "webhook" => PipelineTriggerType.Webhook,
            "schedule" => PipelineTriggerType.Schedule,
            PipelineAfterTriggers.TriggerValue => PipelineTriggerType.Downstream,
            "manual" => PipelineTriggerType.Manual,
            _ => fallback
        };
}
