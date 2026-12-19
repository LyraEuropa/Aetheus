// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Playwright;

namespace Aetheus.E2E;

/// <summary>
/// Follows the requests of one page: when each started, when it finished, its status or failure. The browser
/// runs in a container whose files are gone after the run, so a failing wait carries this text in its message.
/// </summary>
internal sealed class PageRequestTrail
{
    private const int SlowMilliseconds = 1000;
    private const int ShownSlowRequests = 8;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    // The method and URL are read once, when the request starts: reading them later from the Playwright request,
    // while the page goes on, threw a NullReferenceException inside Describe (full suite of 2026-11-30, E2E
    // MobileRunLogs_ScrollInsideTheTerminal), which failed a test whose own checks had passed.
    private readonly ConcurrentDictionary<IRequest, Pending> _pending = new();
    private readonly ConcurrentQueue<Finished> _finished = new();

    public PageRequestTrail(IPage page)
    {
        page.Request += (_, request) =>
            _pending[request] = new Pending(_clock.ElapsedMilliseconds, request.Method, Shorten(request.Url));
        page.RequestFinished += (_, request) => Complete(request, "finished", null);
        page.RequestFailed += (_, request) => Complete(request, "failed", request.Failure);
        page.Response += (_, response) => _statuses[response.Request] = response.Status;
    }

    private readonly ConcurrentDictionary<IRequest, int> _statuses = new();

    private void Complete(IRequest request, string outcome, string? failure)
    {
        if (!_pending.TryRemove(request, out var pending)) return;
        _statuses.TryRemove(request, out var status);
        _finished.Enqueue(new Finished(
            pending.Method, pending.Url, pending.StartedAt, _clock.ElapsedMilliseconds - pending.StartedAt, status, outcome, failure));
    }

    public string Describe()
    {
        var now = _clock.ElapsedMilliseconds;
        var pending = _pending.Values.ToArray();
        var lines = new List<string> { $"requests at +{now} ms: {pending.Length} pending, {_finished.Count} done" };
        lines.AddRange(pending.OrderBy(p => p.StartedAt)
            .Select(p => $"  PENDING {now - p.StartedAt} ms {p.Method} {p.Url}"));
        var done = _finished.ToArray();
        lines.AddRange(done.Where(f => f.Outcome == "failed" || f.Status >= 400)
            .Select(f => $"  {f.Outcome.ToUpperInvariant()} {f.Status} {f.Method} {f.Url} {f.Failure}"));
        lines.AddRange(done.Where(f => f.Milliseconds >= SlowMilliseconds && f.Url.StartsWith("/api/", StringComparison.Ordinal))
            .OrderByDescending(f => f.Milliseconds).Take(ShownSlowRequests)
            .Select(f => $"  SLOW +{f.StartedAt} ms took {f.Milliseconds} ms {f.Method} {f.Url}"));
        return string.Join('\n', lines);
    }

    private static string Shorten(string url)
    {
        var uri = new Uri(url);
        return uri.PathAndQuery.Length > 140 ? uri.PathAndQuery[..140] : uri.PathAndQuery;
    }

    private sealed record Pending(long StartedAt, string Method, string Url);

    private sealed record Finished(
        string Method, string Url, long StartedAt, long Milliseconds, int Status, string Outcome, string? Failure);
}
