// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Agent.Core.Operations;

/// <summary>
/// The memory, CPU and single heavy place scanners share on one server. A request that does not fit waits its turn:
/// each time a scanner ends, the waiting ones are read in their order of arrival and every one that fits starts, so a
/// waiting heavy scanner neither blocks a light one that fits nor loses its place to a later heavy one.
/// </summary>
internal sealed class ScannerResourceBudget(long memoryBytes, double cpus)
{
    internal const long CandidateMemoryBytes = 6656L * 1024 * 1024;
    internal const double CandidateCpus = 7.0;
    private const long HeavyMemoryBytes = 2L * 1024 * 1024 * 1024;
    private readonly object _sync = new();
    private readonly LinkedList<Request> _waiting = [];
    private readonly List<Request> _running = [];

    internal static ScannerResourceBudget Shared { get; } = new(CandidateMemoryBytes, CandidateCpus);

    /// <summary>Reserves the scanner's resources, waiting for them until <paramref name="ct"/> is cancelled.
    /// <paramref name="holder"/> names the scan to the ones that wait behind it (<see cref="DescribeHolders"/>);
    /// <paramref name="onWaiting"/> runs once, only when the resources are not free at once.</summary>
    internal async Task<IAsyncDisposable> AcquireAsync(
        ScannerManifestEntry scanner, CancellationToken ct, string? holder = null, Func<Task>? onWaiting = null)
    {
        var request = new Request(
            holder ?? scanner.Key, ParseMemory(scanner.Memory), ParseCpus(scanner.Cpus));
        if (request.Memory > memoryBytes || request.Cpus > cpus)
            throw new InvalidDataException(
                $"Scanner '{scanner.Key}' requests more than the candidate resource budget.");
        ct.ThrowIfCancellationRequested();

        lock (_sync)
        {
            _waiting.AddLast(request);
            AdmitWaiting();
        }
        await using var cancellation = ct.Register(() => Abandon(request, ct)).ConfigureAwait(false);
        try
        {
            if (!request.Admitted.Task.IsCompleted && onWaiting is not null)
                await onWaiting().ConfigureAwait(false);
            await request.Admitted.Task.ConfigureAwait(false);
        }
        catch
        {
            // Nobody will hold the reservation: a request that stayed queued, or was admitted meanwhile, leaves now.
            Release(request);
            throw;
        }
        return new Reservation(() => Release(request));
    }

    /// <summary>The scans that hold resources now, for the log of one that waits.</summary>
    internal string DescribeHolders()
    {
        lock (_sync)
            return _running.Count == 0 ? "none" : string.Join(", ", _running.Select(request => request.Holder));
    }

    // Under the lock.
    private void AdmitWaiting()
    {
        for (var node = _waiting.First; node is not null;)
        {
            var next = node.Next;
            if (Fits(node.Value))
            {
                _waiting.Remove(node);
                _running.Add(node.Value);
                node.Value.Admitted.SetResult();
            }
            node = next;
        }
    }

    private bool Fits(Request request) =>
        _running.Sum(running => running.Memory) + request.Memory <= memoryBytes
        && _running.Sum(running => running.Cpus) + request.Cpus <= cpus
        && !(IsHeavy(request) && _running.Exists(IsHeavy));

    private static bool IsHeavy(Request request) => request.Memory >= HeavyMemoryBytes;

    // A request leaves the queue once, admitted or abandoned, so an admitted one is never cancelled afterwards.
    private void Abandon(Request request, CancellationToken ct)
    {
        lock (_sync)
        {
            if (_waiting.Remove(request)) request.Admitted.SetCanceled(ct);
        }
    }

    private void Release(Request request)
    {
        lock (_sync)
        {
            if (!_running.Remove(request)) _waiting.Remove(request);
            AdmitWaiting();
        }
    }

    internal static long ParseMemory(string value)
    {
        var normalized = value.Trim().ToLowerInvariant();
        var suffixLength = normalized.EndsWith("gb", StringComparison.Ordinal) ? 2 : 1;
        var suffix = normalized[^suffixLength..];
        if (!double.TryParse(normalized[..^suffixLength], NumberStyles.Float, CultureInfo.InvariantCulture, out var amount)
            || amount <= 0)
            throw new InvalidDataException("Scanner memory must be a positive m, mb, g or gb value.");
        var factor = suffix switch
        {
            "m" or "mb" => 1024d * 1024,
            "g" or "gb" => 1024d * 1024 * 1024,
            _ => throw new InvalidDataException("Scanner memory must be expressed in m, mb, g or gb.")
        };
        return checked((long)Math.Ceiling(amount * factor));
    }

    private static double ParseCpus(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : throw new InvalidDataException("Scanner CPUs must be a positive number.");

    private sealed class Request(string holder, long memory, double cpus)
    {
        public string Holder { get; } = holder;
        public long Memory { get; } = memory;
        public double Cpus { get; } = cpus;
        public TaskCompletionSource Admitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Gives the resources back once, through the callback it is created with, so it does not depend
    /// on the budget that hands it out.</summary>
    private sealed class Reservation(Action release) : IAsyncDisposable
    {
        private int _released;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                release();
            return ValueTask.CompletedTask;
        }
    }
}
