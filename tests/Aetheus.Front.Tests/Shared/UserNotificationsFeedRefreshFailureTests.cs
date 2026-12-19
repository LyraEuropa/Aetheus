// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Tests.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aetheus.Front.Tests.Shared;

/// <summary>
/// The refresh a push starts is not awaited (the hub message loop must not be held): a failure the read
/// does not expect, here a subscriber of the feed that throws, must still leave a Warning instead of
/// vanishing with an unobserved task, and the next push refreshes again.
/// </summary>
public sealed class UserNotificationsFeedRefreshFailureTests : BunitContext
{
    private readonly RecordingLogger _log = new();
    private readonly ObservedFakeClock _clock = new(DateTimeOffset.UnixEpoch);
    private readonly UserNotificationsFeed _feed;
    private int _unread = 3;

    public UserNotificationsFeedRefreshFailureTests()
    {
        var handler = BunitTestHelper.RegisterServices(this);
        handler.SetAsyncJsonResponse(HttpMethod.Get, "api/notifications/me/unread-count", _ => Task.FromResult(_unread));
        handler.SetPaginatedJsonResponse(HttpMethod.Get, "api/notifications/me?", new List<NotificationDeliveryDto>());
        _feed = new UserNotificationsFeed(
            Services.GetRequiredService<ApiClient>(),
            Services.GetRequiredService<AuthStateProvider>(),
            _clock,
            new Logger<UserNotificationsFeed>(_log.AsFactory()));
    }

    [Fact]
    public async Task APushRefreshThatFailsUnexpectedly_IsLoggedAsAWarning_AndTheNextPushRefreshesAgain()
    {
        var window = TimeSpan.FromMilliseconds(UserNotificationsFeed.PushCoalesceMilliseconds);
        var subscriberBug = new InvalidDataException("a subscriber of the feed failed");
        var changes = 0;
        _feed.OnChanged += () =>
        {
            if (++changes == 1) throw subscriberBug;
        };

        _feed.RefreshFromPush();
        await _clock.WhenArmedAsync(window, 1);
        _clock.Advance(window);
        await _log.WhenLoggedAsync(line => line.Level == LogLevel.Warning, "the warning of the failed push refresh");

        var warning = Assert.Single(_log.Entries, line => line.Level == LogLevel.Warning);
        Assert.Same(subscriberBug, warning.Exception);
        Assert.Contains("push", warning.Message, StringComparison.Ordinal);

        _unread = 5;
        var changed = new StateSignal();
        _feed.OnChanged += changed.Pulse;
        _feed.RefreshFromPush();
        await _clock.WhenArmedAsync(window, 2);
        _clock.Advance(window);
        await changed.WhenAsync(() => _feed.UnreadCount == 5, "the refresh of the next push");
        Assert.Single(_log.Entries, line => line.Level == LogLevel.Warning);
    }
}
