// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;
using System.Text;

namespace Aetheus.Back.Components.Analysis.DependencyUpdates;

/// <summary>
/// O-23: the <see cref="Data.Entities.DependencyUpdate.TargetVersion"/> of the row kept while no version fixes a package from one version.
/// One row per repository, package and target is the rule of the table (its unique index), so the key of such a row carries the version it
/// moves from: two vulnerable versions of one package each keep their own row, and each is told. It is never a version: what reads the target
/// for a reader (the notice, the panel) reads <see cref="Real"/>, which has none for it. A pure function.
/// </summary>
internal static class DependencyUpdateWaitingTarget
{
    private const string Prefix = "none@";
    private const int MaxLength = 256;

    /// <summary>The key of the row waiting for a version that fixes the package from <paramref name="fromVersion"/>.</summary>
    public static string For(string fromVersion) =>
        Prefix.Length + fromVersion.Length <= MaxLength
            ? Prefix + fromVersion
            // A version longer than the column leaves: its hash stays one key per version.
            : Prefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fromVersion)));

    /// <summary>Whether <paramref name="target"/> is the key of a waiting row (an empty one counts: no target).</summary>
    public static bool Is(string target) => target.Length == 0 || target.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>The version the update moves to, or null when none fixes the package yet.</summary>
    public static string? Real(string target) => Is(target) ? null : target;
}
