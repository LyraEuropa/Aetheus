// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;

namespace Aetheus.WebAnalytics.Tests;

/// <summary>
/// A started test host that is stopped before it is disposed, as a real host is. Disposing a running host
/// cancels its background services (the event export and the relay heartbeat) without a stop, and the host
/// then reports their ordinary cancellation as "BackgroundService failed".
/// </summary>
internal sealed class StartedHost(WebApplication app) : IAsyncDisposable
{
    public IServiceProvider Services => app.Services;

    public HttpClient GetTestClient() => app.GetTestClient();

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync(CancellationToken.None);
        await app.DisposeAsync();
    }
}
