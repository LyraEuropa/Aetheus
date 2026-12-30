// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text.RegularExpressions;

namespace Aetheus.Agent.Core.Functions;

/// <summary>
/// Reads what MSBuild says of a build besides its warnings, in English and in French. The console logger ends with a result
/// and a count, on two lines ("Build succeeded.", "    3 Warning(s)"); the terminal logger (<c>--tl:on</c>) writes one line
/// per project, then both on one line ("Build succeeded with 3 warning(s) in 4.1s").
/// </summary>
internal static partial class MsBuildBuildTrace
{
    private const int MatchTimeoutMilliseconds = 1000;

    // The accented letter reaches a log in another encoding as one to three other characters.
    [GeneratedRegex(@"^\s*(?:Build succeeded\.|Build FAILED\.|La g.{1,3}n.{1,3}ration a r.{1,3}ussi\.|.{1,3}CHEC de la build\.)$",
        RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex Result();

    [GeneratedRegex(@"^\s*(?<count>\d+) (?:Warning|Avertissement)\(s\)$", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, MatchTimeoutMilliseconds)]
    private static partial Regex SummaryCount();

    // "Build succeeded in 1.2s", "Build failed with 1 error(s) and 2 warning(s) in 3.4s", "Générer a réussi avec 2 avertissement(s) dans 3,4s".
    [GeneratedRegex(@"^(?:Build (?:succeeded|failed)|G.{1,3}n.{1,3}rer (?:a r.{1,3}ussi|a .{1,3}chou.{1,3}|.{1,3}chec))(?: (?:with|avec) (?:\d+ (?:error|erreur)\(s\))?(?: (?:and|et) )?(?:(?<count>\d+) (?:warning|avertissement)\(s\))?)? (?:in|dans) \d+[.,]\d+ ?s$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, MatchTimeoutMilliseconds)]
    private static partial Regex TerminalResult();

    // "  Demo net11.0 succeeded with 1 warning(s) (2.1s) → bin/Release/net11.0/Demo.dll": indented, with its duration.
    [GeneratedRegex(@"^\s+\S.* (?:succeeded|failed|a r.{1,3}ussi|a .{1,3}chou.{1,3}|.{1,3}chec)(?: (?:with|avec) \d+ .+\(s\))? \(\d+[.,]\d+ ?s\)(?: \S{1,3} \S.*)?$",
        RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex TerminalProject();

    // "  Demo.Core -> /w/src/Demo.Core/bin/Release/net11.0/Demo.Core.dll".
    [GeneratedRegex(@"^\s*\S+ -> \S.*\.(?:dll|exe)$", RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex Output();

    /// <summary>The result line of the console logger. Alone it proves nothing: a script can print the same words.</summary>
    public static bool IsResult(string line) => Result().IsMatch(line);

    /// <summary>The N of the console logger's "N Warning(s)", else null.</summary>
    public static int? ReadSummaryCount(string line)
    {
        var match = SummaryCount().Match(line);
        return match.Success ? Number(match.Groups["count"].Value) : null;
    }

    /// <summary>The number of warnings in the terminal logger's last line, zero when it names none; null for another line.</summary>
    public static int? ReadTerminalResult(string line)
    {
        var match = TerminalResult().Match(line);
        if (!match.Success) return null;
        return match.Groups["count"].Success ? Number(match.Groups["count"].Value) : 0;
    }

    public static bool IsTerminalProject(string line) => TerminalProject().IsMatch(line);

    /// <summary>The line of a project that wrote its assembly.</summary>
    public static bool IsOutput(string line) => Output().IsMatch(line);

    private static int? Number(string digits) =>
        int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
}
