// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Pipelines;

/// <summary>
/// PIPE-28 (user decision of 2026-12-28, which replaces R1-80): a control that ran to the end and found failures is not a
/// technical error. Its step and its run end Success, the run is graded F when tests failed, and its result is refused:
/// nothing deploys it, merges it or reuses it on its own. What the control found is read from the outputs it published:
/// <list type="bullet">
/// <item>a required test gate of the candidate's seal set to a non-zero value (its suite found failures),</item>
/// <item>or the seal itself refusing the result (<c>CANDIDATE_DEPLOYABLE=false</c>).</item>
/// </list>
/// The gate list is the seal's own (deploy/pipelines/toto-conformance-fixture/common/deploy/scripts/generate-candidate-assurance-contract.mjs, its
/// <c>tests</c> object): every one of them grades F when non-zero. An advisory probe such as
/// <c>SMOKE_GATE_STATUS</c> (a <c>type: smoke</c> step with the default <c>evidence_gate: advisory</c>)
/// is deliberately not in it: a finding it records does not refuse anything.
/// A trigger step carries the outputs of the run it started, so a child whose result is refused refuses its parent's.
/// </summary>
public static class PipelineControlVerdict
{
    /// <summary>The output a candidate's assurance seal publishes; "false" refuses the result (R2-146).</summary>
    public const string DeployableVerdictVariable = "CANDIDATE_DEPLOYABLE";

    /// <summary>The seal's test keys and the status variable each one is graded from.</summary>
    public static readonly IReadOnlyDictionary<string, string> TestGateStatusVariables =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["unit"] = "UNIT_TEST_GATE_STATUS",
            ["analyzers"] = "ANALYZER_TEST_GATE_STATUS",
            ["currentIntegration"] = "QA_CURRENT_INTEGRATION_GATE_STATUS",
            ["currentE2E"] = "QA_CURRENT_E2E_GATE_STATUS",
            ["previousSmoke"] = "QA_PREVIOUS_SMOKE_GATE_STATUS",
            ["previousIntegration"] = "QA_PREVIOUS_INTEGRATION_GATE_STATUS",
            ["previousE2E"] = "QA_PREVIOUS_E2E_GATE_STATUS",
            ["agentCompatibility"] = "QA_AGENT_COMPATIBILITY_GATE_STATUS",
            ["performance"] = "QA_PERFORMANCE_GATE_STATUS"
        };

    private static readonly HashSet<string> GateVariables =
        new(TestGateStatusVariables.Values, StringComparer.OrdinalIgnoreCase);

    /// <summary>A status that is set and is not 0: the suite found something.</summary>
    public static bool IsFindings(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim() != "0";

    /// <summary>True for one output that says a suite failed. Two steps may publish the same suite (the CI's unit tests, then
    /// the quality's): a reader that keeps one value per name keeps this one, whatever the other step said.</summary>
    public static bool IsFailedSuite(string name, string? value) => GateVariables.Contains(name) && IsFindings(value);

    /// <summary>True when one of these outputs refuses the result: a required test gate with findings,
    /// or the seal's explicit refusal.</summary>
    public static bool RefusesResult(IEnumerable<KeyValuePair<string, string>> outputs) => Refusals(outputs).Any();

    /// <summary>The seal's keys of the suites these outputs say failed ("currentE2E"), in the seal's order: with one of them
    /// the run is graded F, whatever its other grades.</summary>
    public static IReadOnlyList<string> FailedSuites(IReadOnlyDictionary<string, string> outputs)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        return [.. TestGateStatusVariables
            .Where(gate => outputs.TryGetValue(gate.Value, out var status) && IsFindings(status))
            .Select(gate => gate.Key)];
    }

    /// <summary>The variable that names the failed tests of a suite, beside its status
    /// (<c>UNIT_TEST_GATE_STATUS</c> -> <c>UNIT_TEST_FAILED_TESTS</c>).</summary>
    public static string FailedTestsVariable(string suiteKey) =>
        TestGateStatusVariables[suiteKey].Replace("_GATE_STATUS", "_FAILED_TESTS", StringComparison.Ordinal);

    /// <summary>The outputs that refuse the result, as published (<c>UNIT_TEST_GATE_STATUS</c> with its
    /// non-zero value, <c>CANDIDATE_DEPLOYABLE</c> set to false): what the result is refused for
    /// (recette R1-9).</summary>
    public static IEnumerable<KeyValuePair<string, string>> Refusals(IEnumerable<KeyValuePair<string, string>> outputs)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        return outputs.Where(variable =>
            IsFailedSuite(variable.Key, variable.Value)
            || (string.Equals(variable.Key, DeployableVerdictVariable, StringComparison.OrdinalIgnoreCase)
                && bool.TryParse(variable.Value, out var deployable) && !deployable));
    }
}
