// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aetheus.Shared.Components.Analysis;

/// <summary>The stored form of the reasons a release's seal lowered its letter (R-24): a JSON array kept on the
/// release row when it is published, read back when the project grade is built. Written by the platform, so it
/// is normally a JSON array of <see cref="AnalysisGradeReasonDto"/>; a corrupt row is tolerated on read
/// (<see cref="Parse"/>).</summary>
public static class AnalysisGradeReasonsJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>The JSON array of the reasons; null when there is none, so the column stays empty.</summary>
    public static string? Serialize(IReadOnlyCollection<AnalysisGradeReasonDto> reasons)
    {
        ArgumentNullException.ThrowIfNull(reasons);
        return reasons.Count == 0 ? null : JsonSerializer.Serialize(reasons, Options);
    }

    /// <summary>The reasons stored by <see cref="Serialize"/>; empty for a null or blank column, and for a corrupt one.</summary>
    public static IReadOnlyList<AnalysisGradeReasonDto> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<AnalysisGradeReasonDto>>(json, Options) ?? [];
        }
        catch (JsonException)
        {
            // A corrupt row must not break every project list, menu and portfolio that reads grades: no reason is
            // returned, so a grade below A falls back to the SealWithoutDetail reason and is still explained.
            return [];
        }
    }
}
