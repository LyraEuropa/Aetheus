// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Analysis.Quality;

/// <summary>The organization and the project a level belongs to, with their names; all null for the platform.</summary>
internal sealed record QualitySettingsOwner(int? OrganizationId, string? OrganizationName, string? ProjectName);
