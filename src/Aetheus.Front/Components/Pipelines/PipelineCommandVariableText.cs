// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Frozen;

namespace Aetheus.Front.Components.Pipelines;

/// <summary>
/// R-25: the template variables that replace a pipeline's default commands, said in words. The setup summary showed
/// <c>APPLICATION_DEPLOY_PROD_COMMANDS</c> and <c>APPLICATION_CI_COMMANDS</c> raw; the page now says what they are and keeps
/// the raw name for a tooltip, where the user who edits the YAML finds it.
/// </summary>
internal static class PipelineCommandVariableText
{
    private static readonly FrozenSet<string> Known = new[]
    {
        "APPLICATION_CI_COMMANDS",
        "APPLICATION_QUALITY_COMMANDS",
        "APPLICATION_DEPLOY_PROD_COMMANDS"
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>True when <paramref name="name"/> is a command variable this class names in words.</summary>
    public static bool IsKnown(string? name) => name is not null && Known.Contains(name);

    /// <summary>The label of a list item ("Commandes du déploiement en production"), or the name itself when unknown.</summary>
    public static string Label(IStringLocalizer<AppStrings> localizer, string name)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        return IsKnown(name) ? localizer["PipelineCommandVariable_" + name].Value : name;
    }

    /// <summary>The same inside a sentence ("les commandes du déploiement en production"), or the name itself when unknown.</summary>
    public static string Inline(IStringLocalizer<AppStrings> localizer, string name)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        return IsKnown(name) ? localizer["PipelineCommandVariableInline_" + name].Value : name;
    }
}
