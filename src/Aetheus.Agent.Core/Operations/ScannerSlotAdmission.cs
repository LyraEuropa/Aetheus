// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Agent.Core.Operations;

/// <summary>Obtains a scanner's place in the resource budget of this server, within a bounded wait that is said in the
/// task log and published as <c>scanner.budget.wait</c>.</summary>
internal sealed class ScannerSlotAdmission(ScannerResourceBudget budget, TimeProvider timeProvider)
{
    /// <summary>The reservation and the time it took. The reservation is null when no slot came free within
    /// <paramref name="limitSeconds"/> seconds; <see cref="ScannerSlot.Refusal"/> then says so.</summary>
    internal async Task<ScannerSlot> AcquireAsync(
        ScannerManifestEntry scanner,
        int runId,
        IReadOnlyDictionary<string, string> environment,
        int limitSeconds,
        Func<string, TaskLogLevel, Task> onOutput,
        CancellationToken ct)
    {
        await onOutput(
            $"Scanner resource request: memory={scanner.Memory}, cpus={scanner.Cpus}; " +
            "candidate budget=6.5 Go/7CPU, at most one heavy scanner.",
            TaskLogLevel.Info).ConfigureAwait(false);
        var server = ScannerOperationSupport.Value(environment, "AGENT_NAME") is { Length: > 0 } name
            ? name
            : Environment.MachineName;
        var startedAt = timeProvider.GetTimestamp();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(limitSeconds), timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        IAsyncDisposable reservation;
        try
        {
            reservation = await budget.AcquireAsync(
                scanner, linked.Token, $"{scanner.Key} of run {runId}",
                () => onOutput(
                    $"Waiting for a scanner slot on {server}, {limitSeconds} s at most, not counted in the scan's time limit. " +
                    $"Running: {budget.DescribeHolders()}.",
                    TaskLogLevel.Info)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            var elapsed = timeProvider.GetElapsedTime(startedAt);
            await PublishWaitAsync(elapsed, onOutput).ConfigureAwait(false);
            return new ScannerSlot(null, elapsed,
                string.Create(CultureInfo.InvariantCulture, $"Scanner not started: waited {elapsed.TotalSeconds:0} s for a scanner slot on {server}") +
                $" (limit {limitSeconds} s). Running: {budget.DescribeHolders()}.");
        }

        var waited = timeProvider.GetElapsedTime(startedAt);
        try
        {
            await PublishWaitAsync(waited, onOutput).ConfigureAwait(false);
            await onOutput(
                $"Scanner resource budget admitted {scanner.Key} after {waited.TotalSeconds:0.###}s.",
                TaskLogLevel.Info).ConfigureAwait(false);
        }
        catch
        {
            await reservation.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return new ScannerSlot(reservation, waited, null);
    }

    private static Task PublishWaitAsync(TimeSpan waited, Func<string, TaskLogLevel, Task> onOutput) => onOutput(
        "##aetheus[pipelinemetric key=scanner.budget.wait;type=Duration;unit=s]" +
        waited.TotalSeconds.ToString("0.######", CultureInfo.InvariantCulture),
        TaskLogLevel.Info);
}

internal sealed record ScannerSlot(IAsyncDisposable? Reservation, TimeSpan Waited, string? Refusal);
