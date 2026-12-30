// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Shared.Components.Projects;

/// <summary> The tables whose disk space « Récupérer la place » gives back, their size now, and the
/// requests: waiting and running ones in the order they run, then the finished ones. A purge frees rows,
/// not disk: only <c>VACUUM FULL</c> does.
/// </summary>
public sealed record ReclaimSpaceStatusDto
{
    public int ActivePipelineRuns { get; init; }
    public List<ReclaimSpaceTableDto> Tables { get; init; } = [];
    public List<ReclaimSpaceTaskDto> Tasks { get; init; } = [];
}

/// <summary>A table space can be reclaimed from and its size on disk: now, or as its task measured it while it is
/// queued or being rewritten (null without PostgreSQL).</summary>
public sealed record ReclaimSpaceTableDto(string Table, long? Bytes);

/// <summary>Where one request stands.</summary>
public enum ReclaimSpaceState
{
    /// <summary>In the queue: behind another request, or until the pipeline runs have ended.</summary>
    Waiting = 0,
    Running = 1,
    Succeeded = 2,
    Failed = 3
}

/// <summary>Why a request failed, for the page to say it in the reader's language.</summary>
public enum ReclaimSpaceFailure
{
    /// <summary>The database refused; <see cref="ReclaimSpaceTaskDto.Error"/> carries its message.</summary>
    Database = 0,
    DiskFull = 1,
    TimedOut = 2,
    /// <summary>The rewrite was cut short twice before its result was recorded (the backend stopped or handed over,
    /// lost the database, or could not store the result).</summary>
    Interrupted = 3,
    /// <summary>The queued table is not one the data retention purges: nothing was done.</summary>
    UnknownTable = 4
}

/// <summary>One « Récupérer la place » of one table, from the request to the result measured before and after.</summary>
public sealed record ReclaimSpaceTaskDto
{
    public Guid Id { get; init; }
    public string Table { get; init; } = string.Empty;
    public string RequestedBy { get; init; } = string.Empty;
    public DateTime RequestedAt { get; init; }
    /// <summary>When the rewrite began; null while the request waits, and while it is being started.</summary>
    public DateTime? StartedAt { get; init; }
    public DateTime? CompletedAt { get; init; }
    public ReclaimSpaceState State { get; init; }
    public long? BytesBefore { get; init; }
    public long? BytesAfter { get; init; }
    public ReclaimSpaceFailure? Failure { get; init; }
    public string? Error { get; init; }
    /// <summary>How many times a rewrite that had begun was cut short.</summary>
    public int Interruptions { get; init; }

    public bool IsActive => State is ReclaimSpaceState.Waiting or ReclaimSpaceState.Running;
}

/// <summary>The answer to a request: its task, and whether the table was already waiting or running, in which
/// case nothing was added.</summary>
public sealed record ReclaimSpaceRequestResultDto(ReclaimSpaceTaskDto Task, bool AlreadyRequested);

/// <summary>The table to give space back from, one of <see cref="ReclaimSpaceStatusDto.Tables"/>.</summary>
public sealed record ReclaimSpaceRequest
{
    [Required]
    [StringLength(64)]
    public string Table { get; init; } = string.Empty;
}
