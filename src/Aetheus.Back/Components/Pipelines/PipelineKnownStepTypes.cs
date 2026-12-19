// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Shared.Components.Pipelines;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// The typed step types a pipeline definition may name. A leaf on purpose: the definition validator, the step
/// secrets validator, the typed-step secret scoping and the step task dispatcher all ask it, and none of them may
/// have to depend on another of those to do so.
/// </summary>
internal static class PipelineKnownStepTypes
{
    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        "release", "substitute", "coverage", "complexity", "lint", "artifacts",
        "deploy", "apache-proxy", "apache-config", "certbot", "trigger", "restore-artifacts",
        "restore-backup", "scanner", "analysis-gate", "publish-observability", "ai", "smoke",
        "dotnet-test", "gate-status", "mutation",
        "bluegreen-migrate", "bluegreen-up", "bluegreen-switch", "bluegreen-commit", "bluegreen-rollback",
        "bluegreen-retire", "bluegreen-revert", "advance-branch", PipelineFunctionCatalog.StepType
    };

    internal static bool IsKnown(string type) => Known.Contains(type);
}
