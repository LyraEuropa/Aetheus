// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;

namespace Aetheus.Back.Components.BugReports;

/// <summary>Checks the <c>report</c> part against the contract: bounded strings, no NUL (PostgreSQL text cannot hold
/// one), object-shaped states of bounded size. Messages name the field, never its content.</summary>
internal static class BugReportSubmissionValidator
{
    private static readonly DateTime EarliestReportDate = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime LatestReportDate = new(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static BugReportUploadResult Validate(BugReportSubmissionDto? report, byte[]? screenshot)
    {
        if (report is null || report.User is null || report.Page is null)
            return BugReportUploadResult.Refused(StatusCodes.Status400BadRequest, "The report is missing or incomplete.");
        if (report.ReportId == Guid.Empty)
            return BugReportUploadResult.Refused(StatusCodes.Status400BadRequest, "reportId is required.");
        if (report.CreatedAt < EarliestReportDate || report.CreatedAt > LatestReportDate)
            return BugReportUploadResult.Refused(StatusCodes.Status400BadRequest, "createdAt is not a plausible date.");

        var field = FirstInvalidField(report);
        if (field is not null)
            return BugReportUploadResult.Refused(StatusCodes.Status400BadRequest, $"{field} is missing, too long or not valid text.");

        if (string.IsNullOrWhiteSpace(report.Description))
            return BugReportUploadResult.Refused(StatusCodes.Status400BadRequest, "description is required.");
        if (report.User.Roles is null || report.User.Roles.Count > BugReportLimits.MaxRoles
            || report.User.Roles.Any(role => role is null || role.Length > 64 || ContainsNul(role)))
            return BugReportUploadResult.Refused(StatusCodes.Status400BadRequest, "user.roles is not valid.");

        var js = StateJson(report.JsState, "jsState");
        if (js.Refusal is not null)
            return BugReportUploadResult.Refused(js.Refusal.Value.Status, js.Refusal.Value.Message);
        var dotnet = StateJson(report.DotnetState, "dotnetState");
        if (dotnet.Refusal is not null)
            return BugReportUploadResult.Refused(dotnet.Refusal.Value.Status, dotnet.Refusal.Value.Message);

        var reportedAt = report.CreatedAt.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(report.CreatedAt, DateTimeKind.Utc)
            : report.CreatedAt.ToUniversalTime();
        return BugReportUploadResult.Accepted(new BugReportUpload(
            report,
            reportedAt,
            JsonSerializer.Serialize(report.User.Roles),
            js.Json!,
            dotnet.Json!,
            screenshot));
    }

    /// <summary>The name of the first text field that breaks its length bound or holds a NUL; null when all are fine.</summary>
    private static string? FirstInvalidField(BugReportSubmissionDto report)
    {
        var fields = new (string Name, string? Value, bool Required, int Max)[]
        {
            ("appName", report.AppName, true, 128),
            ("appVersion", report.AppVersion, true, 64),
            ("environment", report.Environment, false, 64),
            ("user.id", report.User.Id, false, 128),
            ("user.name", report.User.Name, false, 256),
            ("page.url", report.Page.Url, false, 2048),
            ("page.title", report.Page.Title, false, 512),
            ("description", report.Description, true, BugReportLimits.MaxTextLength),
            ("voiceTranscript", report.VoiceTranscript, false, BugReportLimits.MaxTextLength)
        };
        foreach (var (name, value, required, max) in fields)
        {
            if (value is null)
            {
                if (required)
                    return name;
                continue;
            }
            if ((required && string.IsNullOrWhiteSpace(value)) || value.Length > max || ContainsNul(value))
                return name;
        }
        return null;
    }

    private static (string? Json, (int Status, string Message)? Refusal) StateJson(JsonElement state, string name)
    {
        if (state.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return ("{}", null);
        if (state.ValueKind != JsonValueKind.Object)
            return (null, (StatusCodes.Status400BadRequest, $"{name} must be a JSON object."));
        var json = state.GetRawText();
        // The raw text is UTF-16 here; its UTF-8 size is what the contract bounds.
        return System.Text.Encoding.UTF8.GetByteCount(json) > BugReportLimits.MaxStateBytes
            ? (null, (StatusCodes.Status413PayloadTooLarge, $"{name} is too large."))
            : (json, null);
    }

    private static bool ContainsNul(string value) => value.Contains('\0', StringComparison.Ordinal);
}
