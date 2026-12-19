// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Shared.Components.Pipelines;

/// <summary>The languages a <c>complexity</c> step measures, read by the control plane (which records them on the
/// step's task and expects the reports they publish) and by the agent (which measures them), so both read the same
/// list the same way. The value is comma-separated among <see cref="CSharp"/>, <see cref="GdScript"/> and
/// <see cref="Python"/>, case and spaces ignored; unset, the step measures C# alone, as it always did.</summary>
public static class ComplexityLanguages
{
    /// <summary>The pipeline variable naming the languages (see docs/contracts/godot-pipeline-recipe.md).</summary>
    public const string VariableName = "AETHEUS_COMPLEXITY_LANGUAGES";

    public const string CSharp = "csharp";
    public const string GdScript = "gdscript";
    public const string Python = "python";

    private static readonly string[] s_known = [CSharp, GdScript, Python];

    /// <summary>The languages named, in the order given and without repeats; <c>[csharp]</c> for an unset value.
    /// False for a name outside the three, or a value that names none.</summary>
    public static bool TryParse(string? value, out IReadOnlyList<string> languages)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            languages = [CSharp];
            return true;
        }
        var parsed = new List<string>();
        languages = parsed;
        foreach (var item in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var name = item.ToLowerInvariant();
            if (!s_known.Contains(name, StringComparer.Ordinal)) return false;
            if (!parsed.Contains(name, StringComparer.Ordinal)) parsed.Add(name);
        }
        return parsed.Count > 0;
    }
}
