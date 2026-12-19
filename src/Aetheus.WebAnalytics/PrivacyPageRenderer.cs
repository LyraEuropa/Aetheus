// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aetheus.WebAnalytics;

/// <summary>Renders the two privacy pages from their Razor components with a plain
/// <see cref="HtmlRenderer"/>, which needs neither MVC, nor antiforgery, nor DataProtection. Both serving
/// paths use it: the anonymous endpoints of <see cref="PrivacyPageEndpoints"/> and the Razor pages of a host
/// with an account preference writer, so the markup lives in one place.</summary>
internal static class PrivacyPageRenderer
{
    internal const string HtmlContentType = "text/html; charset=utf-8";

    internal static Task<string> RenderAudienceAsync(
        HttpContext context,
        AetheusWebAnalyticsOptions options,
        bool optedOut,
        AntiforgeryTokenSet? antiforgery) =>
        RenderAsync<AudienceMeasurementDocument>(context, new Dictionary<string, object?>
        {
            [nameof(AudienceMeasurementDocument.Options)] = options,
            [nameof(AudienceMeasurementDocument.OptedOut)] = optedOut,
            [nameof(AudienceMeasurementDocument.FormAction)] =
                $"{context.Request.PathBase}{context.Request.Path}{context.Request.QueryString}",
            [nameof(AudienceMeasurementDocument.Antiforgery)] = antiforgery
        });

    internal static Task<string> RenderNoticeAsync(
        HttpContext context,
        AetheusWebAnalyticsOptions options,
        IReadOnlyList<PrivacyNoticeCookie> cookies)
    {
        var environment = context.RequestServices.GetRequiredService<IHostEnvironment>();
        return RenderAsync<PrivacyNoticeDocument>(context, new Dictionary<string, object?>
        {
            [nameof(PrivacyNoticeDocument.Options)] = options,
            [nameof(PrivacyNoticeDocument.MeasurementActive)] = IsMeasurementActive(options, environment),
            [nameof(PrivacyNoticeDocument.Cookies)] = cookies
        });
    }

    /// <summary>The measurement really runs here: switched on, and not held back by
    /// <see cref="AetheusWebAnalyticsOptions.ProductionOnly"/> outside production (the collect endpoint
    /// drops every event in that case).</summary>
    internal static bool IsMeasurementActive(AetheusWebAnalyticsOptions options, IHostEnvironment environment) =>
        options.Enabled && (!options.ProductionOnly || environment.IsProduction());

    /// <summary>The cookies the package itself may set on this site, then the host's own, without listing
    /// a name twice. <paramref name="antiforgeryCookieName"/> is the cookie the refusal form's token rides
    /// on: only the Razor page of a host with an account preference writer has one; the anonymous form
    /// carries no token and sets no such cookie.</summary>
    internal static List<PrivacyNoticeCookie> BuildNoticeCookies(
        AetheusWebAnalyticsOptions options,
        string? antiforgeryCookieName)
    {
        var text = PrivacyNoticeTranslations.Current;
        List<PrivacyNoticeCookie> cookies = [];
        if (options.Enabled)
            cookies.Add(new PrivacyNoticeCookie
            {
                Name = AnalyticsPrivacyPolicy.OptOutCookieName,
                Purpose = text.OptOutCookiePurpose,
                LifetimeDays = AetheusWebAnalyticsDefaults.OptOutCookieLifetimeDays
            });
        if (options.IsPrivacyPageServed && antiforgeryCookieName is { Length: > 0 })
            cookies.Add(new PrivacyNoticeCookie { Name = antiforgeryCookieName, Purpose = text.AntiforgeryCookiePurpose });
        foreach (var declared in options.HostCookies)
        {
            var name = declared.Name.Trim();
            if (cookies.Exists(cookie => string.Equals(cookie.Name, name, StringComparison.Ordinal)))
                continue;
            cookies.Add(new PrivacyNoticeCookie
            {
                Name = name,
                Purpose = declared.Purpose.Trim(),
                LifetimeDays = declared.LifetimeDays
            });
        }
        return cookies;
    }

    private static async Task<string> RenderAsync<TComponent>(
        HttpContext context,
        Dictionary<string, object?> parameters)
        where TComponent : IComponent
    {
        var loggerFactory = context.RequestServices.GetRequiredService<ILoggerFactory>();
        await using var renderer = new HtmlRenderer(context.RequestServices, loggerFactory);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            // Stays on the renderer's dispatcher: the output is read there.
            var output = await renderer.RenderComponentAsync<TComponent>(ParameterView.FromDictionary(parameters))
                .ConfigureAwait(true);
            return output.ToHtmlString();
        }).ConfigureAwait(false);
    }
}
