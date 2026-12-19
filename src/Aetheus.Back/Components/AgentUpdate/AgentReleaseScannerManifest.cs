// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Shared.Components.Pipelines;

namespace Aetheus.Back.Components.AgentUpdate;

/// <summary>How the scanner manifest a release was built with compares with the one this backend embeds.</summary>
internal enum AgentReleaseScannerManifestMatch
{
    /// <summary>The attested digest is this backend's: a runner on that release can run its scanner steps.</summary>
    Matches,

    /// <summary>The release declares another digest, attested or not: every scanner step on an agent of that release would
    /// be refused, so no update installs it.</summary>
    Differs,

    /// <summary>The transition exception: the release declares no digest (built before the amendment of 2026-12-16), or
    /// declares this backend's digest without attesting it (archives signed, digest unsigned: a pre-amendment signer).</summary>
    Unknown
}

/// <summary>
/// The scanner manifest gate of agent updates (ADR-062, amendment of 2026-12-16). The agent embeds
/// <c>scanner-manifest.json</c> and reports its SHA-256 at each heartbeat; the backend refuses a scanner step on a runner
/// whose digest is not its own (<c>PipelineScannerManifestPreflight</c>). Since the agent ships on its own series, a
/// release can be built from a commit whose scanner manifest the deployed backend does not have (incident of
/// 2026-12-16, agent 1.7.23 against backend 1.7.39): such a release is never offered as an update.
/// <para>
/// Refusing needs no trust, accepting does. A declared digest that is not this backend's is refused whether it carries a
/// signature or not: an unsigned declaration can only be wrong in the direction of a refusal, and the first release
/// published after the amendment is signed by runners whose <c>sign-agent-release</c> keeps the declared digest without
/// signing it. A digest is a match only when attested: the catalog adopts a release only after
/// <see cref="PublishedAgentReleaseArchive"/> has verified its <c>scannerManifestSignature</c> when present, so a signature
/// on the adopted manifest is a verified one, and a digest without signature is trusted only on a release whose archives
/// are all unsigned (R-20: everything in it is then as trustworthy as its SHA-256, and it is marked "not signed").
/// </para>
/// </summary>
internal static class AgentReleaseScannerManifest
{
    /// <summary>The SHA-256 of the scanner manifest embedded in this backend.</summary>
    public static string BackendSha256 => ScannerManifestCatalog.Sha256;

    /// <summary>The digest <paramref name="release"/> declares, attested or not, null when it declares none.</summary>
    public static string? DeclaredSha256(AgentReleaseManifestDto release)
    {
        ArgumentNullException.ThrowIfNull(release);
        return release.ScannerManifestSha256 is { Length: > 0 } sha ? sha : null;
    }

    /// <summary>The digest of <paramref name="release"/> this backend may rely on to accept it, null when none is
    /// attested.</summary>
    public static string? AttestedSha256(AgentReleaseManifestDto release)
    {
        if (DeclaredSha256(release) is not { } sha)
            return null;
        var wholeReleaseUnsigned = release.Archives.All(archive => archive.Signature is null);
        return release.ScannerManifestSignature is not null || wholeReleaseUnsigned ? sha : null;
    }

    public static AgentReleaseScannerManifestMatch Compare(AgentReleaseManifestDto release) =>
        Compare(DeclaredSha256(release)) switch
        {
            AgentReleaseScannerManifestMatch.Matches when AttestedSha256(release) is null => AgentReleaseScannerManifestMatch.Unknown,
            var match => match
        };

    /// <summary>A digest (a release's, or the one an agent reports) against this backend's.</summary>
    public static AgentReleaseScannerManifestMatch Compare(string? sha256) => sha256 switch
    {
        null or "" => AgentReleaseScannerManifestMatch.Unknown,
        _ when string.Equals(sha256, BackendSha256, StringComparison.OrdinalIgnoreCase) => AgentReleaseScannerManifestMatch.Matches,
        _ => AgentReleaseScannerManifestMatch.Differs
    };

    /// <summary>The scanner manifest digest an agent reported at its last heartbeat, null when it reported none.</summary>
    public static string? ReportedSha256(ServerDto server)
    {
        ArgumentNullException.ThrowIfNull(server);
        const string prefix = "scanner-manifest:sha256:";
        return server.ScannerCapabilities
            .FirstOrDefault(entry => entry.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];
    }

    /// <summary>Why an update to <paramref name="release"/> is refused, naming both manifests; null when it is not.</summary>
    public static string? UpdateRefusal(AgentReleaseManifestDto release) =>
        Compare(release) == AgentReleaseScannerManifestMatch.Differs
            ? $"Agent release {release.SoftwareVersion} declares scanner manifest {DeclaredSha256(release)}"
              + (AttestedSha256(release) is null ? " (declared, not signed)" : string.Empty)
              + $", but this backend runs scanner manifest {BackendSha256}: an agent updated to it could run no scanner step "
              + "for this backend. Deploy a backend with that scanner manifest, or publish an agent release built from the "
              + "backend's commit, then retry."
            : null;

    /// <summary>The warning of an update allowed by the transition exception (the release's scanner manifest is unknown),
    /// naming the declared digest when there is one; null when the release's manifest is attested as this backend's or is
    /// refused.</summary>
    public static string? UpdateWarning(AgentReleaseManifestDto release) =>
        Compare(release) == AgentReleaseScannerManifestMatch.Unknown
            ? $"Agent release {release.SoftwareVersion} does not attest the scanner manifest it was built with ("
              + (DeclaredSha256(release) is { } declared ? $"declared {declared}, not signed" : "none declared")
              + $"; this backend runs {BackendSha256}): after the update this agent may run no scanner step for this backend."
            : null;
}
