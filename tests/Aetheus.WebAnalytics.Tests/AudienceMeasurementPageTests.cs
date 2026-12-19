// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aetheus.WebAnalytics.Tests;

public sealed class AudienceMeasurementPageTests
{
    [Fact]
    public async Task AspNetCoreHost_ExplicitlyEnablesAndRendersConfiguredNotice()
    {
        var page = await GetPageAsync(_ => { });

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("Example Controller", page.Html, StringComparison.Ordinal);
        Assert.Contains("privacy@example.invalid", page.Html, StringComparison.Ordinal);
        Assert.Contains("Self-hosted in the European Union", page.Html, StringComparison.Ordinal);
        Assert.Contains("2026-07-23", page.Html, StringComparison.Ordinal);
        Assert.Contains("<form method=\"post\" action=\"/privacy/audience-measurement\">", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("cookie banner", page.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"<html lang=\"{PrivacyTranslations.CurrentLanguage}\">", page.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Page_StatesThePurposeAndLegalBasisTheNoticeFixes()
    {
        var page = await GetPageAsync(_ => { });

        var fixedText = PrivacyFixedTranslations.Current;
        Assert.Contains(System.Net.WebUtility.HtmlEncode(fixedText.Purpose), page.Html, StringComparison.Ordinal);
        Assert.Contains(System.Net.WebUtility.HtmlEncode(fixedText.LegalBasis), page.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TechnicalTelemetrySection_IsAbsentUnlessTheHostDeclaresIt()
    {
        var page = await GetPageAsync(_ => { });

        Assert.DoesNotContain("technical-telemetry", page.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TechnicalTelemetrySection_RendersTheFixedRetentionAndThePageHosting()
    {
        var page = await GetPageAsync(options =>
        {
            options.DeclareTechnicalTelemetry = true;
            options.HostingDescription = "Telemetry host in the European Union";
        });

        Assert.Contains("id=\"technical-telemetry\"", page.Html, StringComparison.Ordinal);
        Assert.Contains(
            System.Net.WebUtility.HtmlEncode(PrivacyFixedTranslations.Current.TelemetryRetention),
            page.Html,
            StringComparison.Ordinal);
        Assert.Contains("Telemetry host in the European Union", page.Html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ControllerName", "AETHEUS_WEB_ANALYTICS_CONTROLLER_NAME")]
    [InlineData("Contact", "AETHEUS_WEB_ANALYTICS_CONTACT")]
    [InlineData("HostingDescription", "AETHEUS_WEB_ANALYTICS_HOSTING_DESCRIPTION")]
    public async Task EnabledPage_WithoutAValue_IsNotServedAndOneWarningNamesTheVariable(
        string missing, string variable)
    {
        var logs = new CapturingLoggerProvider();

        var page = await GetPageAsync(
            options => typeof(AetheusWebAnalyticsOptions).GetProperty(missing)!.SetValue(options, string.Empty),
            logs);

        Assert.Equal(HttpStatusCode.NotFound, page.Status);
        Assert.False(page.Options.IsPrivacyPageServed);
        var warnings = logs.Warnings.Where(message => message.Contains(variable, StringComparison.Ordinal)).ToList();
        Assert.Single(warnings);
        Assert.Single(logs.Warnings);
    }

    [Fact]
    public async Task EnabledPage_WithEveryValue_LogsNoWarning()
    {
        var logs = new CapturingLoggerProvider();

        var page = await GetPageAsync(_ => { }, logs);

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Empty(logs.Warnings);
    }

    [Fact]
    public async Task IncompletePage_StaysUnservedWhenTheHostMapsRazorPagesItself()
    {
        var page = await GetPageAsync(
            options => options.Contact = string.Empty,
            mapRazorPagesInHost: true);

        Assert.Equal(HttpStatusCode.NotFound, page.Status);
    }

    [Fact]
    public async Task CompletePage_IsTheAntiforgeryFreeEndpointWhenTheHostMapsRazorPagesItself()
    {
        var page = await GetPageAsync(_ => { }, mapRazorPagesInHost: true);

        // No ambiguous match with the discovered page model, and no token: the anonymous endpoint answered.
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("<form method=\"post\" action=\"/privacy/audience-measurement\">", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("__RequestVerificationToken", page.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Page_IsNotServedUnlessExplicitlyEnabled()
    {
        var page = await GetPageAsync(options => options.EnablePrivacyPage = false);

        Assert.Equal(HttpStatusCode.NotFound, page.Status);
    }

    [Fact]
    public void PageSwitchedOffByTheApplication_IsNotServedEvenWhenComplete()
    {
        var options = CompleteOptions();
        options.EnablePrivacyPage = false;

        Assert.False(options.IsPrivacyPageServed);
        Assert.Empty(options.MissingPrivacyVariables);
    }

    private static AetheusWebAnalyticsOptions CompleteOptions()
    {
        var options = new AetheusWebAnalyticsOptions();
        Configure(options);
        return options;
    }

    private static void Configure(AetheusWebAnalyticsOptions options)
    {
        options.Enabled = true;
        options.ApplicationId = 7;
        options.SiteId = "portfolio";
        options.IngestEndpoint = new Uri("https://aetheus.example/api/ingest/web-analytics/v1/events");
        options.IngestKey = "ingest";
        options.PseudonymizationKey = new string('0', 32);
        options.EnablePrivacyPage = true;
        options.ControllerName = "Example Controller";
        options.Contact = "privacy@example.invalid";
        options.HostingDescription = "Self-hosted in the European Union";
        options.PrivacyNoticeVersion = "2026-07-23";
    }

    private static async Task<PageResult> GetPageAsync(
        Action<AetheusWebAnalyticsOptions> extra,
        ILoggerProvider? logs = null,
        bool mapRazorPagesInHost = false)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        // A host with its own Razor pages discovers the package's page models on the same routes.
        if (mapRazorPagesInHost)
            builder.Services.AddRazorPages().AddApplicationPart(typeof(AetheusWebAnalyticsOptions).Assembly);
        if (logs is not null)
        {
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(logs);
        }
        builder.Services.AddAetheusWebAnalytics(
            new ConfigurationBuilder().Build(),
            options =>
            {
                Configure(options);
                extra(options);
            });
        await using var app = builder.Build();
        app.MapAetheusWebAnalytics();
        if (mapRazorPagesInHost)
            app.MapRazorPages();
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(
            "/privacy/audience-measurement",
            TestContext.Current.CancellationToken);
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

    private sealed record PageResult(HttpStatusCode Status, string Html, AetheusWebAnalyticsOptions Options);
}
