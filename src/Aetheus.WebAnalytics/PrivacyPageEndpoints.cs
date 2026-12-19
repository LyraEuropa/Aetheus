// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Aetheus.WebAnalytics;

/// <summary>The two privacy pages of a host without an account preference writer (a static server in front
/// of a single-page application), served without Razor Pages: MVC would register antiforgery, which brings
/// DataProtection and its key ring, for a form that only sets the visitor's own refusal cookie.</summary>
internal static class PrivacyPageEndpoints
{
    internal const string NoticePath = "/privacy";
    internal const string AudiencePath = "/privacy/audience-measurement";

    /// <summary>A host that registers Razor Pages itself discovers the embedded page models on the same
    /// routes; the lower order makes these endpoints win instead of an ambiguous match.</summary>
    private const int Order = -1;

    private static readonly string[] ReadMethods = [HttpMethods.Get, HttpMethods.Head];

    /// <summary>True when the pages go through Razor Pages: only a host with an account preference writer,
    /// whose refusal is a cookie-authenticated state change that the antiforgery token protects.</summary>
    internal static bool UsesRazorPages(AetheusWebAnalyticsOptions options) =>
        options.AuthenticatedOptOutWriter is not null;

    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        // Each handler answers 404 on its own when its page is not served, like the page models do.
        endpoints.MapMethods(NoticePath, ReadMethods, GetNoticeAsync).WithOrder(Order);
        endpoints.MapMethods(AudiencePath, ReadMethods, GetAudienceAsync).WithOrder(Order);
        // No antiforgery on this host: the form only stores the anonymous visitor's own refusal cookie, as
        // /aetheus-analytics/v1/opt-out does, and a signed-in visitor is refused (no writer to call).
        endpoints.MapPost(AudiencePath, PostAudienceAsync).WithOrder(Order);
    }

    private static async Task<IResult> GetNoticeAsync(HttpContext context, AetheusWebAnalyticsOptions options)
    {
        if (!options.IsPrivacyNoticeServed)
            return Results.NotFound();
        var html = await PrivacyPageRenderer.RenderNoticeAsync(
                context, options, PrivacyPageRenderer.BuildNoticeCookies(options, antiforgeryCookieName: null))
            .ConfigureAwait(false);
        context.Response.Headers.CacheControl = "no-cache";
        return Results.Content(html, PrivacyPageRenderer.HtmlContentType);
    }

    private static async Task<IResult> GetAudienceAsync(HttpContext context, AetheusWebAnalyticsOptions options)
    {
        if (!options.IsPrivacyPageServed)
            return Results.NotFound();
        var optedOut = await AnalyticsPrivacyPolicy.IsOptedOutAsync(context, options).ConfigureAwait(false);
        return await AudiencePageAsync(context, options, optedOut).ConfigureAwait(false);
    }

    private static async Task<IResult> PostAudienceAsync(HttpContext context, AetheusWebAnalyticsOptions options)
    {
        if (!options.IsPrivacyPageServed)
            return Results.NotFound();
        if (context.User.Identity?.IsAuthenticated == true)
            return Results.StatusCode(StatusCodes.Status501NotImplemented);
        context.Response.Cookies.Append(
            AnalyticsPrivacyPolicy.OptOutCookieName,
            "1",
            AnalyticsPrivacyPolicy.PreferenceCookieOptions());
        return await AudiencePageAsync(context, options, optedOut: true).ConfigureAwait(false);
    }

    private static async Task<IResult> AudiencePageAsync(
        HttpContext context,
        AetheusWebAnalyticsOptions options,
        bool optedOut)
    {
        var html = await PrivacyPageRenderer.RenderAudienceAsync(context, options, optedOut, antiforgery: null)
            .ConfigureAwait(false);
        // The page shows the visitor's own refusal state: never kept by a shared cache.
        context.Response.Headers.CacheControl = "no-cache, no-store";
        return Results.Content(html, PrivacyPageRenderer.HtmlContentType);
    }
}
