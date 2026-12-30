// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Organizations;

/// <summary>What a page about one object shows, to ask which organization owns it (ORG25-1).</summary>
public enum OrganizationOwnedKind
{
    Project = 0,
    Server = 1,
    Pipeline = 2,
    PipelineRun = 3,
    PipelineTemplate = 4,
    Environment = 5,
    Release = 6,
    Vault = 7,
    VariableLibrary = 8,
    GitRepository = 9,
    GitCommit = 10,
    GitBranch = 11,
    AnalysisFinding = 12,
    AiTask = 13,
    Alert = 14,
    Artifact = 15
}
