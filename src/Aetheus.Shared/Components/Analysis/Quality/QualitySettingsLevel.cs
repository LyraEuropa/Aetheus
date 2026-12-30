// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Analysis.Quality;

/// <summary>The document of one level, with what names it in the origin of a value.</summary>
/// <param name="Scope">Global (the platform), Organization, Project or Pipeline.</param>
/// <param name="Name">The name of the organization, project or pipeline; null for the platform.</param>
/// <param name="Version">The version of the document; for a pipeline, 0 (Git versions its file).</param>
public sealed record QualitySettingsLevel(
    AnalysisPolicyScope Scope, string? Name, int Version, QualitySettingsDocument Document);
