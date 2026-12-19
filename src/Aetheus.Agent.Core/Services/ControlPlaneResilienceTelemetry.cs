// SPDX-License-Identifier: EUPL-1.2
using Microsoft.Extensions.Http.Resilience;
using Polly;
using Polly.Telemetry;

namespace Aetheus.Agent.Core.Services;

/// <summary>
/// Severity of the standard resilience pipeline's per-attempt events on the control-plane client. While the
/// control plane does not answer at all, every attempt (retry, failed attempt, attempt timeout, circuit opened)
/// is an expected step of an outage that <see cref="ControlPlaneConnectivity"/> already reports once: those
/// events go to Debug instead of one Warning or Error with a stack per attempt. Any other outcome, an HTTP 5xx
/// or 429 the server did answer, keeps Polly's own severity. Other pipelines are left untouched.
/// </summary>
internal static class ControlPlaneResilienceTelemetry
{
    internal const string ClientName = "AetheusServer";

    // Microsoft.Extensions.Http.Resilience names the standard pipeline "{client}-standard".
    internal const string PipelineName = ClientName + "-standard";

    private const string AttemptTimeoutEvent = "OnTimeout";

    // Set by the retry and circuit-breaker predicates, which see each attempt's outcome before the events
    // describing it are reported.
    private static readonly ResiliencePropertyKey<bool> AttemptUnreachable = new("Aetheus.ControlPlane.AttemptUnreachable");

    internal static void MarkUnreachableAttempts(HttpStandardResilienceOptions options)
    {
        var retry = options.Retry.ShouldHandle;
        options.Retry.ShouldHandle = args =>
        {
            Mark(args.Context, args.Outcome);
            return retry(args);
        };

        var breaker = options.CircuitBreaker.ShouldHandle;
        options.CircuitBreaker.ShouldHandle = args =>
        {
            Mark(args.Context, args.Outcome);
            return breaker(args);
        };
    }

    internal static Func<SeverityProviderArguments, ResilienceEventSeverity> SeverityProvider(
        Func<SeverityProviderArguments, ResilienceEventSeverity>? next) => args =>
    {
        var severity = next?.Invoke(args) ?? args.Event.Severity;
        return severity is ResilienceEventSeverity.Warning or ResilienceEventSeverity.Error or ResilienceEventSeverity.Critical
            && string.Equals(args.Source.PipelineName, PipelineName, StringComparison.Ordinal)
            && IsUnreachableAttempt(args)
            ? ResilienceEventSeverity.Debug
            : severity;
    };

    // An attempt timeout means no answer in time: the final failure reaches the tracker as unreachable.
    private static bool IsUnreachableAttempt(SeverityProviderArguments args) =>
        string.Equals(args.Event.EventName, AttemptTimeoutEvent, StringComparison.Ordinal)
        || (args.Context.Properties.TryGetValue(AttemptUnreachable, out var unreachable) && unreachable);

    private static void Mark(ResilienceContext context, Outcome<HttpResponseMessage> outcome) =>
        context.Properties.Set(
            AttemptUnreachable,
            outcome.Exception is { } failure && ControlPlaneConnectivity.IsUnreachable(failure));
}
