// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text.RegularExpressions;

namespace Aetheus.Agent.Core.Functions;

/// <summary>
/// Reads one line of MSBuild's console output: a warning in the canonical format every task writes (csc, Razor, NuGet, the
/// .NET SDK: <c>origin(line,column): warning CODE: message [project]</c>).
///
/// The word "warning" alone is not enough: a line counts when its origin is a position in a file, a project file or one of
/// MSBuild's own names, or when it ends with the project that raised it. A sentence of a test or a script does not.
/// A code is any word (<c>EnableGenerateDocumentationFile</c>, not only <c>CS0168</c>); one that could be a word of a sentence
/// ("Step(2): warning sign: ...") needs more than a position: a project, or a name of MSBuild's own.
/// </summary>
internal static partial class MsBuildWarningLine
{
    internal const string Tool = "MSBuild";

    /// <summary>The code of a warning written without one (<c>&lt;Warning Text="..." /&gt;</c>).</summary>
    private const string NoCode = "MSBUILD-WARNING";

    private const int MatchTimeoutMilliseconds = 1000;

    [GeneratedRegex(
        @"^(?<origin>.*?\S)(?:\((?<line>\d+)(?:[,-]\d+)*\))?\s*:\s+(?:[A-Za-z]+ )?warning(?:\s+(?<code>[^\s:]+))?\s*:\s*(?<message>.*)$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, MatchTimeoutMilliseconds)]
    private static partial Regex Warning();

    [GeneratedRegex(@"\s+\[(?<project>[^\[\]]+\.(?:[a-z]+proj|slnx?|slnf)(?:\.metaproj)?)(?:::[^\[\]]*)?\]$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, MatchTimeoutMilliseconds)]
    private static partial Regex ProjectSuffix();

    [GeneratedRegex(@"\.(?:[a-z]+proj|slnx?|slnf|props|targets)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, MatchTimeoutMilliseconds)]
    private static partial Regex ProjectFile();

    // CS0168, EnableGenerateDocumentationFile, my-rule, MY.RULE: a digit, a capital inside the word, or a separator.
    [GeneratedRegex(@"\d|\p{L}\p{Lu}|\w[-_.]\w", RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex Identifier();

    private static readonly HashSet<string> s_ownOrigins =
        new(StringComparer.OrdinalIgnoreCase) { "MSBUILD", "CSC", "VBC", "EXEC", "NUGET", "ILLINK", "ILC", "SGEN" };

    internal sealed record Parsed(string Origin, string? Project, string Code, int? Line, string Message);

    public static Parsed? Parse(string line)
    {
        // Cheap refusal first: a CI log holds thousands of lines and few warnings.
        if (!line.Contains("warning", StringComparison.Ordinal)) return null;
        var match = Warning().Match(line);
        if (!match.Success) return null;

        var origin = match.Groups["origin"].Value.Trim();
        var message = match.Groups["message"].Value.TrimEnd();
        string? project = null;
        var suffix = ProjectSuffix().Match(message);
        if (suffix.Success)
        {
            project = suffix.Groups["project"].Value;
            message = message[..suffix.Index].TrimEnd();
        }
        var positioned = match.Groups["line"].Success;
        var code = match.Groups["code"].Success ? match.Groups["code"].Value : NoCode;
        if (project is null && !s_ownOrigins.Contains(origin) && !ProjectFile().IsMatch(origin)
            && !(positioned && Identifier().IsMatch(code)))
            return null;

        return new Parsed(
            origin,
            project,
            code,
            positioned && int.TryParse(match.Groups["line"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
                ? number
                : null,
            message);
    }

    public static bool IsOwnOrigin(string origin) => s_ownOrigins.Contains(origin);
}
