// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.AgentUpdate;

/// <summary>
/// The agent release the backend offers to servers (ADR-062): the newest release the independent
/// <c>aetheus-agent</c> pipeline published that speaks this backend's protocol, never the agent of the
/// backend's own build.
/// </summary>
public interface IAgentReleaseCatalog
{
    /// <summary>The release servers are compared with and updated to. Outside Development, before any
    /// published release was adopted, a placeholder with version 0.0.0 and no archive.</summary>
    AgentReleaseManifestDto Current { get; }

    /// <summary>False only outside Development while no published agent release has been adopted:
    /// there is then nothing an update could install, and the update actions refuse.</summary>
    bool IsAvailable { get; }

    /// <summary>The local file of an archive of <see cref="Current"/>, or null when the release has
    /// no such archive (Development fallback, unknown name).</summary>
    string? FindArchivePath(string fileName);
}
