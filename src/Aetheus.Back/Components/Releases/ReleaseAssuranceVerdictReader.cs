// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;

namespace Aetheus.Back.Components.Releases;

/// <param name="Reasons">What lowered the letter below A or refused the release (R-24); empty for an A that
/// stays deployable. See <see cref="ReleaseAssuranceReasons"/>.</param>
public sealed record AssuranceVerdict(
    AnalysisGrade? Grade, bool? Deployable, int? BlockingTestCount, IReadOnlyList<AnalysisGradeReasonDto>? Reasons = null);

/// <summary>
/// F1: reads the CANDIDATE_ASSURANCE_GRADE / CANDIDATE_DEPLOYABLE / CANDIDATE_BLOCKING_TESTS output
/// variables the AssuranceSeal stage published on a run (see
/// <c>deploy/pipelines/toto-conformance-fixture/common/deploy/scripts/generate-candidate-assurance-contract.mjs</c> and the inline seal step of
/// <c>.pipeline/aetheus-candidate.yaml</c>), the same output-variable scan
/// <see cref="PipelineRunGradeAggregation"/> already uses for the run list's grade column. Extracted out
/// of <see cref="ReleaseService"/> (over the file-size budget), not for reuse elsewhere yet.
/// <para>PIPE-28: a test suite with failures (its <c>*_GATE_STATUS</c> is not 0, published by the run or handed up by a run it
/// triggered) makes the release an F that is not deployable, whatever letter the run published: a candidate template or an
/// agent older than that decision graded a candidate from its analysis gates alone, because a red test stopped the run.</para>
/// </summary>
public static class ReleaseAssuranceVerdictReader
{
    // The word the platform's own seal writes for a suite with failures ("currentE2E=Failed").
    private const string FailedStatus = "Failed";

    /// <summary>Returns null when the run carries none of the three variables and no failed test suite (a legacy release, or
    /// one published outside the candidate pipeline) or when <paramref name="pipelineRepo"/> is null.</summary>
    public static async Task<AssuranceVerdict?> ReadAsync(
        IPipelineRepository? pipelineRepo, int pipelineRunId, CancellationToken ct)
    {
        if (pipelineRepo is null) return null;

        var stepOutputs = await pipelineRepo.GetSuccessfulStepOutputsAsync(pipelineRunId, ct).ConfigureAwait(false) ?? [];
        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in stepOutputs)
            foreach (var (key, value) in PipelineRunHelpers.DeserializeResolvedVariables(step.OutputVariablesJson))
                if (PipelineControlVerdict.IsFailedSuite(key, value)) vars[key] = value;
                else vars.TryAdd(key, value);

        var failedSuites = PipelineControlVerdict.FailedSuites(vars);
        if (failedSuites.Count > 0) return FailedTests(vars, failedSuites);

        if (!vars.TryGetValue("CANDIDATE_ASSURANCE_GRADE", out var gradeLetter)
            && !vars.ContainsKey("CANDIDATE_DEPLOYABLE"))
            return null;

        AnalysisGrade? grade = Enum.TryParse<AnalysisGrade>(gradeLetter, ignoreCase: true, out var parsedGrade)
            ? parsedGrade
            : null;
        bool? deployable = vars.TryGetValue("CANDIDATE_DEPLOYABLE", out var deployableRaw)
            && bool.TryParse(deployableRaw, out var parsedDeployable)
            ? parsedDeployable
            : null;
        int? blockingCount = vars.TryGetValue("CANDIDATE_BLOCKING_TESTS", out var blockingRaw)
            ? blockingRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length
            : null;

        return new AssuranceVerdict(grade, deployable, blockingCount, ReleaseAssuranceReasons.From(vars, grade, deployable));
    }

    /// <summary>The F of a run with failing suites. The suites the run's seal did not list as blocking are added to its list,
    /// so the release names every one of them.</summary>
    private static AssuranceVerdict FailedTests(Dictionary<string, string> vars, IReadOnlyList<string> failedSuites)
    {
        var blocking = vars.GetValueOrDefault("CANDIDATE_BLOCKING_TESTS", string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        blocking.AddRange(failedSuites
            .Where(suite => !blocking.Any(entry => entry.StartsWith(suite + "=", StringComparison.OrdinalIgnoreCase)))
            .Select(suite => suite + "=" + FailedStatus));
        vars["CANDIDATE_BLOCKING_TESTS"] = string.Join(',', blocking);
        return new AssuranceVerdict(
            AnalysisGrade.F, false, blocking.Count, ReleaseAssuranceReasons.From(vars, AnalysisGrade.F, false));
    }
}
