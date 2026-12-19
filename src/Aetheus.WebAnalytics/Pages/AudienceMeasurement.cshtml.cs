// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Aetheus.WebAnalytics.Pages;

/// <summary>The audience-measurement page on a host with an account preference writer: Razor Pages
/// validates the refusal form's antiforgery token, because a signed-in refusal is a cookie-authenticated
/// state change. The markup is <see cref="AudienceMeasurementDocument"/>, shared with the anonymous
/// endpoint of <see cref="PrivacyPageEndpoints"/>.</summary>
public sealed class AudienceMeasurementModel(AetheusWebAnalyticsOptions options, IAntiforgery antiforgery) : PageModel
{
    public AetheusWebAnalyticsOptions Options => options;
    public bool OptedOut { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        // A host that maps Razor pages itself must not publish an incomplete notice either.
        if (!options.IsPrivacyPageServed)
            return NotFound();
        OptedOut = await AnalyticsPrivacyPolicy.IsOptedOutAsync(HttpContext, options).ConfigureAwait(false);
        return await PageAsync().ConfigureAwait(false);
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!options.IsPrivacyPageServed)
            return NotFound();
        if (User.Identity?.IsAuthenticated == true)
        {
            if (options.AuthenticatedOptOutWriter is null)
                return StatusCode(StatusCodes.Status501NotImplemented);
            await options.AuthenticatedOptOutWriter(HttpContext, true).ConfigureAwait(false);
        }
        else
        {
            Response.Cookies.Append(
                AnalyticsPrivacyPolicy.OptOutCookieName,
                "1",
                AnalyticsPrivacyPolicy.PreferenceCookieOptions());
        }
        OptedOut = true;
        return await PageAsync().ConfigureAwait(false);
    }

    private async Task<IActionResult> PageAsync()
    {
        // The refusal form carries a token only while it is shown, like @Html.AntiForgeryToken() did.
        var tokens = OptedOut ? null : antiforgery.GetAndStoreTokens(HttpContext);
        var html = await PrivacyPageRenderer.RenderAudienceAsync(HttpContext, options, OptedOut, tokens)
            .ConfigureAwait(false);
        return Content(html, PrivacyPageRenderer.HtmlContentType);
    }
}
