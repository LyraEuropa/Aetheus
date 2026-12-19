// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.BugReports;

/// <summary>A bug report that passed every check of the contract, ready to be stored.</summary>
public sealed record BugReportUpload(
    BugReportSubmissionDto Report,
    DateTime ReportedAtUtc,
    string RolesJson,
    string JsStateJson,
    string DotnetStateJson,
    byte[]? Screenshot);

/// <summary>Why an upload is refused: the HTTP status of the contract and a message that never echoes the content.</summary>
public sealed record BugReportRefusal(int StatusCode, string Message);

/// <summary>Either a valid upload or the reason it was refused.</summary>
public sealed record BugReportUploadResult(BugReportUpload? Upload, BugReportRefusal? Refusal)
{
    public static BugReportUploadResult Accepted(BugReportUpload upload) => new(upload, null);

    public static BugReportUploadResult Refused(int statusCode, string message) =>
        new(null, new BugReportRefusal(statusCode, message));
}
