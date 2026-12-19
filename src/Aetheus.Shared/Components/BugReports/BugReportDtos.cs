// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace Aetheus.Shared.Components.BugReports;

/// <summary>State of a bug report in a project's inbox. Persisted as an integer: never renumber.</summary>
public enum BugReportStatus
{
    Open = 0,
    Closed = 1
}

/// <summary>Limits of the bug report ingestion contract (docs/contracts/bug-report-api.md), shared by the
/// endpoint, its validation and its tests.</summary>
public static class BugReportLimits
{
    /// <summary>Whole request body (JSON part, screenshot part and multipart framing): 10 MiB.</summary>
    public const int MaxRequestBytes = 10 * 1024 * 1024;

    /// <summary>The <c>report</c> JSON part.</summary>
    public const int MaxReportJsonBytes = 1024 * 1024;

    /// <summary>The serialized size of one state object (<c>jsState</c>, <c>dotnetState</c>).</summary>
    public const int MaxStateBytes = 256 * 1024;

    public const int MaxJsonDepth = 16;
    public const int MaxScreenshotSide = 8192;
    public const long MaxScreenshotPixels = 40_000_000;
    public const int MaxTextLength = 20_000;
    public const int MaxRoles = 50;
    public const int MaxKeyNameLength = 64;
}

/// <summary>The person who hit the problem, as the reporting application knows them.</summary>
public sealed record BugReportUserDto
{
    [StringLength(128)]
    public string Id { get; init; } = string.Empty;

    [StringLength(256)]
    public string Name { get; init; } = string.Empty;

    public List<string> Roles { get; init; } = [];
}

/// <summary>The page the problem was reported from.</summary>
public sealed record BugReportPageDto
{
    [StringLength(2048)]
    public string Url { get; init; } = string.Empty;

    [StringLength(512)]
    public string Title { get; init; } = string.Empty;
}

/// <summary>The <c>report</c> part of <c>POST /api/bug-reports</c> (docs/contracts/bug-report-api.md).</summary>
public sealed record BugReportSubmissionDto
{
    public Guid ReportId { get; init; }

    public DateTime CreatedAt { get; init; }

    [Required]
    [StringLength(128, MinimumLength = 1)]
    public string AppName { get; init; } = string.Empty;

    [Required]
    [StringLength(64, MinimumLength = 1)]
    public string AppVersion { get; init; } = string.Empty;

    [StringLength(64)]
    public string Environment { get; init; } = string.Empty;

    public BugReportUserDto User { get; init; } = new();

    public BugReportPageDto Page { get; init; } = new();

    [Required]
    [StringLength(BugReportLimits.MaxTextLength, MinimumLength = 1)]
    public string Description { get; init; } = string.Empty;

    [StringLength(BugReportLimits.MaxTextLength)]
    public string? VoiceTranscript { get; init; }

    /// <summary>A JSON object describing the browser side (route, console, local settings...).</summary>
    public JsonElement JsState { get; init; }

    /// <summary>A JSON object describing the .NET side (components, services, settings...).</summary>
    public JsonElement DotnetState { get; init; }
}

/// <summary>The body of a 201 or 200 answer of the ingestion endpoint: the inbox identifier of the report.</summary>
public sealed record BugReportIngestResultDto(int Id);

/// <summary>An ingestion key as listed: never the key itself, only its non-secret leading fragment.</summary>
public sealed record BugReportKeyDto
{
    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string KeyPrefix { get; init; } = string.Empty;
    public string CreatedBy { get; init; } = string.Empty;
    public DateTime CreatedAt { get; init; }
    public DateTime? LastUsedAt { get; init; }
    public DateTime? RevokedAt { get; init; }
}

/// <summary>The answer to a key creation: the only time the plaintext key is ever returned.</summary>
public sealed record CreatedBugReportKeyDto
{
    public BugReportKeyDto Key { get; init; } = new();
    public string PlaintextKey { get; init; } = string.Empty;
}

public sealed record CreateBugReportKeyRequest
{
    [Required]
    [StringLength(BugReportLimits.MaxKeyNameLength, MinimumLength = 1)]
    public string Name { get; init; } = string.Empty;
}

/// <summary>One line of a project's bug inbox.</summary>
public sealed record BugReportSummaryDto
{
    public int Id { get; init; }
    public Guid ReportId { get; init; }
    public DateTime ReceivedAt { get; init; }
    public string AppName { get; init; } = string.Empty;
    public string AppVersion { get; init; } = string.Empty;
    public string Environment { get; init; } = string.Empty;
    public string UserName { get; init; } = string.Empty;
    public string PageUrl { get; init; } = string.Empty;
    public string PageTitle { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public BugReportStatus Status { get; init; }
    public bool HasScreenshot { get; init; }
}

/// <summary>A bug report in full, for its detail page. The two states are JSON text, rendered by the page.</summary>
public sealed record BugReportDetailDto
{
    public int Id { get; init; }
    public int ProjectId { get; init; }
    public Guid ReportId { get; init; }
    public DateTime ReceivedAt { get; init; }
    public DateTime ReportedAt { get; init; }
    public string AppName { get; init; } = string.Empty;
    public string AppVersion { get; init; } = string.Empty;
    public string Environment { get; init; } = string.Empty;
    public string UserId { get; init; } = string.Empty;
    public string UserName { get; init; } = string.Empty;
    public List<string> UserRoles { get; init; } = [];
    public string PageUrl { get; init; } = string.Empty;
    public string PageTitle { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string? VoiceTranscript { get; init; }
    public string JsStateJson { get; init; } = "{}";
    public string DotnetStateJson { get; init; } = "{}";
    public BugReportStatus Status { get; init; }
    public DateTime? ClosedAt { get; init; }
    public string? ClosedBy { get; init; }
    public bool HasScreenshot { get; init; }
}

public sealed record UpdateBugReportStatusRequest
{
    [EnumDataType(typeof(BugReportStatus))]
    public BugReportStatus Status { get; init; }
}
