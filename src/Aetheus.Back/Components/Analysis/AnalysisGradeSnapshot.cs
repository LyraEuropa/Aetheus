// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;

namespace Aetheus.Back.Components.Analysis;

/// <summary>The stored form of the grade of a report: everything it holds, each rule that decides written once however many
/// settings it decides. The column has no limit, as the run adds up what its reports kept: a shorter grade would be another
/// one.</summary>
internal static class AnalysisGradeSnapshot
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string Write(AnalysisGradeSummaryDto summary) =>
        JsonSerializer.Serialize(WithEachRuleOnce(summary with { SnapshotHash = string.Empty }), JsonOptions);

    /// <summary>The grade a snapshot holds; null when it is not readable.</summary>
    public static AnalysisGradeSummaryDto? Read(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<AnalysisGradeSummaryDto>(json, JsonOptions) is { } stored ? WithRulesOnSettings(stored) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AnalysisGradeSummaryDto WithEachRuleOnce(AnalysisGradeSummaryDto summary)
    {
        if (summary.Settings?.Any(setting => setting.DecidedBy is not null) != true) return summary;
        var rules = summary.Settings
            .SelectMany((setting, index) => (setting.DecidedBy ?? []).Select(rule => (Rule: rule, Index: index)))
            .GroupBy(item => item.Rule, item => item.Index)
            .Select(group => new StoredQualityDecidingRule(
                group.Key.Name == group.Key.Key ? group.Key with { Name = string.Empty } : group.Key, [.. group]));
        return summary with
        {
            Settings = [.. summary.Settings.Select(setting => setting with { DecidedBy = null })],
            DecidingRules = [.. rules]
        };
    }

    private static AnalysisGradeSummaryDto WithRulesOnSettings(AnalysisGradeSummaryDto stored)
    {
        if (stored.DecidingRules is not { } rules || stored.Settings is null) return stored;
        var bySetting = rules
            .SelectMany(item => item.Settings.Select(index => (Index: index, Rule: item.Rule.Name.Length == 0 ? item.Rule with { Name = item.Rule.Key } : item.Rule)))
            .ToLookup(item => item.Index, item => item.Rule);
        return stored with
        {
            Settings = [.. stored.Settings.Select((setting, index) =>
                bySetting.Contains(index) ? setting with { DecidedBy = [.. bySetting[index]] } : setting)],
            DecidingRules = null
        };
    }
}
