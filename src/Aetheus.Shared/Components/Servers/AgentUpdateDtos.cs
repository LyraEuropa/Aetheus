// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Shared.Components.Servers;

/// <summary>
/// Result of queuing an agent self-update for a single server. The actual update runs
/// asynchronously on the agent; progress and the final outcome surface through the
/// existing task-log / <c>TaskCompleted</c> SignalR channel.
/// </summary>
public sealed record AgentUpdateResponse
{
    public int ServerId { get; init; }
    public int? RequestId { get; init; }
    public string SourceVersion { get; init; } = string.Empty;
    public string TargetVersion { get; init; } = string.Empty;
    /// <summary>
    /// Id of the self-update task, or 0 while existing work is still draining. The non-nullable
    /// wire shape is retained for N-1 clients that predate deferred queueing.
    /// </summary>
    public int TaskId { get; init; }
    public AgentUpdateRequestStatus Status { get; init; }
    public int BlockingTaskCount { get; init; }
    public bool ExistingRequest { get; init; }
    public AgentUpdateQueueOutcome Outcome { get; init; }

    /// <summary>ADR-062, amendment of 2026-12-16: set when the update was allowed by the transition exception only (the
    /// release declares no scanner manifest, or declares this backend's without signature), naming the declared digest
    /// and the backend's; null when the release's scanner manifest is attested as the backend's.</summary>
    public string? ScannerManifestWarning { get; init; }
}

/// <summary>
/// Body of the "update the agent and enable capabilities" action (R3-58). Each entry must be one of
/// <see cref="AgentEnableableCapabilities.Whitelist"/>; the backend refuses anything else with a 400.
/// </summary>
public sealed record AgentEnableCapabilitiesRequest
{
    [Required]
    [MinLength(1)]
    [MaxLength(8)]
    [MaxItemStringLength(32)]
    public List<string> Capabilities { get; init; } = [];
}

/// <summary>
/// Result of queuing an agent self-update across every server the caller can administer.
/// </summary>
public sealed record AgentUpdateAllResponse
{
    /// <summary>Number of servers for which a self-update task was queued.</summary>
    public int QueuedCount { get; init; }

    /// <summary>Ids of the servers a self-update task was queued for.</summary>
    public List<int> ServerIds { get; init; } = [];
    public int AlreadyUpToDateCount { get; init; }
    public int OfflineCount { get; init; }
    public int BusyCount { get; init; }

    /// <summary>Servers skipped because the release's scanner manifest would not match this backend's, or is unknown for
    /// a pipeline runner (ADR-062, amendment of 2026-12-16).</summary>
    public int ScannerManifestIncompatibleCount { get; init; }
    public List<AgentUpdateResponse> Results { get; init; } = [];
}

public sealed record AgentUpdateAllPreviewDto
{
    public string TargetVersion { get; init; } = string.Empty;

    /// <summary>R-20 (ADR-063 as amended): the release about to be deployed has an archive with no signature.</summary>
    public bool TargetReleaseUnsigned { get; init; }
    public int AffectedCount { get; init; }
    public int AlreadyUpToDateCount { get; init; }
    public int OfflineCount { get; init; }
    public int IncompatibleCount { get; init; }
    public int BusyCount { get; init; }

    /// <summary>Servers "update all" skips: the release's scanner manifest would not match this backend's, or is unknown
    /// for a pipeline runner (ADR-062, amendment of 2026-12-16). Not counted in <see cref="AffectedCount"/>.</summary>
    public int ScannerManifestIncompatibleCount { get; init; }
}

public sealed record AgentUpdateRequestSummaryDto
{
    public int RequestId { get; init; }
    public string ObservedVersion { get; init; } = string.Empty;
    public string TargetVersion { get; init; } = string.Empty;
    public AgentUpdateRequestStatus Status { get; init; }
    public int BlockingTaskCount { get; init; }
    public DateTime RequestedAt { get; init; }
    public DateTime? HandoffAt { get; init; }
    public DateTime? ConfirmedAt { get; init; }
    public string? FailureCode { get; init; }
    public string? FailureDiagnostic { get; init; }
}

/// <summary>
/// Agent-side progress report for the self-update operation (item #3 of the plan). Emitted at
/// each phase transition of <c>AgentSelfUpdateOperationExecutor</c>. Backend records the phase on the
/// active update request and broadcasts it as <c>AgentUpdateProgress</c> on the server hub group.
/// </summary>
public sealed record AgentUpdateProgressDto
{
    public int ServerId { get; init; }
    public AgentUpdatePhase Phase { get; init; }

    /// <summary>0..100 progress percent. The agent emits a coarse value (10/20/50/60/80) so
    /// the UI doesn't need to compute byte-level progress while extraction happens.</summary>
    [Range(0, 100)]
    public int Percent { get; init; }

    /// <summary>Optional free-form context (e.g. "Downloaded 4500 Ko", "tar exit code 2: …").
    /// Bounded so a misbehaving agent cannot flood the hub channel.</summary>
    [StringLength(500)]
    public string? Message { get; init; }

    /// <summary>R-20 (ADR-063 as amended): the archive this update installs carries no signature; it was installed
    /// unsigned after its size and SHA-256 matched the manifest. The backend records it on the update request and,
    /// once the update is confirmed, on the server, whose installed agent is then marked "not signed".</summary>
    public bool InstalledUnsigned { get; init; }
}

/// <summary>
/// Request body sent by the agent when it reports a progress phase. The matching server id is
/// derived from the agent's JWT (<c>ServerId</c> claim), so the request only carries the
/// payload - no caller-supplied server id to spoof.
/// </summary>
public sealed record AgentUpdateProgressReport
{
    public AgentUpdatePhase Phase { get; init; }

    [Range(0, 100)]
    public int Percent { get; init; }

    [StringLength(500)]
    public string? Message { get; init; }

    /// <summary>The archive being installed carries no signature (R-20); see <see cref="AgentUpdateProgressDto.InstalledUnsigned"/>.
    /// An older agent omits it, and never installs an unsigned archive.</summary>
    public bool InstalledUnsigned { get; init; }
}
