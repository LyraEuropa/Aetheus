// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Recette R-60: the stages of a run whose only lasting work is what they put in the run's workspace, by a
/// <c>restore-artifacts</c> step (the immutable candidate payload a production deployment restores before it
/// deploys). A retry replays System:Prepare, which gives the run a fresh workspace (the run's cleanup removed the
/// old one), so these stages are replayed with it: otherwise a later stage reads a payload that is no longer there
/// (wordmorrow-deploy-prod run 3843: "The candidate payload holds no source archive").
/// </summary>
internal static class PipelineWorkspaceRestoreStages
{
    private const string RestoreArtifactsStepType = "restore-artifacts";

    /// <summary>The flattened names of the stages of <paramref name="yamlSnapshot"/> holding a
    /// <c>restore-artifacts</c> step; empty when the snapshot is missing or cannot be read.</summary>
    public static List<string> Of(string? yamlSnapshot)
    {
        if (string.IsNullOrWhiteSpace(yamlSnapshot)) return [];
        var definition = YamlParsingHelper.ParseAndValidate(yamlSnapshot);
        if (definition is null) return [];
        return [.. YamlParsingHelper.FlattenJobs(definition)
            .Where(stage => stage.Steps.Any(step =>
                string.Equals(step.Type, RestoreArtifactsStepType, StringComparison.OrdinalIgnoreCase)))
            .Select(stage => stage.Name)
            .Distinct(StringComparer.Ordinal)];
    }
}
