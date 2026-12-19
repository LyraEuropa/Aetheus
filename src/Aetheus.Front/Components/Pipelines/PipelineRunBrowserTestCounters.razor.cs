// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Pipelines;

/// <summary>The browser test counters the generic QA step "V E2E suite" publishes as step output variables.</summary>
public partial class PipelineRunBrowserTestCounters
{
    internal const string PassedKey = "QA_E2E_TESTS_PASSED";
    internal const string FailedKey = "QA_E2E_TESTS_FAILED";
    internal const string SkippedKey = "QA_E2E_TESTS_SKIPPED";

    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    [Parameter, EditorRequired] public IReadOnlyList<PipelineStepRunDto> Steps { get; set; } = default!;

    private Counts? Counters => ReadCounters(Steps);

    internal readonly record struct Counts(int Passed, int Failed, int Skipped);

    /// <summary>The counters of the last step that published all three as whole numbers, else null: a
    /// missing or unreadable counter is never shown as zero.</summary>
    internal static Counts? ReadCounters(IEnumerable<PipelineStepRunDto> steps)
    {
        Counts? found = null;
        foreach (var step in steps)
        {
            var outputs = step.OutputVariables;
            if (TryRead(outputs, PassedKey, out var passed) && TryRead(outputs, FailedKey, out var failed) && TryRead(outputs, SkippedKey, out var skipped))
                found = new Counts(passed, failed, skipped);
        }

        return found;
    }

    private static bool TryRead(Dictionary<string, string> outputs, string key, out int value)
    {
        value = 0;
        return outputs.TryGetValue(key, out var text)
            && int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value);
    }
}
