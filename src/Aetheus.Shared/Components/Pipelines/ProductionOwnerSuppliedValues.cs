// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Pipelines;

/// <summary>
/// R-25 (prod, 2026-11-22): the values of the production deployment that only their owner can supply, so neither the production
/// setup nor its « Générer » button ever invents one. A random string is not a Web Push key pair (<c>WEBPUSH_*</c>, <c>VAPID_*</c>:
/// a public and a private key that belong together), nor the key of an external service (<c>*_API_KEY</c>), nor the administrator's
/// or the mail server's password, nor a secret a third party hands the project.
/// </summary>
public static class ProductionOwnerSuppliedValues
{
    private static readonly string[] Prefixes = ["WEBPUSH_", "VAPID_"];
    private static readonly string[] Suffixes = ["_API_KEY", "_APIKEY"];
    private static readonly HashSet<string> Names = new(StringComparer.Ordinal)
    {
        "API_KEY", "APIKEY", "ADMIN_PASSWORD", "SMTP_PASSWORD", "BITCOIN_QUANTITY_SECRET"
    };

    /// <summary>True when <paramref name="name"/> is a value only its owner can supply: it is asked for, never generated.</summary>
    public static bool Is(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Names.Contains(name)
            || Prefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))
            || Suffixes.Any(suffix => name.EndsWith(suffix, StringComparison.Ordinal));
    }
}
