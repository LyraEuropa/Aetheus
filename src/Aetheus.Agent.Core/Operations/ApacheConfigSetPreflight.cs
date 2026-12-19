// SPDX-License-Identifier: EUPL-1.2
using System.Text;
using Declaration = Aetheus.Agent.Core.Operations.ApacheVirtualHostDeclaration;

namespace Aetheus.Agent.Core.Operations;

/// <summary>
/// P8c: what a configuration set must not do, checked before anything of the host changes (no module, no file, no
/// reload). Apache accepts each of these and its configuration test passes, so only this check can stop them:
/// <list type="bullet">
/// <item>replacing a <c>sites-available</c> file or <c>sites-enabled</c> entry another account owns: the sites
/// directories are sticky, the agent cannot rename over it, and the write would fail half-way;</item>
/// <item>a file of the set answering a name another enabled site already answers on the same port, when that site sorts
/// before it: Apache serves the first file in alphabetical order and would silently ignore the set's (when the set's
/// file sorts first it takes the name over, the way <c>APACHE_SITE_NAME</c> replaces a hand-written site, and the step
/// only warns that the other site is now ignored);</item>
/// <item>replacing a file that also serves one of the set's names on a port nothing serves after the set (the HTTP step
/// replacing a hand-written file whose HTTPS virtual host lived beside its HTTP one): the reload would drop that
/// site until a later step serves it again, and for good when that step fails.</item>
/// </list>
/// </summary>
/// <param name="readOwners">The owner of each existing path (the link itself, never its target); a path missing from
/// the answer is one whose owner could not be read.</param>
/// <param name="agentUser">The account the agent runs as.</param>
internal sealed class ApacheConfigSetPreflight(
    string sitesAvailablePath,
    string sitesEnabledPath,
    Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyDictionary<string, string>>> readOwners,
    string agentUser)
{
    private const string Remedy = "Nothing on the host was changed.";

    /// <summary>The reason the set must not be applied, or null when it may.</summary>
    internal async Task<string?> FindRefusalAsync(
        IReadOnlyDictionary<string, byte[]> files, Func<string, TaskLogLevel, Task> onOutput, CancellationToken ct)
    {
        var owner = await FindForeignOwnerAsync(files.Keys, ct).ConfigureAwait(false);
        if (owner is not null) return owner;

        var incoming = files.ToDictionary(
            file => file.Key, file => ApacheVirtualHostDeclarations.Parse(Encoding.UTF8.GetString(file.Value)),
            StringComparer.Ordinal);
        var others = await ReadOtherEnabledSitesAsync(files, onOutput, ct).ConfigureAwait(false);

        var shadowed = FindShadowedName(incoming, others);
        if (shadowed is not null) return shadowed;

        var dropped = await FindDroppedVirtualHostAsync(incoming, others, ct).ConfigureAwait(false);
        if (dropped is not null) return dropped;

        foreach (var takeover in FindTakenOverNames(incoming, others))
            await onOutput(takeover, TaskLogLevel.Warning).ConfigureAwait(false);
        return null;
    }

    private async Task<string?> FindForeignOwnerAsync(IEnumerable<string> names, CancellationToken ct)
    {
        var paths = new List<string>();
        foreach (var name in names)
        {
            var available = Path.Combine(sitesAvailablePath, name);
            var enabled = Path.Combine(sitesEnabledPath, name);
            if (Exists(available)) paths.Add(available);
            if (Exists(enabled)) paths.Add(enabled);
        }
        if (paths.Count == 0) return null;

        var owners = await readOwners(paths, ct).ConfigureAwait(false);
        foreach (var path in paths)
        {
            if (!owners.TryGetValue(path, out var owner))
                return $"The owner of {path} could not be read, so the agent cannot tell whether it may replace it. {Remedy}";
            if (!string.Equals(owner, agentUser, StringComparison.Ordinal))
                return $"{path} belongs to {owner}, not to the agent's account {agentUser}: the agent cannot replace it "
                    + $"(the Apache sites directories only let an account replace its own entries). {Remedy} Either set "
                    + "APACHE_SITE_NAME (or APACHE_API_SITE_NAME) so the project writes a file of its own, once the site of "
                    + $"{path} is disabled on the server (see docs/contracts/deployment.md), or have an operator give the "
                    + $"file to {agentUser}.";
        }
        return null;
    }

    // Every enabled site Apache loads (sites-enabled/*.conf) that the set does not replace, with what it answers. A file
    // the agent may not read cannot be checked: it is said, and the configuration test stays the judge.
    private async Task<Dictionary<string, IReadOnlyList<Declaration>>> ReadOtherEnabledSitesAsync(
        IReadOnlyDictionary<string, byte[]> files, Func<string, TaskLogLevel, Task> onOutput, CancellationToken ct)
    {
        var others = new Dictionary<string, IReadOnlyList<Declaration>>(StringComparer.Ordinal);
        foreach (var entry in Directory.EnumerateFileSystemEntries(sitesEnabledPath, "*.conf").Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(entry);
            if (files.ContainsKey(name)) continue;
            try
            {
                others[name] = ApacheVirtualHostDeclarations.Parse(
                    await File.ReadAllTextAsync(entry, ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await onOutput($"Could not read the enabled site {name} to compare its ServerName with the set's: {ex.Message}",
                    TaskLogLevel.Warning).ConfigureAwait(false);
            }
        }
        return others;
    }

    private static string? FindShadowedName(
        Dictionary<string, IReadOnlyList<Declaration>> incoming, Dictionary<string, IReadOnlyList<Declaration>> others)
    {
        foreach (var (file, declarations) in incoming.OrderBy(file => file.Key, StringComparer.Ordinal))
            foreach (var declaration in declarations)
                foreach (var (other, otherDeclarations) in others)
                {
                    if (string.CompareOrdinal(other, file) > 0 || !otherDeclarations.Any(declaration.Overlaps)) continue;
                    return $"The enabled site {other} already declares ServerName {declaration.Name} on port {declaration.Port}, "
                        + $"as does {file} of this configuration set: Apache would answer {declaration.Name} with {other} only, "
                        + $"the first in alphabetical order, and silently ignore {file}. {Remedy} Disable {other} on the server "
                        + "(from its Apache page, or by an operator when the agent does not own it), or set APACHE_SITE_NAME (or "
                        + "APACHE_API_SITE_NAME) to a name that sorts before it so the project's file answers first "
                        + "(see docs/contracts/deployment.md).";
                }
        return null;
    }

    // The set's file sorts first: it answers the name from the reload on and the other site's virtual host is ignored,
    // which is what a project moving off a hand-written site wants; said, so the old site is not mistaken for live.
    private static IEnumerable<string> FindTakenOverNames(
        Dictionary<string, IReadOnlyList<Declaration>> incoming, Dictionary<string, IReadOnlyList<Declaration>> others) =>
        incoming.OrderBy(file => file.Key, StringComparer.Ordinal)
            .SelectMany(file => file.Value.SelectMany(declaration => others
                .Where(other => string.CompareOrdinal(other.Key, file.Key) > 0 && other.Value.Any(declaration.Overlaps))
                .Select(other => $"{file.Key} of this configuration set sorts before the enabled site {other.Key}, which also "
                    + $"declares ServerName {declaration.Name} on port {declaration.Port}: from the reload on Apache answers "
                    + $"{declaration.Name} with {file.Key} and ignores that virtual host of {other.Key}. Disable {other.Key} on "
                    + "the server once the deployment is checked (see docs/contracts/deployment.md).")))
            .Distinct(StringComparer.Ordinal);

    private async Task<string?> FindDroppedVirtualHostAsync(
        Dictionary<string, IReadOnlyList<Declaration>> incoming,
        Dictionary<string, IReadOnlyList<Declaration>> others,
        CancellationToken ct)
    {
        var served = incoming.Values.SelectMany(declarations => declarations)
            .Concat(others.Values.SelectMany(declarations => declarations))
            .ToList();
        var names = incoming.Values.SelectMany(declarations => declarations)
            .Select(declaration => declaration.Name)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var file in incoming.Keys.Order(StringComparer.Ordinal))
        {
            var available = Path.Combine(sitesAvailablePath, file);
            if (!File.Exists(available)) continue;
            var current = ApacheVirtualHostDeclarations.Parse(await File.ReadAllTextAsync(available, ct).ConfigureAwait(false));
            foreach (var dropped in current.Where(declaration =>
                         declaration.Port != Declaration.AnyPort
                         && names.Contains(declaration.Name)
                         && !served.Any(declaration.Overlaps)))
            {
                return $"{available} also serves {dropped.Name} on port {dropped.Port}, which this configuration set does not "
                    + $"serve: replacing the file would take {dropped.Name}:{dropped.Port} down at the reload, until a later "
                    + "step serves it again (the HTTPS virtual hosts are applied after the certificates), and for good if "
                    + $"that step fails. {Remedy} Move that virtual host to a file of its own (for example "
                    + $"{Path.GetFileNameWithoutExtension(file)}-ssl.conf, the file the HTTPS step writes) or disable the "
                    + "site on the server, then run the deployment again.";
            }
        }
        return null;
    }

    private static bool Exists(string path) =>
        File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;
}
