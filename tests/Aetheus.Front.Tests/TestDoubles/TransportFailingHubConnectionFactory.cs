// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Text;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Front.Tests.TestDoubles;

/// <summary>
/// A hub whose server answers the negotiation, then fails the way the E2E of 2026-11-25 met it: either
/// every transport it offers fails to connect (the real SignalR client then throws an
/// <see cref="AggregateException"/> of <c>TransportFailedException</c>), or it offers none at all
/// (<c>NoTransportSupportedException</c>). The connections are the real SignalR client; only the HTTP
/// handler under them is scripted, so the exception reaching the caller has the shape production sees.
/// </summary>
internal sealed class TransportFailingHubConnectionFactory(
    AuthStateProvider auth, ILoggerFactory loggerFactory, bool offerNoTransport = false) : HubConnectionFactory(
    new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ApiBaseUrl"] = "http://test" }).Build(),
    auth,
    NullLogger<AuthDelegatingHandler>.Instance,
    loggerFactory: loggerFactory)
{
    public override HubConnection Create(string hubPath, IRetryPolicy? retryPolicy = null) =>
        new HubConnectionBuilder()
            .WithUrl($"http://127.0.0.1:1/hubs/{hubPath}", options =>
                options.HttpMessageHandlerFactory = _ => new NegotiateThenFailHandler(offerNoTransport))
            .Build();

    private sealed class NegotiateThenFailHandler(bool offerNoTransport) : HttpMessageHandler
    {
        private const string LongPollingAndServerSentEvents =
            """[{"transport":"LongPolling","transferFormats":["Text","Binary"]},{"transport":"ServerSentEvents","transferFormats":["Text"]}]""";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.AbsolutePath.EndsWith("/negotiate", StringComparison.Ordinal) != true)
                return Task.FromException<HttpResponseMessage>(new HttpRequestException("Test: the transport cannot connect"));

            var transports = offerNoTransport ? "[]" : LongPollingAndServerSentEvents;
            var body = $$"""{"connectionId":"test","negotiateVersion":0,"availableTransports":{{transports}}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }
}
