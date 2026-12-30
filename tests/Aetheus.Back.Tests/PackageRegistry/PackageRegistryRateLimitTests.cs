// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Aetheus.Back.Components.Auth;
using Aetheus.Back.Components.PersonalAccessTokens;
using Aetheus.Back.Configuration;
using Aetheus.Back.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.Tests.PackageRegistry;

/// <summary>D23-7c, through the real request pipeline with the limiter on: a validated registry credential has its own
/// allowance, a made-up one shares the allowance of its address.</summary>
public sealed class PackageRegistryRateLimitTests(CustomWebApplicationFactory baseFactory) : IClassFixture<CustomWebApplicationFactory>
{
    private const string Search = "/api/packages/nuget/v3/query";

    [Fact]
    public async Task AValidatedToken_IsNotRefusedForTheOtherCallersOfItsAddress_AMadeUpOneIs()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = baseFactory.WithWebHostBuilder(builder => builder.UseSetting("RateLimiting:Disabled", "false"));
        string token;
        using (var scope = factory.Services.CreateScope())
        {
            var admin = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.FirstAsync(ct);
            token = (await scope.ServiceProvider.GetRequiredService<IPersonalAccessTokenService>().CreateAsync(
                admin.Id, new CreatePersonalAccessTokenRequest { Name = "zz-rate", ExpirationDays = 1 }, ct)).PlaintextToken;
        }

        using var client = factory.CreateClient();
        // The address spends its whole allowance without a credential, as a restore without package source mapping does.
        for (var request = 0; request < BackendRuntimeDefaults.AuthenticatedUserRateLimit; request++)
            Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(client, null, ct));

        Assert.Equal(HttpStatusCode.TooManyRequests, await StatusAsync(client, null, ct));
        Assert.Equal(HttpStatusCode.TooManyRequests, await StatusAsync(client, PatConstants.TokenPrefix + "made-up", ct));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, token, ct));
    }

    private static async Task<HttpStatusCode> StatusAsync(HttpClient client, string? password, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Search);
        if (password is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("aetheus:" + password)));
        using var response = await client.SendAsync(request, ct);
        return response.StatusCode;
    }
}
