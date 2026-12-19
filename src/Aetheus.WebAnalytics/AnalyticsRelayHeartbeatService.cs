// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aetheus.WebAnalytics;

/// <summary>Tells Aetheus every <see cref="Interval"/> (jittered) that this relay is up and reaches it, with the
/// same ingest key and HTTPS endpoint as the event export (O-14). A healthy site nobody visits then shows a
/// measured "online, 0 visitors" instead of "no data received"; a relay that stops sending lets Aetheus
/// fall back to its silent-chain signals. The heartbeat carries no visitor data, only the application id.
/// Not sent where the relay does not collect (<see cref="AetheusWebAnalyticsOptions.ProductionOnly"/> outside
/// production), so a development copy never claims the production site is measured.</summary>
internal sealed class AnalyticsRelayHeartbeatService(
    IHttpClientFactory httpClientFactory,
    AetheusWebAnalyticsOptions options,
    IHostEnvironment environment,
    ILogger<AnalyticsRelayHeartbeatService> logger,
    TimeProvider? timeProvider = null,
    Func<TimeSpan, TimeSpan>? jitter = null) : BackgroundService
{
    /// <summary>The period between two heartbeats; Aetheus keeps the count measured for three of them.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    /// <summary>The largest random shift of one heartbeat, so the relays of a fleet restarted together do not
    /// all post in the same second.</summary>
    internal static readonly TimeSpan MaximumJitter = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Func<TimeSpan, TimeSpan> _jitter = jitter ?? RandomJitter;
    private readonly AnalyticsIngestRefusal _refusal = new(timeProvider ?? TimeProvider.System);
    private bool _failing;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.ProductionOnly && !environment.IsProduction())
            return;
        // The first heartbeat leaves within the jitter of the start, then one per interval.
        var delay = Positive(_jitter(MaximumJitter) + MaximumJitter);
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(delay, _time, stoppingToken).ConfigureAwait(false);
            await SendAsync(stoppingToken).ConfigureAwait(false);
            delay = Positive(Interval + _jitter(MaximumJitter));
        }
    }

    /// <summary>The heartbeat endpoint next to the configured event endpoint (<c>.../v1/events</c> becomes
    /// <c>.../v1/heartbeat</c>); null when the event endpoint is not HTTPS or not an Aetheus event endpoint.</summary>
    internal static Uri? ResolveEndpoint(Uri? ingestEndpoint)
    {
        if (ingestEndpoint is null || !ingestEndpoint.IsAbsoluteUri || ingestEndpoint.Scheme != Uri.UriSchemeHttps
            || !ingestEndpoint.AbsolutePath.EndsWith("/v1/events", StringComparison.Ordinal))
            return null;
        return new Uri(ingestEndpoint, "heartbeat");
    }

    /// <summary>Posts one heartbeat; true when Aetheus accepted it.</summary>
    internal async Task<bool> SendAsync(CancellationToken ct)
    {
        var endpoint = ResolveEndpoint(options.IngestEndpoint);
        var key = options.IngestKey;
        if (endpoint is null || string.IsNullOrWhiteSpace(key) || _refusal.IsSuspended(key))
            return false;

        try
        {
            var client = httpClientFactory.CreateClient(AnalyticsExportService.HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = JsonContent.Create(new { schemaVersion = 1, applicationId = options.ApplicationId })
            };
            request.Headers.Add("x-aetheus-ingest-key", key);
            request.Headers.TryAddWithoutValidation("User-Agent", AnalyticsExportService.DescribeEmitter(options));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            return Observe(response.StatusCode, key, endpoint);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
            NoteFailure(exception, endpoint, null);
            return false;
        }
    }

    private bool Observe(HttpStatusCode status, string key, Uri endpoint)
    {
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            // The key is never written, only the endpoint, as the event export does.
            if (_refusal.NoteRefused(key))
                logger.LogWarning(
                    "Aetheus Web Analytics: {Endpoint} refused the ingest key of the relay heartbeat (HTTP {Status}); heartbeats are suspended for {PeriodMinutes} minutes",
                    endpoint.GetLeftPart(UriPartial.Path), (int)status, AnalyticsIngestRefusal.Backoff.TotalMinutes);
            return false;
        }

        if ((int)status is >= 200 and < 300)
        {
            _refusal.NoteAccepted();
            if (_failing)
                logger.LogInformation("Aetheus Web Analytics: the relay heartbeat reaches Aetheus again");
            _failing = false;
            return true;
        }

        NoteFailure(null, endpoint, (int)status);
        return false;
    }

    /// <summary>One warning when the heartbeat starts failing, not one every five minutes.</summary>
    private void NoteFailure(Exception? exception, Uri endpoint, int? status)
    {
        if (_failing)
            return;
        _failing = true;
        logger.LogWarning(
            exception,
            "Aetheus Web Analytics: the relay heartbeat to {Endpoint} failed (HTTP {Status}); Aetheus will show the audience as not measured until it succeeds",
            endpoint.GetLeftPart(UriPartial.Path), status?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none");
    }

    private static TimeSpan RandomJitter(TimeSpan maximum)
    {
        var milliseconds = (int)maximum.TotalMilliseconds;
        return TimeSpan.FromMilliseconds(RandomNumberGenerator.GetInt32(-milliseconds, milliseconds + 1));
    }

    private static TimeSpan Positive(TimeSpan delay) => delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
}
