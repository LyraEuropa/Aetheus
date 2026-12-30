// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Net;
using System.Text.Json;
using Aetheus.Shared.Components.Organizations;

namespace Aetheus.Front.Components.Shared;

/// <summary>
/// Sends the organization the site is limited to with every API request (ORG25-1), so a page follows the choice without
/// doing anything. A choice the server refuses (<see cref="OrganizationErrorCodes.SelectionRefused"/>) is reported to
/// <see cref="OrganizationChoice"/>, which has the organizations read again.
/// </summary>
public sealed class OrganizationChoiceHandler(OrganizationChoice choice) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (choice.OrganizationId is not { } organizationId)
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        request.Headers.Remove(OrganizationSelectionContract.HeaderName);
        request.Headers.Add(OrganizationSelectionContract.HeaderName, organizationId.ToString(CultureInfo.InvariantCulture));
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Forbidden
            && await IsSelectionRefusedAsync(response, cancellationToken).ConfigureAwait(false))
            choice.ReportRefused(organizationId);
        return response;
    }

    /// <summary>Reads the refusal's code from the buffered bytes, not from the body's stream: a stream read here would be
    /// closed for the caller, who still reads the refusal.</summary>
    private static async Task<bool> IsSelectionRefusedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentType?.MediaType != "application/json") return false;
        await response.Content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            var error = JsonSerializer.Deserialize<ApiError>(body, JsonSerializerOptions.Web);
            return error?.Code == OrganizationErrorCodes.SelectionRefused;
        }
        catch (JsonException)
        {
            // A 403 whose body is not the API's error is another refusal, shown by the page.
            return false;
        }
    }
}
