// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Aetheus.Back.Components.BugReports;

/// <summary>
/// Authenticates a request of the bug report endpoint by its <c>X-Bug-Report-Key</c> header. The principal is the
/// project the key belongs to, never a user: it carries no role, so no other endpoint accepts it. An unknown,
/// malformed or revoked key fails the authentication (401), and nothing about the request is logged.
/// </summary>
internal sealed class BugReportKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IBugReportKeyService keys)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers[BugReportConstants.KeyHeader].ToString();
        if (string.IsNullOrEmpty(header))
            return AuthenticateResult.NoResult();

        var principal = await keys.ValidateAsync(header, Context.RequestAborted).ConfigureAwait(false);
        if (principal is null)
            return AuthenticateResult.Fail("Unknown or revoked bug report key.");

        var identity = new ClaimsIdentity(
            [
                new Claim(BugReportConstants.ProjectIdClaimType, principal.ProjectId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new Claim(BugReportConstants.KeyIdClaimType, principal.KeyId.ToString(System.Globalization.CultureInfo.InvariantCulture))
            ],
            BugReportConstants.SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), BugReportConstants.SchemeName));
    }
}
