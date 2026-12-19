// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aetheus.Front.Tests.Shared;

/// <summary>
/// A live refresh of the web analytics view that cannot be read keeps the figures on screen, but no longer
/// silently: the view says they are not refreshed and the failure is logged at Information level.
/// </summary>
public sealed class AppWebAnalyticsStaleRefreshTests : BunitContext
{
    private const string SummaryUrl = "api/appmonitoring/apps/5/web-analytics?days=30";
    private readonly BunitTestHelper.TestHandler _handler;
    private readonly CapturingLogger _logger = new();

    public AppWebAnalyticsStaleRefreshTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        Services.AddSingleton<ILogger<AppWebAnalyticsView>>(_logger);
    }

    [Fact]
    public async Task AFailedLiveRefresh_KeepsTheFigures_SaysTheyAreNotRefreshed_AndLogsIt()
    {
        _handler.SetJsonResponse(SummaryUrl, new AppWebAnalyticsSummaryDto { UniqueVisitorsToday = 3 });
        var cut = Render<AppWebAnalyticsView>(parameters => parameters
            .Add(component => component.AppId, 5)
            .Add(component => component.ProjectId, 8));
        cut.WaitForAssertion(() => Assert.Contains(">3<", cut.Markup));
        Assert.DoesNotContain("WebAnalyticsNotRefreshed", cut.Markup);

        _handler.SetResponse(SummaryUrl, HttpStatusCode.ServiceUnavailable);
        await cut.Instance.LiveFeed!.OnEventAsync(8);

        cut.WaitForAssertion(() =>
        {
            Assert.True(cut.Instance.IsStale);
            Assert.Contains(">3<", cut.Markup);
            Assert.Contains("WebAnalyticsNotRefreshed", cut.Markup);
            Assert.DoesNotContain("LoadFailed", cut.Markup);
        });
        var entry = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("app 5", entry.Message, StringComparison.Ordinal);

        _handler.SetJsonResponse(SummaryUrl, new AppWebAnalyticsSummaryDto { UniqueVisitorsToday = 4 });
        await cut.Instance.LiveFeed!.OnEventAsync(8);

        cut.WaitForAssertion(() =>
        {
            Assert.False(cut.Instance.IsStale);
            Assert.Contains(">4<", cut.Markup);
            Assert.DoesNotContain("WebAnalyticsNotRefreshed", cut.Markup);
        });
    }

    private sealed class CapturingLogger : ILogger<AppWebAnalyticsView>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
