// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Validates the <c>secrets:</c> list of a step: the Vault secrets a typed step declares so that it receives them
/// (<see cref="PipelineTypedStepSecrets"/>). Refused at save time where it could never take effect, so a
/// declaration that does nothing is not mistaken for one that works.
/// </summary>
internal static partial class PipelineStepSecretsValidator
{
    internal const int MaxSecrets = 32;

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex NamePattern();

    public static void Validate(List<string> errors, PipelineStepDefinition step, string context)
    {
        if (step.Secrets.Count == 0)
            return;
        if (string.IsNullOrWhiteSpace(step.Type))
        {
            errors.Add($"Step '{step.Name}' in {context}: secrets is only valid on a typed step; "
                + "a shell step receives the Vault secrets its own text names.");
            return;
        }
        if (PipelineKnownStepTypes.IsKnown(step.Type) && !PipelineTypedStepSecrets.Applies(step))
            errors.Add($"Step '{step.Name}' in {context}: secrets has no effect on a step of type '{step.Type}'.");
        if (step.Secrets.Count > MaxSecrets)
            errors.Add($"Step '{step.Name}' in {context} declares {step.Secrets.Count} secrets, more than the {MaxSecrets} allowed.");
        foreach (var name in step.Secrets.Where(name => !NamePattern().IsMatch(name)))
            errors.Add($"Step '{step.Name}' in {context}: secrets entry '{name}' is not a valid variable name.");
        foreach (var name in step.Secrets.GroupBy(name => name, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1))
            errors.Add($"Step '{step.Name}' in {context}: secrets lists '{name.Key}' twice.");
    }
}
