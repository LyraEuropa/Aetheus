// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Shared.Components.Logs;

public sealed record TaskLogDto
{
    public int Id { get; init; }
    public int TaskId { get; init; }
    public TaskLogLevel Level { get; init; }
    public string Message { get; init; } = string.Empty;
    public DateTime Timestamp { get; init; }
}

public sealed record AppendLogRequest
{
    /// <summary>Most lines one <c>POST api/logs/batch</c> may carry: the backend refuses a longer batch and the agent
    /// never sends one.</summary>
    public const int MaxBatchSize = 500;

    public int TaskId { get; init; }
    [StringLength(64)]
    public string? AgentSessionId { get; init; }
    public long? AgentSessionFencingToken { get; init; }

    public TaskLogLevel Level { get; init; }

    /// <summary>Longest line the backend accepts: one longer line refuses the whole batch (HTTP 400), so the agent
    /// shortens it before sending (O-18).</summary>
    public const int MaxMessageLength = 50000;

    [StringLength(MaxMessageLength)]
    public string Message { get; init; } = string.Empty;
}
