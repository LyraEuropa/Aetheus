// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Pipelines;

public enum PipelineTriggerType
{
    Manual = 0,
    Webhook = 1,
    Schedule = 2,

    /// <summary>Started by another pipeline's run (chaining). The trigger of a pipeline whose YAML says
    /// <c>trigger: after</c> (recette R-40): it starts once the pipeline named by its <c>after:</c> block has
    /// finished. A run started that way, or by an upstream's <c>on_success:</c> list, receives the upstream
    /// context (<c>UPSTREAM_RUN_ID</c>, <c>UPSTREAM_PIPELINE</c>, ...) as variables.</summary>
    Downstream = 3
}
