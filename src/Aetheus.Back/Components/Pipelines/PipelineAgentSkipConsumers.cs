// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using System.Text.RegularExpressions;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// skip_without_agent (user decision 2026-12-21): the succeeded steps of a run that read an output of a trigger step skipped
/// for lack of agent. When a retry decides the skip again, what they produced may describe a Windows CI that did not run
/// while it now does, so they are replayed with it; so are the steps that read what a replayed step published.
/// <list type="bullet">
/// <item>A step reads a variable by <c>$(NAME)</c> in any of its keys or of its stage's, by its condition or its stage's, by
/// its bare name in a <c>with</c> value or in <c>status_variables</c>, and by the variable's name in its script, which
/// receives every run variable in its environment (the reading of <see cref="PipelineRunHelpers.ScopeStepEnvironment"/>). A
/// variable declared from that one is read the same way. A catalog function also reads the variables its descriptor names as
/// defaults, and a release step those of the candidate's verdict, without the definition naming them.</item>
/// <item>A step whose stage ended before the output existed (its stage is one the publishing stage depends on) read
/// nothing of it and is left alone.</item>
/// <item>A script file of the repository that reads its environment is not seen: its step says it by naming the variable.</item>
/// </list>
/// <c>partial</c> only for the <c>[GeneratedRegex]</c> source generator.
/// </summary>
internal static partial class PipelineAgentSkipConsumers
{
    private const string FlakyTestsSuffix = "_FLAKY_TESTS";

    /// <summary>The prefixes of the variables the release step reads its assurance verdict and its reasons from.</summary>
    private static readonly string[] VerdictPrefixes = ["CANDIDATE_", "ANALYSIS_"];

    /// <summary>The words of a script or of a description, less the name a <c>##aetheus[setvariable name=X]</c> line writes.</summary>
    [GeneratedRegex(@"(?<!##aetheus\[setvariable\s+name=)\b[A-Za-z_]\w*", RegexOptions.CultureInvariant)]
    private static partial Regex ScriptWord();

    /// <summary>Whether a stored <see cref="PipelineStepRun.SkippedReason"/> is a skip for lack of agent.</summary>
    public static bool IsAgentSkip(string? skippedReason) =>
        StoredProblem.CodeOf(skippedReason) is PipelineProblemCodes.TriggerSkippedWithoutAgent or PipelineProblemCodes.TriggerSkippedChildCancelled;

    /// <summary>The steps of <paramref name="succeeded"/> to replay with <paramref name="skipped"/>, the steps skipped for lack
    /// of agent that still hold their outputs; none when the snapshot is missing or cannot be read.</summary>
    public static List<PipelineStepRun> Of(
        string? yamlSnapshot, IEnumerable<PipelineStepRun> skipped, IEnumerable<PipelineStepRun> succeeded)
    {
        if (string.IsNullOrWhiteSpace(yamlSnapshot) || YamlParsingHelper.ParseAndValidate(yamlSnapshot) is not { } definition) return [];
        var stages = YamlParsingHelper.FlattenJobs(definition)
            .GroupBy(stage => stage.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(stage => stage.Key, stage => stage.First(), StringComparer.OrdinalIgnoreCase);
        var candidates = succeeded.ToList();
        var replayed = new List<PipelineStepRun>();
        var publishers = new Queue<PipelineStepRun>(skipped);
        while (publishers.TryDequeue(out var publisher))
        {
            var names = WithAliases(
                PipelineRunHelpers.DeserializeResolvedVariables(publisher.OutputVariablesJson).Keys, definition.Variables);
            if (names.Count == 0) continue;
            foreach (var reader in candidates.Where(step => MayHaveRead(step, publisher, names, stages)).ToList())
            {
                candidates.Remove(reader);
                replayed.Add(reader);
                publishers.Enqueue(reader);
            }
        }
        return replayed;
    }

    private static bool MayHaveRead(
        PipelineStepRun reader, PipelineStepRun publisher, HashSet<string> names, Dictionary<string, PipelineStageDefinition> stages)
    {
        if (!stages.TryGetValue(reader.StageName, out var stage)) return false;
        // The steps of one stage run together: only a stage the publisher waited for is known to have ended before.
        if (PipelineAnalysisGateOrderingValidator.IsAncestor(reader.StageName, publisher.StageName, stages)) return false;
        var name = PipelineRunHelpers.BaseStepName(reader);
        return stage.Steps.Find(step => step.Name == name) is { } definition
            && Reads(stage, definition, WithAliases(names, stage.Variables));
    }

    private static bool Reads(PipelineStageDefinition stage, PipelineStepDefinition step, HashSet<string> names) =>
        ReadsInItsKeys(stage, step, names)
        || step.With.Values.Concat(step.StatusVariables).Any(value => value is not null && names.Contains(value.Trim()))
        || Words(step.Shell).Any(names.Contains)
        || (PipelineFunctionCatalog.Find(step.Function) is { } function
            && function.Parameters.SelectMany(parameter => Words(parameter.Description)).Any(names.Contains))
        || (string.Equals(step.Type, "release", StringComparison.OrdinalIgnoreCase) && names.Any(IsVerdictVariable));

    private static IEnumerable<string> Words(string text) => ScriptWord().Matches(text).Select(word => word.Value);

    private static bool ReadsInItsKeys(PipelineStageDefinition stage, PipelineStepDefinition step, HashSet<string> names)
    {
        if (PipelineConditionEvaluator.FindComparedVariable(step.Condition) is { } compared && names.Contains(compared)) return true;
        if (PipelineConditionEvaluator.FindComparedVariable(stage.Condition) is { } gated && names.Contains(gated)) return true;
        // Every key of both, those of a later step type included. The step's own skip_without_agent is not what it read.
        var keys = JsonSerializer.Serialize(step with { SkipWithoutAgent = null })
            + JsonSerializer.Serialize(stage with { Steps = [], Jobs = [], Variables = [] });
        return References(keys, names);
    }

    // $(NAME), or $(stage.step.NAME), the qualified name every output also has.
    private static bool References(string text, HashSet<string> names) =>
        PipelineCommandBuilder.ReferencedVariableNames(text).Any(name => names.Contains(name[(name.LastIndexOf('.') + 1)..]));

    /// <summary><paramref name="names"/> and the variables declared from them, directly or through one another.</summary>
    private static HashSet<string> WithAliases(IEnumerable<string> names, Dictionary<string, string> declared)
    {
        var all = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        while (declared.Where(entry => !all.Contains(entry.Key) && References(entry.Value ?? string.Empty, all))
               .Select(entry => entry.Key).ToList() is { Count: > 0 } aliases)
            all.UnionWith(aliases);
        return all;
    }

    private static bool IsVerdictVariable(string name) =>
        name.EndsWith(FlakyTestsSuffix, StringComparison.OrdinalIgnoreCase)
        || Array.Exists(VerdictPrefixes, prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
}
