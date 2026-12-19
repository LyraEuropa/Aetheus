// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.AgentUpdate;

/// <summary>
/// Whether an agent release is signed (ADR-063 as amended by R-20): since 2026-11-19 a release whose archives carry no
/// signature is adopted and offered, only marked "not signed"; a release with a signature that does not verify is
/// still refused at adoption (<see cref="PublishedAgentReleaseArchive"/>).
/// </summary>
internal static class AgentReleaseSignatureState
{
    /// <summary>True when at least one archive of <paramref name="manifest"/> carries no signature. A manifest with no
    /// archive (the Development or "unpublished" placeholder) is not a release, so it is not called unsigned.</summary>
    public static bool IsUnsigned(AgentReleaseManifestDto manifest) =>
        manifest.Archives.Any(archive => archive.Signature is null);
}
