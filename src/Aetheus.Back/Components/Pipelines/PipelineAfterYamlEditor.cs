// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Recette R-40: the text edits of the planner's "Start after..." and "Schedule at a fixed time" on a pipeline YAML, made
/// like the schedule editor's (<see cref="PipelineScheduleYamlEditor"/>): on the text, so comments, quotes and line
/// endings stay as written, and never trusted: the original and the result are parsed and must be equal except for the
/// keys asked to change. A layout it cannot keep is refused rather than guessed.
/// </summary>
public static class PipelineAfterYamlEditor
{
    private const string AfterKey = "after";
    private const string ScheduleKey = "schedule";
    private const string TriggerKey = "trigger";

    /// <summary>D21-29: the keys of the night window of an <c>after:</c> block.</summary>
    private static readonly string[] WindowKeys = ["not_after", "not_before", "time_zone"];

    /// <summary>Writes <c>trigger: after</c> and the <c>after:</c> block naming pipeline <paramref name="pipeline"/> of
    /// project <paramref name="project"/>, and takes <c>schedule:</c> out: a pipeline is either scheduled or started after
    /// another one. An <c>after:</c> block already written is replaced.</summary>
    public static ScheduleYamlEditResult SetAfter(string? yaml, string project, string pipeline, string when)
    {
        if (string.IsNullOrWhiteSpace(yaml)) return ScheduleYamlEditResult.Fail("The pipeline YAML is empty.");
        if (LinkError(project, pipeline, when) is { } linkError) return ScheduleYamlEditResult.Fail(linkError);

        var original = PipelineScheduleYamlEditor.Parse(yaml, out var parseError);
        var text = original is null ? null : RootMappingText.Create(yaml, out parseError);
        if (original is null || text is null) return ScheduleYamlEditResult.Fail(parseError ?? "The pipeline YAML does not parse.");

        List<(string Key, string Value)> entries = [("project", project), ("pipeline", pipeline), ("when", when)];
        var editError = KeepWindow(original, entries)
            ?? RepeatedKey(text)
            ?? text.RemoveEntry(ScheduleKey)
            ?? text.RemoveEntry(AfterKey)
            ?? text.SetScalar(TriggerKey, PipelineAfterTriggers.TriggerValue, quoteWhenAdded: false, "name")
            ?? text.AddBlockMapping(AfterKey, entries, TriggerKey, "name");
        if (editError is not null) return ScheduleYamlEditResult.Fail(editError);

        var expected = new Dictionary<object, object?>(original);
        expected.Remove(ScheduleKey);
        expected[TriggerKey] = PipelineAfterTriggers.TriggerValue;
        expected[AfterKey] = entries.ToDictionary(entry => (object)entry.Key, entry => (object?)entry.Value);
        return Verify(text.ToString(), expected);
    }

    /// <summary>Why the link asked cannot be written; null when it can.</summary>
    private static string? LinkError(string project, string pipeline, string when)
    {
        if (!IsWritable(project) || !IsWritable(pipeline))
            return "The project or pipeline name holds characters that cannot be written safely in the YAML.";
        return string.IsNullOrWhiteSpace(when) || !PipelineAfterTriggers.IsKnownWhen(when)
            ? $"The start must be '{PipelineAfterTriggers.WhenCompleted}' or '{PipelineAfterTriggers.WhenSuccess}'."
            : null;
    }

    /// <summary>D21-29: the night window written in the block (not_after, not_before, time_zone) is kept: the planner changes
    /// what the pipeline follows, never when its night ends. A value that cannot be written back safely is refused: the
    /// reason is returned.</summary>
    private static string? KeepWindow(Dictionary<object, object?> original, List<(string Key, string Value)> entries)
    {
        if (!original.TryGetValue(AfterKey, out var block) || block is not Dictionary<object, object?> kept) return null;
        foreach (var key in WindowKeys)
        {
            if (!kept.TryGetValue(key, out var value) || value is null) continue;
            if (value is not string written || !IsWritable(written))
                return $"after.{key} cannot be kept as written; edit the YAML instead.";
            entries.Add((key, written));
        }

        return null;
    }

    /// <summary>Takes the <c>after:</c> block out, everything else as written; a YAML without one is returned as it is.</summary>
    public static ScheduleYamlEditResult RemoveAfter(string? yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml)) return ScheduleYamlEditResult.Fail("The pipeline YAML is empty.");
        var original = PipelineScheduleYamlEditor.Parse(yaml, out var parseError);
        if (original is null) return ScheduleYamlEditResult.Fail(parseError ?? "The pipeline YAML does not parse.");
        if (!original.ContainsKey(AfterKey)) return ScheduleYamlEditResult.Ok(yaml);

        var text = RootMappingText.Create(yaml, out var layoutError);
        if (text is null) return ScheduleYamlEditResult.Fail(layoutError ?? "The pipeline YAML could not be edited.");
        if (text.RemoveEntry(AfterKey) is { } editError) return ScheduleYamlEditResult.Fail(editError);

        var expected = new Dictionary<object, object?>(original);
        expected.Remove(AfterKey);
        return Verify(text.ToString(), expected);
    }

    private static string? RepeatedKey(RootMappingText text) =>
        new[] { ScheduleKey, TriggerKey, AfterKey }.Where(key => text.CountKey(key) > 1)
            .Select(key => $"The key '{key}' is written more than once at the top level.")
            .FirstOrDefault();

    /// <summary>Quotes, backslashes, control characters and edge spaces would need escaping: refused, a project or
    /// pipeline name the planner offers has none.</summary>
    private static bool IsWritable(string value) =>
        value.Length is > 0 and <= PipelineAfterTriggers.MaxNameLength
        && value.Trim() == value
        && !value.Any(c => char.IsControl(c) || c is '"' or '\\');

    private static ScheduleYamlEditResult Verify(string edited, Dictionary<object, object?> expected)
    {
        var parsed = PipelineScheduleYamlEditor.Parse(edited, out var error);
        if (parsed is null) return ScheduleYamlEditResult.Fail($"The edited pipeline YAML was refused, nothing was written: {error}");
        return YamlTree.AreEqual(expected, parsed)
            ? ScheduleYamlEditResult.Ok(edited)
            : ScheduleYamlEditResult.Fail("The edit would have changed more than the start of the pipeline, so it was refused.");
    }
}
