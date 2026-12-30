// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Analysis;

public sealed record AnalysisRunContext(
    int OrganizationId,
    int ProjectId,
    int PipelineRunId,
    string? BranchName,
    string? CommitHash,
    string? DefaultBranch,
    string? EnvironmentName = null,
    string ProjectName = "",
    string PipelineYaml = "",
    IReadOnlyList<string>? MissingCauseOutputs = null)
{
    /// <summary>The settings this analysis is judged with, read by the publication (<see cref="IRunQualitySettingsReader"/>).
    /// A context nobody completed has Aetheus's own values and what its pipeline writes.</summary>
    public RunQualitySettings Quality
    {
        get => field ??= RunQualitySettings.Of([], PipelineYaml);
        init;
    }
}
