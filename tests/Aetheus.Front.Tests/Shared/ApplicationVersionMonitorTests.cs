// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Text;
using Aetheus.Front.Tests.TestDoubles;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Aetheus.Front.Tests.Shared;

/// <summary>
/// The periodic check of the deployed version (layout): whatever one check meets, the loop goes on, so a
/// reader is still told when a new version is deployed. Runs on a simulated clock: each pass arms one
/// timer of <see cref="ApplicationVersionMonitor.Interval"/>, the test moves the clock once it is armed.
/// </summary>
public sealed class ApplicationVersionMonitorTests
{
    private readonly ObservedFakeClock _clock = new(DateTimeOffset.UnixEpoch);
    private readonly RecordingLogger _log = new();
    private int _announcements;

    public static TheoryData<string> UnexpectedFailures() => ["callback-bug", "cancelled-while-alive"];

    [Theory]
    [MemberData(nameof(UnexpectedFailures))]
    public async Task AnUnexpectedFailureOfOneCheck_IsLoggedAsAWarning_AndTheNextIntervalChecksAgain(string failure)
    {
        Exception thrown = failure == "callback-bug"
            ? new InvalidDataException("the banner callback failed")
            : new OperationCanceledException("cancelled by something else than the monitor");
        using var monitor = Monitor(() => ++_announcements == 1 ? Task.FromException(thrown) : Task.CompletedTask);

        monitor.Start();
        await NextPassAsync(1);
        // Either the warning comes, or the loop died with the failure: the test cannot hang on a dead loop.
        await Task.WhenAny(_log.WhenLoggedAsync(line => line.Level == LogLevel.Warning, "the warning"), monitor.Running);
        Assert.False(monitor.Running.IsCompleted, $"the loop ended ({monitor.Running.Status}): {monitor.Running.Exception}");
        var warning = Assert.Single(_log.Entries, line => line.Level == LogLevel.Warning);
        Assert.Same(thrown, warning.Exception);

        await NextPassAsync(2);
        await HangGuard.AwaitAsync(monitor.Running, "the second check announcing the new version");

        Assert.Equal(2, _announcements);
        Assert.True(monitor.Running.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task AnUnreachableServer_IsLoggedAtDebug_AndTheNextIntervalChecksAgain()
    {
        var reads = 0;
        using var monitor = Monitor(() => { _announcements++; return Task.CompletedTask; },
            () => ++reads == 1 ? throw new HttpRequestException("server restarting") : """{"App":{"Version":"2.0"}}""");

        monitor.Start();
        await NextPassAsync(1);
        await Task.WhenAny(_log.WhenLoggedAsync(line => line.Exception is HttpRequestException, "the read failure"), monitor.Running);
        Assert.Equal(LogLevel.Debug, Assert.Single(_log.Entries).Level);

        await NextPassAsync(2);
        await HangGuard.AwaitAsync(monitor.Running, "the second check");

        Assert.Equal(1, _announcements);
        Assert.True(monitor.Running.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Dispose_EndsTheLoop_WithoutALogLine()
    {
        var monitor = Monitor(() => { _announcements++; return Task.CompletedTask; });
        monitor.Start();
        await _clock.WhenArmedAsync(ApplicationVersionMonitor.Interval, 1);

        monitor.Dispose();
        await HangGuard.AwaitAsync(monitor.Running, "the loop ending on dispose");

        Assert.True(monitor.Running.IsCompletedSuccessfully);
        Assert.Equal(0, _announcements);
        Assert.Empty(_log.Entries);
    }

    private async Task NextPassAsync(int pass)
    {
        await _clock.WhenArmedAsync(ApplicationVersionMonitor.Interval, pass);
        _clock.Advance(ApplicationVersionMonitor.Interval);
    }

    private ApplicationVersionMonitor Monitor(Func<Task> onNewVersion, Func<string>? settings = null)
    {
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new SettingsHandler(settings ?? (() => """{"App":{"Version":"2.0"}}"""))));
        return new ApplicationVersionMonitor(http, new Uri("http://test/"), "1.0", onNewVersion, _log, _clock);
    }

    private sealed class SettingsHandler(Func<string> settings) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(settings(), Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
    }
}
