// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Text;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Front.Tests.TestDoubles;

/// <summary>
/// A hub whose server answers the negotiation, then leaves the transport opening until the start is cancelled:
/// the state of a page left while its live connection opens. The connections are the real SignalR client, so a
/// disposal during the start surfaces as it does in the browser (E2E of 2026-12-23): an
/// <see cref="AggregateException"/> of <c>TransportFailedException</c>, not an
/// <see cref="OperationCanceledException"/>.
/// </summary>
internal sealed class HeldTransportHubConnectionFactory(AuthStateProvider auth, ILoggerFactory loggerFactory) : HubConnectionFactory(
    new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ApiBaseUrl"] = "http://test" }).Build(),
    auth,
    NullLogger<AuthDelegatingHandler>.Instance,
    loggerFactory: loggerFactory)
{
    private readonly StateSignal _changed = new();
    private readonly List<HubConnection> _created = [];
    private int _opening;

    public IReadOnlyList<HubConnection> Created
    {
        get { lock (_created) return [.. _created]; }
    }

    /// <summary>Completes once a transport is opening, which only a cancelled start ends.</summary>
    public Task WhenOpeningAsync() => _changed.WhenAsync(() => Volatile.Read(ref _opening) > 0, "a transport opening");

    public override HubConnection Create(string hubPath, IRetryPolicy? retryPolicy = null)
    {
        var connection = new HubConnectionBuilder()
            .WithUrl($"http://127.0.0.1:1/hubs/{hubPath}", options =>
                options.HttpMessageHandlerFactory = _ => new NegotiateThenHoldHandler(this))
            .Build();
        lock (_created) _created.Add(connection);
        return connection;
    }

    private sealed class NegotiateThenHoldHandler(HeldTransportHubConnectionFactory owner) : HttpMessageHandler
    {
        private const string Negotiation =
            """{"connectionId":"test","negotiateVersion":0,"availableTransports":[{"transport":"LongPolling","transferFormats":["Text","Binary"]}]}""";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.AbsolutePath.EndsWith("/negotiate", StringComparison.Ordinal) != true)
            {
                Interlocked.Increment(ref owner._opening);
                owner._changed.Pulse();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Negotiation, Encoding.UTF8, "application/json"),
                RequestMessage = request,
            };
        }
    }
}
