// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Analysis;

public enum AnalysisCategory
{
    Sast = 0,
    Secrets = 1,
    Dependencies = 2,
    Container = 3,
    InfrastructureAsCode = 4,
    Sbom = 5,
    Dast = 6,
    CodeQuality = 7,
    Coverage = 8,
    Duplication = 9,
    Architecture = 10,
    /// <summary>Accessibility violations published by a lint step from the axe-core E2E
    /// report.</summary>
    Accessibility = 11,
    /// <summary>Warnings of the project's build (MSBuild, C#, Razor, npm), read from the log of its CI by the
    /// <c>collect-build-warnings</c> function and published by a lint step (ADR-067).</summary>
    BuildWarnings = 12
}
