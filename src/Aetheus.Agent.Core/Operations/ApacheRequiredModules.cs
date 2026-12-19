// SPDX-License-Identifier: EUPL-1.2
using System.Text;
using System.Text.RegularExpressions;

namespace Aetheus.Agent.Core.Operations;

/// <summary>
/// The Apache modules a configuration set needs that a Debian Apache does not load by default, read from its
/// directives. A server installed before the generic virtual hosts forwarded the WebSocket upgrade has no
/// mod_proxy_wstunnel: the <c>apache-config</c> step enables what is missing before it writes the set, instead of
/// letting the configuration test (mod_rewrite, mod_setenvif) or the first upgrade request (mod_proxy_wstunnel) fail.
/// A closed list: the step never enables a module no directive of the set names.
/// </summary>
internal static partial class ApacheRequiredModules
{
    private static readonly (string Module, Regex Directive)[] Rules =
    [
        ("rewrite", RewriteDirective()),
        ("proxy_wstunnel", WebSocketUpstream()),
        ("setenvif", SetEnvIfDirective())
    ];

    /// <summary>The modules the files need, in a fixed order; comment lines are ignored.</summary>
    internal static IReadOnlyList<string> For(IEnumerable<byte[]> files)
    {
        var directives = string.Join('\n', files
            .SelectMany(file => Encoding.UTF8.GetString(file).ReplaceLineEndings("\n").Split('\n'))
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#')));
        return [.. Rules.Where(rule => rule.Directive.IsMatch(directives)).Select(rule => rule.Module)];
    }

    [GeneratedRegex(@"^Rewrite(Engine|Cond|Rule)\b", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex RewriteDirective();

    [GeneratedRegex(@"^(RewriteRule|ProxyPass(Match)?)\b.*\bwss?://", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex WebSocketUpstream();

    [GeneratedRegex(@"^(SetEnvIf|SetEnvIfNoCase|SetEnvIfExpr|BrowserMatch|BrowserMatchNoCase)\b", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex SetEnvIfDirective();
}
