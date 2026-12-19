// SPDX-License-Identifier: EUPL-1.2
using System.Text;
using System.Text.RegularExpressions;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Renders a versioned environment sample (<c>KEY=VALUE</c> lines whose values carry <c>#{NAME}#</c>
/// placeholders, never a secret) into the dotenv file a Compose run reads with <c>--env-file</c>
/// (ADR-057). Every value is written in double quotes with <c>\</c>, <c>"</c> and <c>$</c> escaped, so
/// a generated password, a URL or a value with spaces reaches Compose exactly as stored. Comments and
/// blank lines pass through; a placeholder with no value, a malformed line, a line break inside a value
/// or a left-over <c>#{</c> fails the rendering instead of producing a file that would start the
/// application with an empty setting. Two things render empty when they have no value, and nothing else does: a
/// mail server setting (<c>SMTP_*</c>, <see cref="ProductionVariableClassifier.IsMailServerSetting"/>), because every
/// application runs without a mail server (recette R-64), and a placeholder the sample itself marks optional with a
/// question mark, <c>#{NAME?}#</c> (for example an external API key the application copes with missing). An unmarked
/// placeholder stays required, so a typo in the name of a required secret still fails; a marked one that is absent or
/// empty renders empty and is reported by name in <see cref="PipelineEnvRendering.EmptyOptionalNames"/>, never by value.
/// </summary>
internal static class PipelineEnvTemplateRenderer
{
    private const int MaxRenderedLength = 256 * 1024;
    private static readonly Regex TokenRegex = new(
        @"#\{([A-Za-z_][A-Za-z0-9_.-]*)(\?)?\}#",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));
    private static readonly Regex KeyRegex = new(
        @"^[A-Za-z_][A-Za-z0-9_]*$",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>Every variable name the sample mentions, required or optional, in order of appearance, without
    /// duplicates (the staleness check compares the names of two samples).</summary>
    public static IReadOnlyList<string> ReferencedNames(string template) =>
        Placeholders(template).Select(placeholder => placeholder.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The names the sample requires: every name used by at least one unmarked <c>#{NAME}#</c>. These are the
    /// names a launch must be able to resolve (an undefined or empty one stops the deployment).</summary>
    public static IReadOnlyList<string> RequiredNames(string template) =>
        Placeholders(template).Where(placeholder => !placeholder.Optional).Select(placeholder => placeholder.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The names the sample marks optional (<c>#{NAME?}#</c>) and never requires elsewhere: they may render
    /// empty.</summary>
    public static IReadOnlyList<string> OptionalNames(string template)
    {
        var required = RequiredNames(template).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Placeholders(template)
            .Where(placeholder => placeholder.Optional && !required.Contains(placeholder.Name))
            .Select(placeholder => placeholder.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<(string Name, bool Optional)> Placeholders(string template)
    {
        ArgumentNullException.ThrowIfNull(template);
        return template.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Where(line => !IsCommentOrBlank(line))
            .SelectMany(line => TokenRegex.Matches(line).Select(match => (match.Groups[1].Value, match.Groups[2].Success)));
    }

    /// <summary>The variable names the sample sets (the key before <c>=</c> on each line that is neither a comment nor
    /// blank), in order of appearance, without duplicates. Env keys are case-sensitive, so the comparison is ordinal. A
    /// line that is not <c>KEY=VALUE</c> is skipped here: <see cref="Render"/> refuses it.</summary>
    public static IReadOnlyList<string> DeclaredKeys(string template)
    {
        ArgumentNullException.ThrowIfNull(template);
        return template.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Where(line => !IsCommentOrBlank(line))
            .Select(line => line.IndexOf('=', StringComparison.Ordinal) is var separator and > 0
                ? line[..separator].Trim() : string.Empty)
            .Where(key => KeyRegex.IsMatch(key))
            .Distinct(StringComparer.Ordinal).ToList();
    }

    private static bool IsCommentOrBlank(string line) => line.Trim().Length == 0 || line.TrimStart().StartsWith('#');

    public static string Render(string template, IReadOnlyDictionary<string, string> variables) =>
        RenderWithReport(template, variables).Content;

    /// <summary>Renders like <see cref="Render"/> and also names the optional placeholders that rendered empty.</summary>
    public static PipelineEnvRendering RenderWithReport(string template, IReadOnlyDictionary<string, string> variables)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(variables);

        // R-68: every variable the sample cannot get is collected over the whole file and reported together, so
        // fixing a deployment never takes one attempt per missing variable.
        var undefined = new List<string>();
        var empty = new List<string>();
        var forbidden = new List<string>();
        var emptyOptional = new List<string>();
        var output = new StringBuilder();
        foreach (var rawLine in template.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = rawLine.TrimEnd();
            if (IsCommentOrBlank(line))
            {
                output.Append(line).Append('\n');
                continue;
            }

            var separator = line.IndexOf('=', StringComparison.Ordinal);
            var key = separator > 0 ? line[..separator].Trim() : string.Empty;
            if (!KeyRegex.IsMatch(key))
                throw new BadRequestException(
                    "Environment template line is not KEY=VALUE with a variable name as key.");

            var lineHasProblem = false;
            var value = TokenRegex.Replace(line[(separator + 1)..], match =>
            {
                var name = match.Groups[1].Value;
                if (variables.TryGetValue(name, out var resolved) && resolved.Length > 0
                    && resolved.IndexOfAny(['\r', '\n', '\0']) < 0)
                    return resolved;
                // The sample marked it optional (#{NAME?}#): absent or empty renders empty and is reported by name. A value
                // that is present but forbidden (line break, NUL) is still refused below, so the marker never hides one.
                if (match.Groups[2].Success && string.IsNullOrEmpty(resolved))
                {
                    AddOnce(emptyOptional, name);
                    return string.Empty;
                }
                // Recette R-64: a mail server setting may stay unset; the deployment goes on, the application runs without it.
                if (string.IsNullOrEmpty(resolved) && ProductionVariableClassifier.IsMailServerSetting(name))
                    return string.Empty;
                lineHasProblem = true;
                AddOnce(!variables.ContainsKey(name) ? undefined : resolved!.Length == 0 ? empty : forbidden, name);
                return match.Value;
            });
            if (lineHasProblem) continue;
            if (value.Contains("#{", StringComparison.Ordinal))
                throw new BadRequestException(
                    $"Environment template line '{key}' contains an invalid or unresolved token.");

            output.Append(key).Append("=\"")
                .Append(value.Replace("\\", "\\\\", StringComparison.Ordinal)
                    .Replace("\"", "\\\"", StringComparison.Ordinal)
                    .Replace("$", "\\$", StringComparison.Ordinal))
                .Append("\"\n");
        }

        if (undefined.Count + empty.Count + forbidden.Count > 0)
            throw new BadRequestException(DescribeMissing(undefined, empty, forbidden));

        // The split leaves one empty element after a final line break; one line break ends the file.
        var rendered = output.ToString().TrimEnd('\n') + "\n";
        if (rendered.Length > MaxRenderedLength)
            throw new BadRequestException(
                $"Rendered environment file exceeds the {MaxRenderedLength} character safety limit.");
        return new PipelineEnvRendering(rendered, emptyOptional);
    }

    private static void AddOnce(List<string> names, string name)
    {
        if (!names.Contains(name, StringComparer.OrdinalIgnoreCase)) names.Add(name);
    }

    private static string Quote(IEnumerable<string> names) => string.Join(", ", names.Select(name => $"'{name}'"));

    /// <summary>One sentence for every variable the sample could not get, each named, with where to define it.</summary>
    private static string DescribeMissing(List<string> undefined, List<string> empty, List<string> forbidden)
    {
        var parts = new List<string>();
        if (undefined.Count > 0)
            parts.Add($"Environment template variable(s) not defined: {Quote(undefined)}. Define each one in a variable "
                + "library or a vault of the project, or in an environment its pipeline reads.");
        if (empty.Count > 0)
            parts.Add($"Environment template variable(s) empty: {Quote(empty)}. Give each a value in the variable "
                + "library or the vault that holds it.");
        if (forbidden.Count > 0)
            parts.Add($"Environment template variable(s) with a forbidden line break or NUL byte: {Quote(forbidden)}.");
        return string.Join(" ", parts);
    }
}

/// <summary>An environment sample rendered: the dotenv file and the optional placeholders that had no value.</summary>
/// <param name="Content">The rendered dotenv file.</param>
/// <param name="EmptyOptionalNames">Names (never values) of the <c>#{NAME?}#</c> placeholders rendered empty, in order of appearance.</param>
internal sealed record PipelineEnvRendering(string Content, IReadOnlyList<string> EmptyOptionalNames);
