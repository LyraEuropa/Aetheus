// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aetheus.WebAnalytics.Tests;

/// <summary>A host without an account preference writer (the static server of a single-page application):
/// the two privacy pages are served without Razor Pages, so neither antiforgery nor DataProtection is
/// registered and no key ring is created at startup. The test host adds no DataProtection of its own.
/// In the environment collection: one test reads <c>Enabled=false</c> back.</summary>
[Collection(EnvironmentVariableCollection.Name)]
public sealed class AnonymousPrivacyPagesHostTests
{
    [Fact]
    public async Task EnabledHost_RegistersNoDataProtectionNoAntiforgeryAndNoMvc()
    {
        var logs = new CapturingLoggerProvider();
        await using var app = await StartAsync(_ => { }, logs);

        Assert.Null(app.Services.GetService<IDataProtectionProvider>());
        Assert.Null(app.Services.GetService<IAntiforgery>());
        Assert.Null(app.Services.GetService<IActionDescriptorCollectionProvider>());
        Assert.Empty(logs.Warnings);
    }

    [Fact]
    public async Task HostWithOnlyTheNotice_RegistersNoDataProtectionAndServesIt()
    {
        var logs = new CapturingLoggerProvider();
        await using var app = await StartAsync(options => options.Enabled = false, logs);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/privacy", TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Null(app.Services.GetService<IDataProtectionProvider>());
        Assert.Null(app.Services.GetService<IAntiforgery>());
        Assert.Empty(logs.Warnings);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains($"<h1>{Encode(PrivacyNoticeTranslations.Current.Title)}</h1>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"audience-measurement\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BothPages_AreServedWithTheirContent()
    {
        await using var app = await StartAsync(_ => { });
        using var client = app.GetTestClient();

        using var audience = await client.GetAsync("/privacy/audience-measurement", TestContext.Current.CancellationToken);
        var audienceHtml = await audience.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var notice = await client.GetAsync("/privacy", TestContext.Current.CancellationToken);
        var noticeHtml = await notice.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, audience.StatusCode);
        Assert.Equal("text/html; charset=utf-8", audience.Content.Headers.ContentType?.ToString());
        Assert.Contains($"<h1>{Encode(PrivacyTranslations.Current.Title)}</h1>", audienceHtml, StringComparison.Ordinal);
        Assert.Contains("<dd>Example Controller</dd>", audienceHtml, StringComparison.Ordinal);
        Assert.Contains("<form method=\"post\" action=\"/privacy/audience-measurement\">", audienceHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("__RequestVerificationToken", audienceHtml, StringComparison.Ordinal);
        Assert.Contains("href=\"/privacy\"", audienceHtml, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, notice.StatusCode);
        Assert.Contains($"<h1>{Encode(PrivacyNoticeTranslations.Current.Title)}</h1>", noticeHtml, StringComparison.Ordinal);
        Assert.Contains("<code>aetheus_analytics_optout</code>", noticeHtml, StringComparison.Ordinal);
        Assert.DoesNotContain(".AspNetCore.Antiforgery.", noticeHtml, StringComparison.Ordinal);
        Assert.Contains("href=\"/privacy/audience-measurement\"", noticeHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusalForm_PostsBackToTheRequestedAddressWithItsQuery()
    {
        await using var app = await StartAsync(_ => { });
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(
            "/privacy/audience-measurement?ui-culture=fr",
            TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Contains("action=\"/privacy/audience-measurement?ui-culture=fr\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OptOutForm_SetsTheRefusalCookieAndShowsTheConfirmation()
    {
        await using var app = await StartAsync(_ => { });
        using var client = app.GetTestClient();

        using var response = await client.PostAsync(
            "/privacy/audience-measurement",
            new FormUrlEncodedContent([]),
            TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith($"{AnalyticsPrivacyPolicy.OptOutCookieName}=1;", cookie, StringComparison.Ordinal);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"<p role=\"status\">{Encode(PrivacyTranslations.Current.Confirmed)}</p>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<form", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusalCookie_ShowsTheOptedOutStateOnTheNextVisit()
    {
        await using var app = await StartAsync(_ => { });
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/privacy/audience-measurement");
        request.Headers.Add("Cookie", $"{AnalyticsPrivacyPolicy.OptOutCookieName}=1");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("role=\"status\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<form", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SignedInRefusal_WithoutAWriter_IsNotImplemented()
    {
        await using var app = await StartAsync(_ => { }, authenticated: true);
        using var client = app.GetTestClient();

        using var response = await client.PostAsync(
            "/privacy/audience-measurement",
            new FormUrlEncodedContent([]),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task AudiencePageNotServed_AnswersNotFoundToGetAndPost()
    {
        // The notice keeps the routes mapped; the audience page is switched off.
        await using var app = await StartAsync(options => options.EnablePrivacyPage = false);
        using var client = app.GetTestClient();

        using var get = await client.GetAsync("/privacy/audience-measurement", TestContext.Current.CancellationToken);
        using var post = await client.PostAsync(
            "/privacy/audience-measurement",
            new FormUrlEncodedContent([]),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
        Assert.False(post.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task NoticeNotServed_AnswersNotFound()
    {
        await using var app = await StartAsync(options => options.ServerLogRetentionDays = 0);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/privacy", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static string Encode(string text) => System.Text.Encodings.Web.HtmlEncoder.Default.Encode(text);

    private static async Task<StartedHost> StartAsync(
        Action<AetheusWebAnalyticsOptions> extra,
        CapturingLoggerProvider? logs = null,
        bool authenticated = false)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production
        });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        if (logs is not null)
            builder.Logging.AddProvider(logs);
        builder.Services.AddAetheusWebAnalytics(
            new ConfigurationBuilder().Build(),
            options =>
            {
                options.Enabled = true;
                options.ApplicationId = 7;
                options.SiteId = "portfolio";
                options.IngestEndpoint = new Uri("https://aetheus.example/api/ingest/web-analytics/v1/events");
                options.IngestKey = "ingest";
                options.PseudonymizationKey = new string('0', 32);
                options.ExportIntervalMilliseconds = 10_000;
                options.EnablePrivacyPage = true;
                options.EnablePrivacyNoticePage = true;
                options.ControllerName = "Example Controller";
                options.Contact = "privacy@example.invalid";
                options.HostingDescription = "Self-hosted in the European Union";
                options.HostingProviderName = "Example Hosting SAS";
                options.HostingProviderCountry = "FR";
                options.ServerLogRetentionDays = 14;
                extra(options);
            });
        var app = builder.Build();
        if (authenticated)
        {
            app.Use(async (context, next) =>
            {
                context.User = new ClaimsPrincipal(
                    new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user-42")], "test"));
                await next(context);
            });
        }
        app.MapAetheusWebAnalytics();
        await app.StartAsync(TestContext.Current.CancellationToken);
        return new StartedHost(app);
    }
}
