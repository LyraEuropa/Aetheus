// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aetheus.Shared.Components.Analysis.Quality;

/// <summary>The quality settings of the platform, an organization or a project: what each level changes, and the values in
/// force there with their origin.</summary>
public sealed record QualitySettingsDto
{
    /// <summary>The level read: Global (the platform), Organization or Project.</summary>
    public AnalysisPolicyScope Scope { get; init; }

    /// <summary>The version of this level's document, 0 when it was never saved. A save sends it back.</summary>
    public int Version { get; init; }

    public DateTime? UpdatedAt { get; init; }
    public string? UpdatedBy { get; init; }

    /// <summary>This level's own values by key; an absent key is inherited.</summary>
    public Dictionary<string, JsonElement> Settings { get; init; } = [];

    /// <summary>The stored keys this version of Aetheus cannot use (left by a later one): they apply nothing, and a save
    /// keeps them.</summary>
    public List<string> Unread { get; init; } = [];

    /// <summary>The own values of the levels above this one, the platform first.</summary>
    public List<QualitySettingsLevelDto> Inherited { get; init; } = [];

    /// <summary>Every setting with its value in force here.</summary>
    public List<EffectiveQualitySetting> Effective { get; init; } = [];
}

public sealed record QualitySettingsLevelDto
{
    public AnalysisPolicyScope Scope { get; init; }
    public string? Name { get; init; }
    public int Version { get; init; }
    public Dictionary<string, JsonElement> Settings { get; init; } = [];

    /// <summary>As <see cref="QualitySettingsDto.Unread"/>, for this level.</summary>
    public List<string> Unread { get; init; } = [];
}

/// <summary>Replaces the document of one level: a key it leaves out goes back to the inherited value.</summary>
public sealed class SaveQualitySettingsRequest
{
    /// <summary>The version read before the change. Another one in the database is refused (409).</summary>
    [Range(0, int.MaxValue)]
    public int Version { get; init; }

    /// <summary>The whole new document; an empty one gives every value back to the levels above, so it must be said. Given
    /// twice, or holding a key twice, the body is refused.</summary>
    [Required]
    [BoundedDictionary(100, 100, 40_000)]
    [JsonConverter(typeof(UniqueKeysJsonConverter))]
    public required Dictionary<string, JsonElement> Settings
    {
        get;
        init => field = field is null ? value : throw new JsonException("The settings are given twice.");
    }
}

/// <summary>One saved version of a level's document.</summary>
public sealed record QualitySettingsRevisionDto
{
    public int Version { get; init; }
    public Dictionary<string, JsonElement> Settings { get; init; } = [];
    public DateTime CreatedAt { get; init; }
    public string CreatedBy { get; init; } = string.Empty;
}
