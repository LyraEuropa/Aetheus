// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Pipelines;

/// <summary>The umbrella pipeline of a project, the one that runs everything and extends <c>application-candidate</c>. Its name
/// says whether what it builds can go online: <c>&lt;prefix&gt;-candidate</c>, or <c>&lt;prefix&gt;-validation</c> for packages
/// and projects never put online (user decision 2026-12-29). A project may have one of each.</summary>
public static class UmbrellaPipelines
{
    /// <summary>The name suffix, without its dash, of an umbrella whose releases can be put online.</summary>
    public const string CandidateRole = "candidate";

    /// <summary>The name suffix, without its dash, of an umbrella whose releases are never put online.</summary>
    public const string ValidationRole = "validation";

    /// <summary>Named as an umbrella never put online: nothing deploys what it builds.</summary>
    public static bool IsValidation(string? pipelineName) => IsNamed(pipelineName, ValidationRole);

    /// <summary>The umbrellas among a project's pipelines, the candidates first, then the validations. Of each of the two kinds:
    /// the pipelines extending the template, else those with no template whose name says the kind. By id inside a kind, so the
    /// answer never depends on the order of the list given.</summary>
    public static IReadOnlyList<T> Among<T>(
        IEnumerable<T> pipelines, Func<T, int> id, Func<T, string> name, Func<T, string?> templateReferenceName)
    {
        var ordered = pipelines.OrderBy(id).ToList();
        var extending = ordered.Where(pipeline => DeliveryTemplateNames.Is(templateReferenceName(pipeline), DeliveryTemplateNames.Candidate)).ToList();
        var untemplated = ordered.Where(pipeline => string.IsNullOrWhiteSpace(templateReferenceName(pipeline))).ToList();

        var candidates = extending.Where(pipeline => !IsValidation(name(pipeline))).ToList();
        if (candidates.Count == 0) candidates = [.. untemplated.Where(pipeline => IsNamed(name(pipeline), CandidateRole))];
        var validations = extending.Where(pipeline => IsValidation(name(pipeline))).ToList();
        if (validations.Count == 0) validations = [.. untemplated.Where(pipeline => IsValidation(name(pipeline)))];

        return [.. candidates, .. validations];
    }

    private static bool IsNamed(string? pipelineName, string role) =>
        pipelineName?.EndsWith("-" + role, StringComparison.OrdinalIgnoreCase) == true;
}
