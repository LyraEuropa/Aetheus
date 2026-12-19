// SPDX-License-Identifier: EUPL-1.2
using Polly.Timeout;

namespace Aetheus.Agent.Core.Services;

/// <summary>
/// Whether the control plane answers. An unreachable control plane (stopped, rebooting, network cut) is an
/// expected, recoverable state for an agent: it is said once when it starts (one Warning, no stack, naming the
/// server and the reason) and once when it ends (one Information line with the outage duration), instead of one
/// line per attempt from every worker. Fed by <see cref="ControlPlaneConnectivityHandler"/>, which sees the final
/// outcome of every request to the control plane; the workers skip their own line for such a failure.
/// A control plane that answers, even with an HTTP error, is reachable: that error is a real failure and is
/// logged by the caller as before.
/// </summary>
internal sealed class ControlPlaneConnectivity(
    TimeProvider timeProvider,
    IOptions<AetheusAgentOptions> options,
    ILogger<ControlPlaneConnectivity> logger)
{
    private readonly Lock _gate = new();
    private DateTimeOffset? _unreachableSince;

    internal bool IsReachable
    {
        get
        {
            lock (_gate)
                return _unreachableSince is null;
        }
    }

    internal void ReportAnswered()
    {
        TimeSpan outage;
        lock (_gate)
        {
            if (_unreachableSince is not { } since)
                return;
            outage = timeProvider.GetUtcNow() - since;
            _unreachableSince = null;
        }

        logger.LogInformation(
            "Control plane {ServerUrl} is reachable again after {Outage:c} unreachable",
            options.Value.ServerUrl, TimeSpan.FromSeconds(Math.Round(outage.TotalSeconds)));
    }

    internal void ReportUnreachable(Exception failure)
    {
        lock (_gate)
        {
            if (_unreachableSince is not null)
                return;
            _unreachableSince = timeProvider.GetUtcNow();
        }

        logger.LogWarning(
            "Control plane {ServerUrl} is unreachable ({Reason}); the agent keeps retrying and logs once when it answers again",
            options.Value.ServerUrl, Describe(failure));
    }

    /// <summary>True when the failure means the control plane did not answer at all: connection refused or
    /// not established, unknown host, or no answer within the resilience timeouts (also when the
    /// circuit breaker opened on such failures). A TLS failure is a configuration problem, not an outage.</summary>
    internal static bool IsUnreachable(Exception failure)
    {
        for (var current = failure; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case HttpRequestException { StatusCode: null, HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError }:
                case TimeoutRejectedException:
                    return true;
                case HttpRequestException:
                    return false;
            }
        }

        return false;
    }

    private static string Describe(Exception failure)
    {
        for (var current = failure; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException or TimeoutRejectedException)
                return current.Message;
        }

        return failure.Message;
    }
}

/// <summary>Outermost handler of the control-plane clients: reports the final outcome of each request (after
/// the resilience pipeline's retries) to <see cref="ControlPlaneConnectivity"/>, and rethrows unchanged.</summary>
internal sealed class ControlPlaneConnectivityHandler(ControlPlaneConnectivity connectivity) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ControlPlaneConnectivity.IsUnreachable(ex))
        {
            connectivity.ReportUnreachable(ex);
            throw;
        }

        connectivity.ReportAnswered();
        return response;
    }
}
