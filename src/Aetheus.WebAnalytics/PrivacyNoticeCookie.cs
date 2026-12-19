// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.WebAnalytics;

/// <summary>A cookie the host application sets itself and declares on the privacy notice (for example
/// the culture cookie or the antiforgery cookie of its own forms). Bound from
/// <c>Aetheus:WebAnalytics:HostCookies</c> or set in the <c>configure</c> callback. The purpose is shown
/// as written, in every language of the page. The notice lists the cookies the package sets itself in
/// the same shape, ahead of the host's.</summary>
public sealed class PrivacyNoticeCookie
{
    /// <summary>Exact cookie name, for example <c>.AspNetCore.Culture</c>.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>What the cookie is for, in the site's own words.</summary>
    public string Purpose { get; set; } = string.Empty;

    /// <summary>Lifetime in days; <see langword="null"/> for a cookie that ends with the browsing
    /// session.</summary>
    public int? LifetimeDays { get; set; }

    internal bool IsComplete =>
        !string.IsNullOrWhiteSpace(Name)
        && !string.IsNullOrWhiteSpace(Purpose)
        && LifetimeDays is null or > 0;
}
