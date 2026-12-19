// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Aetheus.WebAnalytics.Pages;

/// <summary>The general privacy notice (GDPR Article 13) on a host with an account preference writer. Every
/// value it shows comes from the resolved options or from the package code; it answers 404 while one of them
/// is missing. The markup is <see cref="PrivacyNoticeDocument"/>, shared with the anonymous endpoint of
/// <see cref="PrivacyPageEndpoints"/>.</summary>
public sealed class PrivacyNoticeModel(
    AetheusWebAnalyticsOptions options,
    IHostEnvironment environment,
    IOptions<AntiforgeryOptions> antiforgery) : PageModel
{
    public AetheusWebAnalyticsOptions Options => options;

    /// <summary>The measurement really runs here: switched on, and not held back by
    /// <see cref="AetheusWebAnalyticsOptions.ProductionOnly"/> outside production (the collect endpoint
    /// drops every event in that case).</summary>
    public bool MeasurementActive => PrivacyPageRenderer.IsMeasurementActive(options, environment);

    public string CountryCode => HostingCountry.Normalize(options.HostingProviderCountry);

    public string CountryName => HostingCountry.DisplayName(CountryCode);

    public bool HostedInEuropeanEconomicArea => HostingCountry.IsInEuropeanEconomicArea(CountryCode);

    /// <summary>The cookies the package itself may set on this site, then the host's own, without
    /// listing a name twice.</summary>
    public IReadOnlyList<NoticeCookie> Cookies { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync()
    {
        if (!options.IsPrivacyNoticeServed)
            return NotFound();
        // The refusal form of the audience-measurement page carries an antiforgery token on this host, so
        // ASP.NET Core sets its session cookie under the name the host's antiforgery options resolve.
        var antiforgeryCookie = antiforgery.Value.Cookie.Name;
        var listed = PrivacyPageRenderer.BuildNoticeCookies(options, antiforgeryCookie);
        Cookies = [.. listed.Select(cookie => new NoticeCookie(cookie.Name, cookie.Purpose, cookie.LifetimeDays))];
        var html = await PrivacyPageRenderer.RenderNoticeAsync(HttpContext, options, listed)
            .ConfigureAwait(false);
        return Content(html, PrivacyPageRenderer.HtmlContentType);
    }

    public sealed record NoticeCookie(string Name, string Purpose, int? LifetimeDays);
}
