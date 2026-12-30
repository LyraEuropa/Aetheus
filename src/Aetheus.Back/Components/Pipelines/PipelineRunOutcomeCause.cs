// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Shared.Components.Pipelines;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Why a run ended Failed or Rejected, in the words the engine recorded (recette R1-9): the result mail
/// and the notification payload carry it so the reader does not have to open the run to learn the cause.
/// A cause the engine did not record stays null: nothing is invented.
/// </summary>
/// <param name="Cause">The recorded reason, a failure code, an exit code, or the refusing outputs.</param>
/// <param name="CauseStep">The step(s) it concerns, as <c>Stage / Step</c>.</param>
/// <param name="FailedTests">PIPE-28: the failed tests of the suites that refuse the result, as their steps named them.</param>
internal sealed record PipelineRunOutcomeCause(string? Cause, string? CauseStep, string? FailedTests = null)
{
    public const int MaxCauseLength = 400;
    public const int MaxFailedTests = 20;
    public const int MaxFailedTestsLength = 1500;
    private const int MaxSteps = 3;

    public static PipelineRunOutcomeCause None { get; } = new(null, null);

    /// <summary>A Failed run: the first blocking failed step's reason, and the failed steps (at most three).</summary>
    public static PipelineRunOutcomeCause ForFailure(IReadOnlyList<StepFailureProjection> failedSteps)
    {
        ArgumentNullException.ThrowIfNull(failedSteps);
        if (failedSteps.Count == 0) return None;
        var cause = failedSteps.Select(Describe).FirstOrDefault(text => text is not null);
        return new PipelineRunOutcomeCause(
            cause is null ? null : Clip(cause),
            string.Join(", ", failedSteps.Take(MaxSteps).Select(StepName)));
    }

    /// <summary>
    /// A Rejected run: the outputs that refused the result (<see cref="PipelineControlVerdict.Refusals"/>).
    /// Read from every successful step's outputs, without the pipeline definition: a refusing output published by a
    /// step the definition marks advisory would be listed too. The gate variables are the seal's own.
    /// </summary>
    public static PipelineRunOutcomeCause ForRejection(IEnumerable<StepOutputProjection> outputs)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        var read = outputs
            .Select(output => (output, variables: PipelineRunHelpers.DeserializeResolvedVariables(output.OutputVariablesJson)))
            .ToList();
        var refusing = read
            .Select(item => (item.output, refusals: PipelineControlVerdict.Refusals(item.variables).ToList()))
            .Where(item => item.refusals.Count > 0)
            .ToList();
        if (refusing.Count == 0) return None;
        var cause = string.Join(", ", refusing.SelectMany(item => item.refusals).Select(pair => $"{pair.Key}={pair.Value}").Distinct());
        var steps = string.Join(", ", refusing.Take(MaxSteps).Select(item => $"{item.output.StageName} / {item.output.StepName}"));
        return new PipelineRunOutcomeCause(Clip(cause), steps, FailedTestNames([.. read.Select(item => item.variables)]));
    }

    // The names published beside a status that is not 0 (UNIT_TEST_FAILED_TESTS), each once: a trigger step carries those of
    // the run it started, and two steps may publish the same suite. A suite already counts what it left out ("+4 more").
    private static string? FailedTestNames(IReadOnlyList<Dictionary<string, string>> outputs)
    {
        var suites = outputs.SelectMany(PipelineControlVerdict.FailedSuites).Select(PipelineControlVerdict.FailedTestsVariable).ToHashSet(StringComparer.Ordinal);
        var lists = outputs.SelectMany(variables => variables).Where(variable => suites.Contains(variable.Key))
            .Select(variable => variable.Value).Distinct(StringComparer.Ordinal);
        var names = new List<string>();
        var left = 0;
        foreach (var name in lists.SelectMany(list => list.Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            if (LeftOut(name) is { } more) left += more;
            else if (!names.Contains(name, StringComparer.Ordinal)) names.Add(name);
        }
        if (names.Count == 0) return null;
        var shown = new List<string>();
        var length = 0;
        foreach (var name in names.Take(MaxFailedTests))
        {
            length += name.Length + 2;
            if (length > MaxFailedTestsLength) break;
            shown.Add(name);
        }
        left += names.Count - shown.Count;
        if (left > 0) shown.Add(string.Create(CultureInfo.InvariantCulture, $"+{left} more"));
        return string.Join(", ", shown);
    }

    private static int? LeftOut(string name) =>
        name.StartsWith('+') && name.EndsWith(" more", StringComparison.Ordinal)
        && int.TryParse(name.AsSpan(1, name.Length - 6), NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : null;

    private static string StepName(StepFailureProjection step) =>
        $"{step.StageName} / {step.StepName}" + (string.IsNullOrEmpty(step.MatrixLeg) ? string.Empty : $" ({step.MatrixLeg})");

    // The task's own reason first, with its code; a code alone; an exit code alone; else nothing was recorded.
    private static string? Describe(StepFailureProjection step)
    {
        var reason = step.FailureReason?.Trim();
        var code = step.FailureCode?.Trim();
        if (!string.IsNullOrEmpty(reason)) return string.IsNullOrEmpty(code) ? reason : $"{reason} ({code})";
        if (!string.IsNullOrEmpty(code)) return code;
        return step.ExitCode is { } exit ? string.Create(CultureInfo.InvariantCulture, $"exit code {exit}") : null;
    }

    private static string Clip(string text) => text.Length <= MaxCauseLength ? text : text[..MaxCauseLength];
}
