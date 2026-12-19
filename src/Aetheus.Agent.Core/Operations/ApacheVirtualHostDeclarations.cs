// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;

namespace Aetheus.Agent.Core.Operations;

/// <summary>
/// P8c: the host names a site file answers, port by port: every <c>ServerName</c> and <c>ServerAlias</c> of each
/// <c>&lt;VirtualHost&gt;</c> block, with the ports of the block's addresses. A read of the text only, so the
/// configuration-set step can tell, before it writes, a file Apache would hide behind another one or a virtual host it
/// would drop. An address without a port (<c>&lt;VirtualHost *&gt;</c>) declares the wildcard port <c>*</c>.
/// </summary>
internal static partial class ApacheVirtualHostDeclarations
{
    private static readonly char[] Separators = [' ', '\t'];

    internal static IReadOnlyList<ApacheVirtualHostDeclaration> Parse(string content)
    {
        var declarations = new List<ApacheVirtualHostDeclaration>();
        string[]? ports = null;
        foreach (var raw in content.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (OpeningTag().Match(line) is { Success: true } opening)
            {
                ports = [.. opening.Groups[1].Value
                    .Split(Separators, StringSplitOptions.RemoveEmptyEntries)
                    .Select(PortOf)
                    .Distinct(StringComparer.Ordinal)];
                continue;
            }
            if (ClosingTag().IsMatch(line))
            {
                ports = null;
                continue;
            }
            if (ports is null || NameDirective().Match(line) is not { Success: true } directive) continue;
            foreach (var name in directive.Groups[2].Value.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
                foreach (var port in ports)
                    declarations.Add(new ApacheVirtualHostDeclaration(port, HostOf(name)));
        }
        return declarations;
    }

    private static string PortOf(string address)
    {
        var colon = address.LastIndexOf(':');
        return colon >= 0 && colon < address.Length - 1 && address[(colon + 1)..].All(char.IsAsciiDigit)
            ? address[(colon + 1)..]
            : ApacheVirtualHostDeclaration.AnyPort;
    }

    // "https://shop.example.test:443" and "shop.example.test:443" both name shop.example.test.
    private static string HostOf(string name)
    {
        var scheme = name.IndexOf("://", StringComparison.Ordinal);
        var host = scheme >= 0 ? name[(scheme + 3)..] : name;
        var colon = host.LastIndexOf(':');
        if (colon > 0 && host[(colon + 1)..].All(char.IsAsciiDigit)) host = host[..colon];
        return host.ToLowerInvariant();
    }

    [GeneratedRegex(@"^<VirtualHost\s+([^>]*)>", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex OpeningTag();

    [GeneratedRegex(@"^</VirtualHost\s*>", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ClosingTag();

    [GeneratedRegex(@"^(ServerName|ServerAlias)\s+(.+)$", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NameDirective();
}
