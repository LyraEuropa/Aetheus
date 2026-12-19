// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Microsoft.AspNetCore.RateLimiting;

namespace Aetheus.Back.Components.BugReports;

/// <summary>
/// The endpoint the applications of a project post their bug reports to (docs/contracts/bug-report-api.md).
/// Authenticated by the project's ingestion key in <c>X-Bug-Report-Key</c> through its own scheme, never by a user
/// session: the principal is the project, with no role. Bounded by an address policy before the key is known and a
/// per-key limiter after; the body is capped at 10 MB and read part by part. Report content is never logged.
/// </summary>
[ApiController]
[Route("api/bug-reports")]
[Authorize(AuthenticationSchemes = BugReportConstants.SchemeName)]
[EnableRateLimiting(BugReportConstants.RateLimitPolicy)]
[RequestSizeLimit(BugReportLimits.MaxRequestBytes)]
[DisableFormValueModelBinding]
[NotResourceScoped("The principal is the project of the ingestion key; the report is always stored in that project, never in one the request names.")]
public sealed class BugReportIngestController(
    IBugReportService reports,
    BugReportRateLimiter rateLimiter) : ControllerBase
{
    [HttpPost]
    [ProducesResponseType<BugReportIngestResultDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<BugReportIngestResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ApiError>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ApiError>(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType<ApiError>(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Submit(CancellationToken ct)
    {
        if (!int.TryParse(User.FindFirst(BugReportConstants.ProjectIdClaimType)?.Value, CultureInfo.InvariantCulture, out var projectId)
            || !int.TryParse(User.FindFirst(BugReportConstants.KeyIdClaimType)?.Value, CultureInfo.InvariantCulture, out var keyId))
            return Unauthorized();

        if (!rateLimiter.TryAcquire(keyId))
        {
            Response.Headers.RetryAfter = "60";
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new ApiError { Message = "Too many bug reports for this key. Try again shortly." });
        }

        var read = await BugReportUploadReader.ReadAsync(Request, ct);
        if (read.Refusal is { } refusal)
            return StatusCode(refusal.StatusCode, new ApiError { Message = refusal.Message });

        var outcome = await reports.IngestAsync(projectId, read.Upload!, ct);
        var body = new BugReportIngestResultDto(outcome.Id);
        return outcome.Created ? StatusCode(StatusCodes.Status201Created, body) : Ok(body);
    }
}
