// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.VariableLibraries;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// R-26: the HTTPS origin the production deployment of a project serves its application on, read the way the generic
/// production template builds it (ADR-043): <c>APP_HOST</c> is a formula over the entries of the libraries
/// <c>&lt;slug&gt;.share</c> and <c>&lt;slug&gt;.prod</c> (<c>$(HOST_PREFIX:-)$(APP_SUBDOMAIN:suffix=.)$(DOMAIN)</c>) and
/// the address is <c>https://$(APP_HOST)</c>. These are the values the wizard just wrote (the domain typed in its
/// production panel), so the audience origins and the application deployed agree. Null while the domain is not known:
/// nothing is guessed. R-31: the public back (API) origin is read the same way from <c>API_HOST</c>.
/// </summary>
internal static class PipelineSetupProductionOrigin
{
    private const string AppHostFormula = "$(HOST_PREFIX:-)$(APP_SUBDOMAIN:suffix=.)$(DOMAIN)";
    private const string ApiHostFormula = "$(HOST_PREFIX:-)$(API_SUBDOMAIN:suffix=.)$(DOMAIN)";
    private const int MaxPasses = 4;

    /// <summary>The origin read from the project's libraries; null when the domain is empty or a reference stays unresolved.</summary>
    public static async Task<string?> ReadAsync(
        IVariableLibraryService libraries, string slug, int projectId, CancellationToken ct)
    {
        var values = await libraries.ResolveLibrariesAsync([$"{slug}.share", $"{slug}.prod"], projectId, ct).ConfigureAwait(false);
        return From(values);
    }

    /// <summary>The front origin and the public back origin read from the project's libraries in one resolution.</summary>
    public static async Task<(string? App, string? Api)> ReadBothAsync(
        IVariableLibraryService libraries, string slug, int projectId, CancellationToken ct)
    {
        var values = await libraries.ResolveLibrariesAsync([$"{slug}.share", $"{slug}.prod"], projectId, ct).ConfigureAwait(false);
        return (From(values), ApiFrom(values));
    }

    /// <summary>The origin the entries describe: an explicit <c>APP_HOST</c> wins, else the template's formula.</summary>
    internal static string? From(IReadOnlyDictionary<string, string> entries) => Origin(entries, "APP_HOST", AppHostFormula);

    /// <summary>The public back origin the entries describe: an explicit <c>API_HOST</c> wins, else the template's formula.</summary>
    internal static string? ApiFrom(IReadOnlyDictionary<string, string> entries) => Origin(entries, "API_HOST", ApiHostFormula);

    private static string? Origin(IReadOnlyDictionary<string, string> entries, string hostKey, string formula)
    {
        var lookup = new Dictionary<string, string>(entries, StringComparer.OrdinalIgnoreCase);
        if (!lookup.TryGetValue(hostKey, out var host) || string.IsNullOrWhiteSpace(host))
        {
            if (!lookup.TryGetValue("DOMAIN", out var domain) || string.IsNullOrWhiteSpace(domain)) return null;
            host = formula;
        }

        for (var pass = 0; pass < MaxPasses && host.Contains("$(", StringComparison.Ordinal); pass++)
            host = PipelineCommandBuilder.Substitute(host, lookup, _ => true);
        if (host.Contains("$(", StringComparison.Ordinal)) return null;

        return Uri.TryCreate($"https://{host.Trim()}", UriKind.Absolute, out var uri)
            && uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Host.Contains('.', StringComparison.Ordinal)
            ? uri.GetLeftPart(UriPartial.Authority)
            : null;
    }
}
