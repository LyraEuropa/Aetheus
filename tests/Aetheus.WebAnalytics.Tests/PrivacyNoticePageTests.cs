// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aetheus.WebAnalytics.Tests;

[Collection(EnvironmentVariableCollection.Name)]
public sealed class PrivacyNoticePageTests
{
    [Fact]
    public async Task CompleteNotice_IsServedWithEveryConfiguredValue()
    {
        var page = await GetPageAsync(_ => { });

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("Example Controller", page.Html, StringComparison.Ordinal);
        Assert.Contains("privacy@example.invalid", page.Html, StringComparison.Ordinal);
        Assert.Contains("Example Hosting SAS", page.Text, StringComparison.Ordinal);
        Assert.Contains("(FR)", page.Html, StringComparison.Ordinal);
        Assert.Contains("2026-11-29", page.Html, StringComparison.Ordinal);
        Assert.Contains("id=\"audience-measurement\"", page.Html, StringComparison.Ordinal);
        Assert.Contains($"<html lang=\"{PrivacyTranslations.CurrentLanguage}\">", page.Html, StringComparison.Ordinal);
        Assert.True(page.Options.IsPrivacyNoticeServed);
    }

    [Fact]
    public async Task Notice_IsNotServedUnlessExplicitlyEnabled()
    {
        var logs = new CapturingLoggerProvider();

        var page = await GetPageAsync(options => options.EnablePrivacyNoticePage = false, logs);

        Assert.Equal(HttpStatusCode.NotFound, page.Status);
        Assert.False(page.Options.IsPrivacyNoticeServed);
        Assert.Empty(logs.Warnings);
    }

    [Theory]
    [InlineData("ControllerName", "AETHEUS_WEB_ANALYTICS_CONTROLLER_NAME")]
    [InlineData("Contact", "AETHEUS_WEB_ANALYTICS_CONTACT")]
    [InlineData("HostingProviderName", "AETHEUS_WEB_ANALYTICS_HOSTING_PROVIDER_NAME")]
    [InlineData("HostingProviderCountry", "AETHEUS_WEB_ANALYTICS_HOSTING_PROVIDER_COUNTRY")]
    public async Task EnabledNotice_WithoutAText_AnswersNotFoundAndOneWarningNamesTheVariable(
        string missing, string variable)
    {
        var logs = new CapturingLoggerProvider();

        var page = await GetPageAsync(
            options => typeof(AetheusWebAnalyticsOptions).GetProperty(missing)!.SetValue(options, string.Empty),
            logs);

        AssertUnservedWithSingleWarning(page, logs, variable);
    }

    [Fact]
    public async Task EnabledNotice_WithoutTheServerLogRetention_AnswersNotFoundAndNamesTheVariable()
    {
        var logs = new CapturingLoggerProvider();

        var page = await GetPageAsync(options => options.ServerLogRetentionDays = 0, logs);

        AssertUnservedWithSingleWarning(page, logs, "AETHEUS_WEB_ANALYTICS_SERVER_LOG_RETENTION_DAYS");
    }

    [Fact]
    public async Task EnabledNotice_WithACountryThatIsNotAnIsoCode_AnswersNotFound()
    {
        var logs = new CapturingLoggerProvider();

        var page = await GetPageAsync(options => options.HostingProviderCountry = "France", logs);

        AssertUnservedWithSingleWarning(page, logs, "AETHEUS_WEB_ANALYTICS_HOSTING_PROVIDER_COUNTRY");
    }

    [Fact]
    public async Task EnabledNotice_WithAnIncompleteHostCookie_AnswersNotFoundAndNamesTheEntry()
    {
        var logs = new CapturingLoggerProvider();

        var page = await GetPageAsync(
            options => options.HostCookies = [new PrivacyNoticeCookie { Name = ".AspNetCore.Culture" }],
            logs);

        AssertUnservedWithSingleWarning(page, logs, "HostCookies[0]");
    }

    [Fact]
    public async Task EveryMissingValue_IsListedInTheSingleWarning()
    {
        var logs = new CapturingLoggerProvider();

        var page = await GetPageAsync(
            options =>
            {
                options.ControllerName = string.Empty;
                options.Contact = string.Empty;
                options.HostingProviderName = string.Empty;
                options.HostingProviderCountry = string.Empty;
                options.ServerLogRetentionDays = 0;
            },
            logs);

        Assert.Equal(HttpStatusCode.NotFound, page.Status);
        var warning = Assert.Single(logs.Warnings, item => item.Contains("privacy notice", StringComparison.Ordinal));
        foreach (var variable in new[]
                 {
                     "AETHEUS_WEB_ANALYTICS_CONTROLLER_NAME", "AETHEUS_WEB_ANALYTICS_CONTACT",
                     "AETHEUS_WEB_ANALYTICS_HOSTING_PROVIDER_NAME", "AETHEUS_WEB_ANALYTICS_HOSTING_PROVIDER_COUNTRY",
                     "AETHEUS_WEB_ANALYTICS_SERVER_LOG_RETENTION_DAYS"
                 })
            Assert.Contains(variable, warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IncompleteNotice_StaysUnservedWhenTheHostMapsRazorPagesItself()
    {
        var page = await GetPageAsync(options => options.Contact = string.Empty, mapRazorPagesInHost: true);

        Assert.Equal(HttpStatusCode.NotFound, page.Status);
    }

    [Fact]
    public async Task RetentionNumbersShown_AreTheOptions()
    {
        var page = await GetPageAsync(options =>
        {
            options.DetailedRetentionDays = 45;
            options.SessionRetentionDays = 120;
            options.AggregateRetentionMonths = 14;
            options.ServerLogRetentionDays = 52;
        });

        Assert.Contains("id=\"detailed-retention\">45<", page.Html, StringComparison.Ordinal);
        Assert.Contains("id=\"session-retention\">120<", page.Html, StringComparison.Ordinal);
        Assert.Contains("id=\"aggregate-retention\">14<", page.Html, StringComparison.Ordinal);
        Assert.Contains("id=\"server-log-retention\">52<", page.Html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("US")]
    [InlineData("ch")]
    [InlineData("GB")]
    public async Task CountryOutsideTheEea_ShowsTheTransferSentence(string country)
    {
        var page = await GetPageAsync(options => options.HostingProviderCountry = country);

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("id=\"transfer\"", page.Html, StringComparison.Ordinal);
        Assert.Contains(PrivacyNoticeTranslations.Current.Transfer, page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"data-in-eea\"", page.Html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("FR")]
    [InlineData("de")]
    [InlineData("NO")]
    public async Task CountryInsideTheEea_StatesTheDataStaysThere(string country)
    {
        var page = await GetPageAsync(options => options.HostingProviderCountry = country);

        Assert.Contains("id=\"data-in-eea\"", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"transfer\"", page.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeclaredHostCookies_AreRenderedAndEncoded()
    {
        var page = await GetPageAsync(options => options.HostCookies =
        [
            new PrivacyNoticeCookie { Name = ".AspNetCore.Culture", Purpose = "Remembers the language <b>&</b>", LifetimeDays = 365 },
            new PrivacyNoticeCookie { Name = "<script>alert(1)</script>", Purpose = "Session cookie" }
        ]);

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("<code>.AspNetCore.Culture</code>", page.Html, StringComparison.Ordinal);
        Assert.Contains("Remembers the language &lt;b&gt;&amp;&lt;/b&gt;", page.Html, StringComparison.Ordinal);
        Assert.Contains("Remembers the language <b>&</b>", page.Text, StringComparison.Ordinal);
        Assert.Contains("<td>365</td>", page.Html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>alert(1)</script>", page.Html, StringComparison.Ordinal);
        Assert.Contains($"<td>{PrivacyNoticeTranslations.Current.CookieSession}</td>", page.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PackageCookies_AreListedWithTheirRealNameAndLifetime()
    {
        var page = await GetPageAsync(options => options.EnablePrivacyPage = true);

        Assert.Contains("<code>aetheus_analytics_optout</code>", page.Html, StringComparison.Ordinal);
        Assert.Contains(
            $"<td>{AetheusWebAnalyticsDefaults.OptOutCookieLifetimeDays.ToString(CultureInfo.InvariantCulture)}</td>",
            page.Html,
            StringComparison.Ordinal);
        // Without an account preference writer the refusal form carries no token, so no antiforgery cookie
        // is set or listed (the writer case is in PrivacyPagesWithAccountWriterTests).
        Assert.DoesNotContain(".AspNetCore.Antiforgery.", page.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteNotice_IsTheAntiforgeryFreeEndpointWhenTheHostMapsRazorPagesItself()
    {
        var page = await GetPageAsync(options => options.EnablePrivacyPage = true, mapRazorPagesInHost: true);

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.DoesNotContain(".AspNetCore.Antiforgery.", page.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HostCookieWithThePackageCookieName_IsListedOnce()
    {
        var page = await GetPageAsync(options => options.HostCookies =
            [new PrivacyNoticeCookie { Name = "aetheus_analytics_optout", Purpose = "Duplicate", LifetimeDays = 1 }]);

        Assert.Single(System.Text.RegularExpressions.Regex.Matches(page.Html, "<code>aetheus_analytics_optout</code>"));
        Assert.DoesNotContain("Duplicate", page.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoticeAndAudiencePage_LinkToEachOtherWhenBothAreServed()
    {
        var notice = await GetPageAsync(options => options.EnablePrivacyPage = true);
        var audience = await GetPageAsync(options => options.EnablePrivacyPage = true, path: "/privacy/audience-measurement");

        Assert.Contains("href=\"/privacy/audience-measurement\"", notice.Html, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, audience.Status);
        Assert.Contains("href=\"/privacy\"", audience.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoticeWithoutTheAudiencePage_DoesNotLinkToIt()
    {
        var page = await GetPageAsync(_ => { });

        Assert.DoesNotContain("href=\"/privacy/audience-measurement\"", page.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoticeOfASiteWithoutMeasurement_IsServedAndLeavesTheMeasurementOut()
    {
        var page = await GetPageAsync(options => options.Enabled = false);

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.DoesNotContain("id=\"audience-measurement\"", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("aetheus_analytics_optout", page.Html, StringComparison.Ordinal);
        Assert.Contains(PrivacyNoticeTranslations.Current.NoCookies, page.Text, StringComparison.Ordinal);
        Assert.Contains("id=\"access-logs\"", page.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MeasurementHeldBackOutsideProduction_IsNotDescribed()
    {
        var page = await GetPageAsync(_ => { }, environment: Environments.Development);

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.DoesNotContain("id=\"audience-measurement\"", page.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TechnicalTelemetry_IsDescribedOnlyWhenDeclared()
    {
        var without = await GetPageAsync(_ => { });
        var with = await GetPageAsync(options => options.DeclareTechnicalTelemetry = true);

        Assert.DoesNotContain("id=\"technical-telemetry\"", without.Html, StringComparison.Ordinal);
        Assert.Contains("id=\"technical-telemetry\"", with.Html, StringComparison.Ordinal);
        Assert.Contains(PrivacyFixedTranslations.Current.TelemetryRetention, with.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DoNotTrackSentence_FollowsTheOption()
    {
        var honoured = await GetPageAsync(_ => { });
        var ignored = await GetPageAsync(options => options.HonorDoNotTrack = false);

        var sentence = PrivacyNoticeTranslations.Current.AudienceDoNotTrack;
        Assert.Contains(sentence, honoured.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(sentence, ignored.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Notice_IsRenderedInTheVisitorLanguage()
    {
        // The host's request localization sets the UI culture from Accept-Language, as on a real site.
        var page = await GetPageAsync(_ => { }, acceptLanguage: "fr-FR");

        Assert.Contains("<html lang=\"fr\">", page.Html, StringComparison.Ordinal);
        Assert.Contains("Politique de confidentialité", page.Text, StringComparison.Ordinal);
        Assert.Contains("article 77 du RGPD", page.Text, StringComparison.Ordinal);
    }

    private static void AssertUnservedWithSingleWarning(PageResult page, CapturingLoggerProvider logs, string variable)
    {
        Assert.Equal(HttpStatusCode.NotFound, page.Status);
        Assert.False(page.Options.IsPrivacyNoticeServed);
        var warning = Assert.Single(logs.Warnings);
        Assert.Contains("privacy notice", warning, StringComparison.Ordinal);
        Assert.Contains(variable, warning, StringComparison.Ordinal);
    }


    private static void Configure(AetheusWebAnalyticsOptions options)
    {
        options.Enabled = true;
        options.ApplicationId = 7;
        options.SiteId = "portfolio";
        options.IngestEndpoint = new Uri("https://aetheus.example/api/ingest/web-analytics/v1/events");
        options.IngestKey = "ingest";
        options.PseudonymizationKey = new string('0', 32);
        options.EnablePrivacyNoticePage = true;
        options.ControllerName = "Example Controller";
        options.Contact = "privacy@example.invalid";
        options.HostingDescription = "Self-hosted in the European Union";
        options.HostingProviderName = "Example Hosting SAS";
        options.HostingProviderCountry = "FR";
        options.ServerLogRetentionDays = 14;
    }

    private static async Task<PageResult> GetPageAsync(
        Action<AetheusWebAnalyticsOptions> extra,
        CapturingLoggerProvider? logs = null,
        bool mapRazorPagesInHost = false,
        string environment = "Production",
        string path = "/privacy",
        string? acceptLanguage = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        // A host with its own Razor pages discovers the package's page models on the same routes.
        if (mapRazorPagesInHost)
            builder.Services.AddRazorPages().AddApplicationPart(typeof(AetheusWebAnalyticsOptions).Assembly);
        builder.Logging.ClearProviders();
        if (logs is not null)
            builder.Logging.AddProvider(logs);
        builder.Services.AddAetheusWebAnalytics(
            new ConfigurationBuilder().Build(),
            options =>
            {
                Configure(options);
                extra(options);
            });
        await using var app = builder.Build();
        if (acceptLanguage is not null)
            app.UseRequestLocalization(new RequestLocalizationOptions()
                .SetDefaultCulture("en")
                .AddSupportedCultures("en", "fr-FR")
                .AddSupportedUICultures("en", "fr-FR"));
        app.MapAetheusWebAnalytics();
        if (mapRazorPagesInHost)
            app.MapRazorPages();
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = app.GetTestClient();

        if (acceptLanguage is not null)
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(acceptLanguage);
        using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var result = new PageResult(
            response.StatusCode,
            html,
            app.Services.GetRequiredService<AetheusWebAnalyticsOptions>());
        // Stopped before it is disposed, as a real host is: a running host disposed without a stop reports
        // the cancellation of its background services as "BackgroundService failed".
        await app.StopAsync(TestContext.Current.CancellationToken);
        return result;
    }

    /// <summary><see cref="Html"/> is the raw response (to check encoding); <see cref="Text"/> is the
    /// same markup HTML-decoded, so a translated sentence matches whatever characters Razor's encoder
    /// escaped.</summary>
    private sealed record PageResult(HttpStatusCode Status, string Html, AetheusWebAnalyticsOptions Options)
    {
        public string Text => WebUtility.HtmlDecode(Html);
    }
}
