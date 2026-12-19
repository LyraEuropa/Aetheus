// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Data.Entities;

/// <summary>
/// A bug report received from an application of a project (docs/contracts/bug-report-api.md). Belongs to the
/// project of the key that sent it; <see cref="ReportId"/> is the sender's identifier and is unique per project,
/// which makes a retry of the same report idempotent.
/// </summary>
public class BugReport
{
    public int Id { get; set; }

    public int ProjectId { get; set; }

    /// <summary>The sender's report identifier; unique with <see cref="ProjectId"/>.</summary>
    public Guid ReportId { get; set; }

    /// <summary>When the report was created on the reporting side (its own clock, UTC).</summary>
    public DateTime ReportedAt { get; set; }

    /// <summary>When Aetheus received it (stamped on insert).</summary>
    public DateTime CreatedAt { get; set; }

    public string AppName { get; set; } = string.Empty;
    public string AppVersion { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;

    public string UserId { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;

    /// <summary>The user's roles as a JSON array of strings.</summary>
    public string UserRolesJson { get; set; } = "[]";

    public string PageUrl { get; set; } = string.Empty;
    public string PageTitle { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;
    public string? VoiceTranscript { get; set; }

    /// <summary>The browser state of the report, a JSON object kept as received (size and depth checked).</summary>
    public string JsStateJson { get; set; } = "{}";

    /// <summary>The .NET state of the report, a JSON object kept as received (size and depth checked).</summary>
    public string DotnetStateJson { get; set; } = "{}";

    /// <summary>Relative path of the PNG screenshot in the bug report store; null when none was sent.</summary>
    public string? ScreenshotPath { get; set; }

    public BugReportStatus Status { get; set; } = BugReportStatus.Open;
    public DateTime? ClosedAt { get; set; }
    public string? ClosedBy { get; set; }

    public Project Project { get; set; } = null!;
}
