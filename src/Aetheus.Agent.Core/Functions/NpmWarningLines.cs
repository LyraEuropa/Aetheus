// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;

namespace Aetheus.Agent.Core.Functions;

/// <summary>
/// Reads npm's warnings, which have no file or line: <c>npm warn deprecated glob@7.2.3: message</c>,
/// <c>npm warn EBADENGINE Unsupported engine {</c> followed by indented lines, <c>npm warn message</c>. The lines npm
/// writes in a row about one problem are one warning: a new one starts with a code that differs from the previous line's,
/// with every <c>deprecated</c> package, or with an unindented line of the same code.
/// </summary>
internal sealed partial class NpmWarningLines
{
    internal const string Tool = "npm";

    private const int MatchTimeoutMilliseconds = 1000;

    private readonly List<(string Code, string Message)> _warnings = [];
    private string? _openCode;

    [GeneratedRegex(@"^npm (?:warn|WARN) (?:(?<code>deprecated|E[A-Z0-9]{3,})(?: |$))?(?<message>.*)$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, MatchTimeoutMilliseconds)]
    private static partial Regex Warning();

    // "added 212 packages in 4s", "up to date, audited 3 packages in 1s": npm installed or checked the dependencies.
    [GeneratedRegex(@"^(?:(?:added|removed|changed) \d+ packages?\b|up to date\b)", RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex InstallTrace();

    public bool Ran { get; private set; }

    public IEnumerable<BuildWarning> Warnings =>
        _warnings.Select(warning => new BuildWarning(Tool, warning.Code, null, null, warning.Message.Trim()));

    /// <summary>Takes one line of the log; true when it is one of npm's warnings.</summary>
    public bool Read(string line)
    {
        var match = Warning().Match(line);
        if (!match.Success)
        {
            _openCode = null;
            Ran |= InstallTrace().IsMatch(line);
            return false;
        }

        Ran = true;
        var code = match.Groups["code"].Success ? "npm-" + match.Groups["code"].Value.ToLowerInvariant() : "npm-warn";
        var message = match.Groups["message"].Value;
        if (_openCode is not null && Continues(code, message))
        {
            var (openCode, text) = _warnings[^1];
            _warnings[^1] = (openCode, $"{text} {message.Trim()}");
            return true;
        }
        _warnings.Add((code, message));
        _openCode = code;
        return true;
    }

    private bool Continues(string code, string message) => code switch
    {
        "npm-deprecated" => false,
        "npm-warn" => true,
        _ => code == _openCode && (message.Length == 0 || char.IsWhiteSpace(message[0]) || message[0] == '}')
    };
}
