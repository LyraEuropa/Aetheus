// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics.CodeAnalysis;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>The outcome of merging the wizard's choices into a pipeline definition: the document to write (the one given when
/// nothing changes) with what changed, or the reason the merge is not possible (never both).</summary>
internal sealed record PipelineSetupReconcileEdit(
    string? Yaml, string? Error, IReadOnlyList<PipelineSetupReconcileChangeDto> Changes)
{
    public bool Succeeded => Error is null;
    public bool Changed => Changes.Count > 0;
}

/// <summary>
/// Merges what the setup wizard's choices ask of a pipeline it generated (<see cref="PipelineSetupReconcileTarget"/>) into that
/// pipeline's own YAML, by editing its text so comments, order, quotes and every key the user added stay as written. It only
/// ever adds or switches on: an <c>*_ENABLED</c> variable not already true becomes true, a pipeline-name variable with no value
/// is written, an <c>on_success:</c> entry for the deployment pipeline is added when none names it. A variable that holds a
/// value (a name the user typed) is kept. The one thing taken out is the <c>deployServer</c> choice an older deployment or fast
/// release declared, when asked (R-24, <see cref="PipelineSetupReconcileServerChoice"/>). It never trusts its own edit: the original and the result are
/// parsed and compared, and the merge is refused unless the two differ by exactly those changes (as
/// <see cref="PipelineScheduleYamlEditor"/> and <see cref="PipelineHolderListYamlEditor"/> do).
/// </summary>
internal static class PipelineSetupReconcileYamlEditor
{
    private const string VariablesKey = "variables";
    private const string OnSuccessKey = "on_success";
    private const string TrueValue = "true";

    /// <summary>Where a new <c>on_success:</c> list goes when the document has none: after the first of these that exists.</summary>
    private static readonly string[] OnSuccessAfter = ["source_branch", "schedule", "trigger", "extends", "name"];

    /// <summary>The template the document extends, without its version; null when it extends none or is not one mapping.</summary>
    public static string? ExtendedTemplate(string yaml)
    {
        var document = PipelineScheduleYamlEditor.Parse(yaml, out _);
        if (document is null || !document.TryGetValue("extends", out var value) || value is not string extends
            || string.IsNullOrWhiteSpace(extends))
        {
            return null;
        }

        extends = extends.Trim();
        var separator = extends.LastIndexOf('@');
        return separator > 0 ? extends[..separator] : extends;
    }

    public static PipelineSetupReconcileEdit Apply(string? yaml, PipelineSetupReconcileTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!TryPrepare(yaml, target, out var source, out var prepareError))
        {
            return Fail(prepareError);
        }

        var (document, variables, onSuccess, text) = source;
        var changes = new List<PipelineSetupReconcileChangeDto>();
        var error = MergeVariables(text, variables, target, changes) ?? MergeOnSuccess(text, onSuccess, target, changes)
            ?? (target.MoveDeployServerToLibrary ? PipelineSetupReconcileServerChoice.Remove(text, document, changes) : null);
        if (error is not null)
        {
            return Fail(error);
        }

        // The original, with exactly the merged changes applied to the generic tree, is what the edited text must read as.
        if (variables.Count > 0)
        {
            document[VariablesKey] = variables;
        }

        if (onSuccess.Count > 0)
        {
            document[OnSuccessKey] = onSuccess;
        }

        return changes.Count == 0 ? new PipelineSetupReconcileEdit(yaml, null, []) : Verified(text.ToString(), document, changes);
    }

    /// <summary>The parsed document, its variables and on_success list, and its editable text; or why the merge cannot start.</summary>
    private static bool TryPrepare(
        string? yaml, PipelineSetupReconcileTarget target,
        [NotNullWhen(true)] out ReconcileSource? source, [NotNullWhen(false)] out string? error)
    {
        source = null;
        if (string.IsNullOrWhiteSpace(yaml))
        {
            error = "The pipeline YAML is empty.";
            return false;
        }

        if (HasUnwritableValue(target))
        {
            error = "A name or a value to write holds characters that cannot be written safely in the YAML.";
            return false;
        }

        var document = PipelineScheduleYamlEditor.Parse(yaml, out var parseError);
        if (document is null)
        {
            error = parseError ?? "The pipeline YAML does not parse.";
            return false;
        }

        if (!TryReadVariables(document, out var variables))
        {
            error = "The value of 'variables' is not a mapping of names to values.";
            return false;
        }

        if (!TryReadOnSuccess(document, out var onSuccess))
        {
            error = "The value of 'on_success' is not a list.";
            return false;
        }

        var text = RootMappingText.Create(yaml, out var layoutError);
        if (text is null)
        {
            error = layoutError ?? "The pipeline YAML could not be edited.";
            return false;
        }

        source = new ReconcileSource(document, variables, onSuccess, text);
        error = null;
        return true;
    }

    private static bool HasUnwritableValue(PipelineSetupReconcileTarget target) =>
        target.EnabledFlags.Concat(target.Variables.SelectMany(variable => new[] { variable.Name, variable.Value }))
            .Concat([target.DeployAfterSuccess ?? string.Empty]).Any(value => !IsWritable(value));

    private sealed record ReconcileSource(
        Dictionary<object, object?> Document, Dictionary<object, object?> Variables, List<object?> OnSuccess,
        RootMappingText Text);

    private static PipelineSetupReconcileEdit Verified(
        string edited, Dictionary<object, object?> expected, List<PipelineSetupReconcileChangeDto> changes)
    {
        var parsed = PipelineScheduleYamlEditor.Parse(edited, out var editedError);
        if (parsed is null)
        {
            return Fail($"The edited pipeline YAML was refused, nothing was written: {editedError}");
        }

        return YamlTree.AreEqual(expected, parsed)
            ? new PipelineSetupReconcileEdit(edited, null, changes)
            : Fail("The edit would have changed more than the variables, the on_success list and the server choice of the choices, so it was refused.");
    }

    private static string? MergeVariables(
        RootMappingText text, Dictionary<object, object?> variables, PipelineSetupReconcileTarget target,
        List<PipelineSetupReconcileChangeDto> changes)
    {
        foreach (var flag in target.EnabledFlags.Distinct(StringComparer.Ordinal))
        {
            if (variables.TryGetValue(flag, out var current) && string.Equals(current?.ToString(), TrueValue, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (text.SetNestedScalar(VariablesKey, flag, TrueValue) is { } error)
            {
                return error;
            }

            variables[flag] = TrueValue;
            changes.Add(Change(PipelineSetupReconcileChangeKind.EnableFlag, flag, TrueValue));
        }

        foreach (var variable in target.Variables)
        {
            if (variables.TryGetValue(variable.Name, out var current) && !string.IsNullOrWhiteSpace(current?.ToString()))
            {
                continue;
            }

            if (text.SetNestedScalar(VariablesKey, variable.Name, variable.Value) is { } error)
            {
                return error;
            }

            variables[variable.Name] = variable.Value;
            changes.Add(Change(PipelineSetupReconcileChangeKind.SetVariable, variable.Name, variable.Value));
        }

        return null;
    }

    private static string? MergeOnSuccess(
        RootMappingText text, List<object?> onSuccess, PipelineSetupReconcileTarget target,
        List<PipelineSetupReconcileChangeDto> changes)
    {
        var deployment = target.DeployAfterSuccess;
        if (string.IsNullOrWhiteSpace(deployment)
            || onSuccess.Any(entry => entry is IDictionary<object, object?> map && map.TryGetValue("pipeline", out var name)
                && string.Equals(name?.ToString()?.Trim(), deployment, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        if (text.AddToList(OnSuccessKey, [$"pipeline: {Quoted(deployment)}\nrelease: latest"], OnSuccessAfter) is { } error)
        {
            return error;
        }

        onSuccess.Add(new Dictionary<object, object?> { ["pipeline"] = deployment, ["release"] = "latest" });
        changes.Add(Change(PipelineSetupReconcileChangeKind.AddOnSuccess, deployment, null));
        return null;
    }

    // Absent or null is no variable; anything but a mapping is not a variables block.
    private static bool TryReadVariables(Dictionary<object, object?> document, out Dictionary<object, object?> variables)
    {
        variables = [];
        if (!document.TryGetValue(VariablesKey, out var value) || value is null)
        {
            return true;
        }

        if (value is not Dictionary<object, object?> map)
        {
            return false;
        }

        variables = map;
        return true;
    }

    // Absent or null is an empty list; anything but a list is not an on_success list.
    private static bool TryReadOnSuccess(Dictionary<object, object?> document, out List<object?> onSuccess)
    {
        onSuccess = [];
        if (!document.TryGetValue(OnSuccessKey, out var value) || value is null)
        {
            return true;
        }

        if (value is not List<object?> list)
        {
            return false;
        }

        onSuccess = list;
        return true;
    }

    /// <summary>The pipeline name of an on_success entry, quoted so it stays a string whatever it holds.</summary>
    private static string Quoted(string value) => "\"" + value + "\"";

    /// <summary>Quotes, backslashes, control characters and edge spaces would need escaping: refused, a variable name, a pipeline
    /// name and the values written here never have them. The empty string passes (an absent deployment).</summary>
    private static bool IsWritable(string value) =>
        value.Trim() == value && !value.Any(c => char.IsControl(c) || c is '"' or '\'' or '\\' or '#');

    private static PipelineSetupReconcileChangeDto Change(PipelineSetupReconcileChangeKind kind, string name, string? value) =>
        new() { Kind = kind, Name = name, Value = value };

    private static PipelineSetupReconcileEdit Fail(string error) => new(null, error, []);
}
