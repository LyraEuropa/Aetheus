// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Text;
using Aetheus.Front.Components.Shared;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Aetheus.Front.Tests.Layout;

/// <summary>R-14: the menu link to the audience-measurement information page shows only when the static
/// host reports the page as enabled; a host without the endpoint shows no link.</summary>
public sealed class AudienceMeasurementMenuLinkTests : BunitContext
{
    [Theory]
    [InlineData("{\"enabled\":true,\"privacyPage\":true}", true)]
    [InlineData("{\"enabled\":true,\"privacyPage\":false}", false)]
    [InlineData("{\"enabled\":false}", false)]
    public void Link_ShowsOnlyWhenThePageIsEnabled(string configuration, bool expected)
    {
        Render(new HttpClient(new Handler(HttpStatusCode.OK, configuration)));

        var links = Render<AudienceMeasurementMenuLink>().FindAll("a[href='/privacy/audience-measurement']");

        Assert.Equal(expected, links.Count == 1);
    }

    [Fact]
    public void Link_IsAbsentWhenTheHostDoesNotServeTheConfiguration()
    {
        Render(new HttpClient(new Handler(HttpStatusCode.NotFound, string.Empty)));

        var cut = Render<AudienceMeasurementMenuLink>();

        Assert.Empty(cut.FindAll("a"));
    }

    private void Render(HttpClient client)
    {
        BunitTestHelper.RegisterServices(this);
        client.BaseAddress = new Uri("http://test/");
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => client);
        Services.AddSingleton(factory);
    }

    private sealed class Handler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
    }
}
