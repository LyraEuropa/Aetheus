// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>A service of a Compose file that runs on the host's network stack. <see cref="Variable"/> names the variable that
/// chooses the mode when the file writes <c>network_mode: ${NAME:-host}</c> (or <c>${NAME-host}</c>); null when the file writes
/// <c>network_mode: host</c> and nothing can change it.</summary>
internal sealed record ComposeHostNetworkService(string Service, string? Variable);

/// <summary>
/// Finds the services of a Compose file that use the host network. Such a service publishes its ports on the host itself, so
/// a second deployment of the same application on the same server (a QA stack beside production) fights for them. The wizard
/// warns about every one, and proposes the variable that chooses the mode when the file has one (2026-11-22).
/// </summary>
internal static partial class ComposeHostNetworkReader
{
    /// <summary>The value a non-production deployment gives the variable: the service then gets its own network.</summary>
    internal const string IsolatedMode = "bridge";

    private const int MaxServices = 200;

    [GeneratedRegex(@"\A\$\{(?<name>[A-Za-z_][A-Za-z0-9_]*):?-host\}\z", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex HostByDefault();

    public static IReadOnlyList<ComposeHostNetworkService> Find(string compose)
    {
        ArgumentNullException.ThrowIfNull(compose);
        if (ReadServices(compose) is not { } services) return [];

        var found = new List<ComposeHostNetworkService>();
        foreach (var (key, value) in services.Children.Take(MaxServices))
        {
            if (key is not YamlScalarNode { Value: { Length: > 0 } service } || value is not YamlMappingNode definition) continue;
            if (!definition.Children.TryGetValue(new YamlScalarNode("network_mode"), out var mode)
                || mode is not YamlScalarNode { Value: { } text })
                continue;
            var trimmed = text.Trim();
            if (string.Equals(trimmed, "host", StringComparison.Ordinal))
                found.Add(new ComposeHostNetworkService(service, null));
            else if (HostByDefault().Match(trimmed) is { Success: true } match)
                found.Add(new ComposeHostNetworkService(service, match.Groups["name"].Value));
        }
        return found;
    }

    /// <summary>The <c>services</c> mapping of the file; null when the file is not YAML a reading can use (the analysis of its
    /// variables still goes on, only this warning is left out).</summary>
    private static YamlMappingNode? ReadServices(string compose)
    {
        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(compose));
        }
        catch (YamlException)
        {
            return null;
        }

        return stream.Documents.Count > 0
            && stream.Documents[0].RootNode is YamlMappingNode root
            && root.Children.TryGetValue(new YamlScalarNode("services"), out var services)
            ? services as YamlMappingNode
            : null;
    }
}
