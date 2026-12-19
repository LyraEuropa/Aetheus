// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Recette R-24: a deployment (deploy-prod) or a fast release the setup wizard generated before 2026-11-22 declares the template's
/// <c>deployServer</c> parameter again in its own YAML, as a choice among the project's servers with the production server as
/// default. That YAML is committed to the project's source repository, which may be public, so the wizard no longer writes it
/// (the server is recorded in the library <c>&lt;slug&gt;.prod</c>, <see cref="PipelineProductionServerDefault.LibraryEntryKey"/>).
/// This takes that declaration out of an older definition, as the wizard would write it today. Only the form the wizard wrote is
/// taken out: a declaration that holds a key the wizard never wrote was edited by hand, and is kept, with the reason.
/// </summary>
internal static class PipelineSetupReconcileServerChoice
{
    private const string ParametersKey = "parameters";

    /// <summary>The keys of the declaration the wizard wrote (PipelineSetupYamlBuilder before 793d1175a).</summary>
    private static readonly HashSet<string> WizardKeys = new(StringComparer.Ordinal)
    {
        "name", "display_name", "display_name_fr", "description", "description_fr", "type", "required", "allowed_values", "default"
    };

    /// <summary>Takes the <c>deployServer</c> declaration out of <paramref name="text"/> and out of the expected tree
    /// <paramref name="document"/>, and adds the change, whose value is the server the declaration named (its default, else its
    /// only allowed value, else none). Nothing is done when the YAML declares no such parameter. Returns the reason when the
    /// declaration is not the wizard's own or is written in a layout the editor does not keep.</summary>
    public static string? Remove(RootMappingText text, Dictionary<object, object?> document, List<PipelineSetupReconcileChangeDto> changes)
    {
        if (!document.TryGetValue(ParametersKey, out var value) || value is null)
        {
            return null;
        }

        if (value is not List<object?> parameters)
        {
            return "The value of 'parameters' is not a list.";
        }

        var indexes = parameters
            .Select((parameter, index) => (parameter, index))
            .Where(entry => entry.parameter is IDictionary<object, object?> map && IsDeployServer(map))
            .Select(entry => entry.index)
            .ToList();
        if (indexes.Count == 0)
        {
            return null;
        }

        if (indexes.Count > 1)
        {
            return $"The parameter '{PipelineProductionServerDefault.ParameterName}' is declared more than once.";
        }

        var index = indexes[0];
        var declaration = (IDictionary<object, object?>)parameters[index]!;
        if (declaration.Keys.Select(key => key.ToString() ?? string.Empty).FirstOrDefault(key => !WizardKeys.Contains(key)) is { } foreign)
        {
            return $"The parameter '{PipelineProductionServerDefault.ParameterName}' was edited by hand (key '{foreign}'), so it is kept as it is.";
        }

        if (text.RemoveListItem(ParametersKey, index) is { } error)
        {
            return error;
        }

        parameters.RemoveAt(index);
        if (parameters.Count == 0)
        {
            document.Remove(ParametersKey);
        }

        changes.Add(new PipelineSetupReconcileChangeDto
        {
            Kind = PipelineSetupReconcileChangeKind.RemoveServerChoice,
            Name = PipelineProductionServerDefault.ParameterName,
            Value = FormerServer(declaration)
        });
        return null;
    }

    private static bool IsDeployServer(IDictionary<object, object?> parameter) =>
        parameter.TryGetValue("name", out var name)
        && string.Equals(name?.ToString()?.Trim(), PipelineProductionServerDefault.ParameterName, StringComparison.Ordinal);

    private static string? FormerServer(IDictionary<object, object?> declaration)
    {
        if (declaration.TryGetValue("default", out var chosen) && chosen?.ToString()?.Trim() is { Length: > 0 } server)
        {
            return server;
        }

        return declaration.TryGetValue("allowed_values", out var allowed) && allowed is List<object?> { Count: 1 } only
            && only[0]?.ToString()?.Trim() is { Length: > 0 } single
            ? single
            : null;
    }
}
