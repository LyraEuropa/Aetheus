// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aetheus.Shared.Components.Analysis;

/// <summary>The value in force of one setting and where it comes from.</summary>
public sealed record EffectiveQualitySetting
{
    public string Key { get; init; } = string.Empty;
    public JsonElement Value { get; init; }

    /// <summary>The level that gives the value; System for Aetheus's own.</summary>
    public AnalysisPolicyScope Scope { get; init; }

    /// <summary>The name of the organization, project or pipeline that gives it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; init; }

    /// <summary>The version of that level's document; 0 for Aetheus and a pipeline.</summary>
    public int Version { get; init; }

    /// <summary>Set when the value was brought back to the limit of the grade above it: the value it would have had. The
    /// origin is then the level of that limit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? BroughtBackFrom { get; init; }

    /// <summary>The rules that decide instead of this value, each for what its kind says; null when the value decides
    /// alone.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<QualityDecidingRule>? DecidedBy { get; init; }
}
