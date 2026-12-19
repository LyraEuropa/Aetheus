// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace Aetheus.Back.Components.BugReports;

/// <summary>
/// Reads the multipart body of <c>POST /api/bug-reports</c> part by part, with every bound enforced while reading:
/// a declared length over the limit is refused before the body is touched, the <c>report</c> part never holds more
/// than its own limit, and the screenshot is checked as a PNG from its first bytes, so nothing larger than the
/// contract allows is ever held in memory. Nothing of the content is logged.
/// </summary>
internal static class BugReportUploadReader
{
    private static readonly JsonSerializerOptions ReportJson = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = BugReportLimits.MaxJsonDepth
    };

    public static async Task<BugReportUploadResult> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > BugReportLimits.MaxRequestBytes)
            return TooLarge();
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType)
            || !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            return Malformed("The body must be multipart/form-data.");
        var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value;
        if (string.IsNullOrEmpty(boundary) || boundary.Length > 128)
            return Malformed("The multipart boundary is missing or too long.");

        try
        {
            return await ReadPartsAsync(request, boundary, ct).ConfigureAwait(false);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            // The server's own body limit tripped while reading (a body with no declared length).
            return TooLarge();
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            // A malformed multipart framing (header too long, no closing boundary) or JSON.
            return Malformed("The multipart body or the report JSON is malformed.");
        }
    }

    private static async Task<BugReportUploadResult> ReadPartsAsync(HttpRequest request, string boundary, CancellationToken ct)
    {
        var reader = new MultipartReader(boundary, request.Body)
        {
            BodyLengthLimit = BugReportLimits.MaxRequestBytes + 1,
            HeadersLengthLimit = 16 * 1024
        };

        var parts = new UploadParts();
        while (await reader.ReadNextSectionAsync(ct).ConfigureAwait(false) is { } section)
        {
            var disposition = section.GetContentDispositionHeader();
            if (disposition is null || !(disposition.IsFormDisposition() || disposition.IsFileDisposition()) || disposition.Name.Value is null)
                return Malformed("A multipart section has no name.");

            var refusal = disposition.Name.Value switch
            {
                "report" => await ReadReportPartAsync(section, parts, ct).ConfigureAwait(false),
                "screenshot" => await ReadScreenshotPartAsync(section, parts, ct).ConfigureAwait(false),
                _ => Malformed("An unexpected multipart part was sent.")
            };
            if (refusal is not null)
                return refusal;
        }

        return parts.ReportSeen
            ? BugReportSubmissionValidator.Validate(parts.Report, parts.Screenshot)
            : Malformed("The report part is missing.");
    }

    /// <summary>Reads the JSON report part into <paramref name="parts"/>; returns the refusal, or null when the part is accepted.</summary>
    private static async Task<BugReportUploadResult?> ReadReportPartAsync(MultipartSection section, UploadParts parts, CancellationToken ct)
    {
        if (parts.ReportSeen)
            return Malformed("The report part is sent twice.");
        parts.ReportSeen = true;
        if (!HasContentType(section, "application/json"))
            return Malformed("The report part must be application/json.");
        var json = await ReadBoundedAsync(section.Body, BugReportLimits.MaxReportJsonBytes, ct).ConfigureAwait(false);
        if (json is null)
            return TooLarge();
        parts.Report = JsonSerializer.Deserialize<BugReportSubmissionDto>(json, ReportJson);
        return null;
    }

    /// <summary>Reads the PNG screenshot part into <paramref name="parts"/>; returns the refusal, or null when the part is accepted.</summary>
    private static async Task<BugReportUploadResult?> ReadScreenshotPartAsync(MultipartSection section, UploadParts parts, CancellationToken ct)
    {
        if (parts.Screenshot is not null)
            return Malformed("The screenshot part is sent twice.");
        if (!HasContentType(section, "image/png"))
            return Malformed("The screenshot part must be image/png.");
        var png = await ReadBoundedAsync(section.Body, BugReportLimits.MaxRequestBytes, ct, validatePng: true).ConfigureAwait(false);
        if (png is null)
            return TooLarge();
        if (PngInspector.Inspect(png) is { } pngRefusal)
            return Malformed(pngRefusal);
        parts.Screenshot = png;
        return null;
    }

    /// <summary>What the multipart sections read so far have provided.</summary>
    private sealed class UploadParts
    {
        public BugReportSubmissionDto? Report { get; set; }
        public bool ReportSeen { get; set; }
        public byte[]? Screenshot { get; set; }
    }
    /// <summary>The bytes of a part, or null when it holds more than <paramref name="limit"/>. A PNG is refused as soon
    /// as its header is read when it is not a PNG within bounds, before the rest is received.</summary>
    private static async Task<byte[]?> ReadBoundedAsync(Stream body, int limit, CancellationToken ct, bool validatePng = false)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        var headerChecked = !validatePng;
        int read;
        while ((read = await body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit)
                return null;
            buffer.Write(chunk, 0, read);
            if (!headerChecked && buffer.Length >= PngInspector.HeaderLength)
            {
                headerChecked = true;
                if (PngInspector.InspectHeader(buffer.GetBuffer().AsSpan(0, PngInspector.HeaderLength)) is not null)
                    return buffer.ToArray();   // refused later by Inspect, with its message
            }
        }
        return buffer.ToArray();
    }

    private static bool HasContentType(MultipartSection section, string expected) =>
        MediaTypeHeaderValue.TryParse(section.ContentType, out var type)
        && type.MediaType.Equals(expected, StringComparison.OrdinalIgnoreCase);

    private static BugReportUploadResult TooLarge() =>
        BugReportUploadResult.Refused(StatusCodes.Status413PayloadTooLarge, "The report is larger than the 10 MB limit.");

    private static BugReportUploadResult Malformed(string message) =>
        BugReportUploadResult.Refused(StatusCodes.Status400BadRequest, message);
}
