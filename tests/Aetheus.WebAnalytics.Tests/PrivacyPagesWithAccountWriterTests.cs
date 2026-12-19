// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aetheus.WebAnalytics.Tests;

/// <summary>A host with an account preference writer: a signed-in refusal is a cookie-authenticated state
/// change, so the pages stay on Razor Pages and the refusal form's antiforgery token is validated.</summary>
public sealed partial class PrivacyPagesWithAccountWriterTests
{
    [Fact]
    public async Task WriterHost_RegistersAntiforgery()
    {
        await using var host = await StartAsync();

        Assert.NotNull(host.App.Services.GetService<IAntiforgery>());
    }

    [Fact]
    public async Task RefusalWithoutToken_IsRejected()
    {
        await using var host = await StartAsync(authenticated: true);
        using var client = host.App.GetTestClient();

        using var response = await client.PostAsync(
            "/privacy/audience-measurement",
            new FormUrlEncodedContent([]),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Writes);
    }

    [Fact]
    public async Task SignedInRefusalWithTheFormToken_CallsTheWriter()
    {
        await using var host = await StartAsync(authenticated: true);
        using var client = host.App.GetTestClient();

        using var page = await client.GetAsync("/privacy/audience-measurement", TestContext.Current.CancellationToken);
        var html = await page.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var token = TokenField().Match(html);
        Assert.True(token.Success, "The refusal form carries no antiforgery token.");
        var antiforgeryCookie = Assert.Single(
            page.Headers.GetValues("Set-Cookie"),
            cookie => cookie.StartsWith(".AspNetCore.Antiforgery.", StringComparison.Ordinal));

        using var post = new HttpRequestMessage(HttpMethod.Post, "/privacy/audience-measurement")
        {
            Content = new FormUrlEncodedContent([new("__RequestVerificationToken", token.Groups["value"].Value)])
        };
        post.Headers.Add("Cookie", antiforgeryCookie.Split(';')[0]);
        using var response = await client.SendAsync(post, TestContext.Current.CancellationToken);
        var confirmation = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([true], host.Writes);
        Assert.Contains("role=\"status\"", confirmation, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Notice_ListsTheAntiforgeryCookieOfTheRefusalForm()
    {
        await using var host = await StartAsync();
        using var client = host.App.GetTestClient();

        using var response = await client.GetAsync("/privacy", TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<code>.AspNetCore.Antiforgery.", html, StringComparison.Ordinal);
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"(?<value>[^\"]+)\"")]
    private static partial Regex TokenField();

    private static async Task<WriterHost> StartAsync(bool authenticated = false)
    {
        var writes = new List<bool>();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production
        });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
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
                options.AuthenticatedOptOutWriter = (_, optedOut) =>
                {
                    lock (writes)
                        writes.Add(optedOut);
                    return ValueTask.CompletedTask;
                };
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
        return new WriterHost(app, writes);
    }

    private sealed record WriterHost(WebApplication App, List<bool> Writes) : IAsyncDisposable
    {
        // Stopped before it is disposed, as a real host is: a running host disposed without a stop reports
        // the cancellation of its background services as "BackgroundService failed".
        public async ValueTask DisposeAsync()
        {
            await App.StopAsync(CancellationToken.None);
            await App.DisposeAsync();
        }
    }
}
