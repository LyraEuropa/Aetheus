// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Text;
using Aetheus.Agent.Core.Services;
using Aetheus.Shared.Components.Servers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Servers;

/// <summary>The agent's own reader of the confirmation of a reboot order takes the number this backend sends and the name the
/// backends before it sent; an answer it cannot read is no confirmation.</summary>
public sealed class RebootOrderConfirmerReadTests
{
    [Theory]
    [InlineData("""{"allowed":true,"refusal":0}""", true, RebootOrderRefusal.None)]
    [InlineData("""{"allowed":true,"refusal":"None"}""", true, RebootOrderRefusal.None)]
    [InlineData("""{"allowed":false,"refusal":6}""", false, RebootOrderRefusal.ServerBusy)]
    [InlineData("""{"allowed":false,"refusal":"ServerBusy"}""", false, RebootOrderRefusal.ServerBusy)]
    public async Task TheAgent_ReadsANumberAndAName(string body, bool allowed, RebootOrderRefusal refusal)
    {
        var answer = await ConfirmAsync(body);

        Assert.Equal(new RebootOrderConfirmationDto { Allowed = allowed, Refusal = refusal }, answer);
    }

    [Theory]
    [InlineData("""{"allowed":true,"refusal":"NotAReason"}""")]
    [InlineData("""{"allowed":true,"refusal":true}""")]
    public async Task AnAnswerItCannotRead_IsNoConfirmation(string body) => Assert.Null(await ConfirmAsync(body));

    private static async Task<RebootOrderConfirmationDto?> ConfirmAsync(string body)
    {
        using var handler = new AnswerHandler(body);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("AetheusServer").Returns(_ =>
            new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("https://zz-backend.test/") });
        return await new RebootOrderConfirmer(factory, NullLogger<RebootOrderConfirmer>.Instance)
            .ConfirmAsync(42, TestContext.Current.CancellationToken);
    }

    private sealed class AnswerHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
    }
}
