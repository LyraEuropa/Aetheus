// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Notifications;
using Bunit;
using OmniEurope.Blazor.Components;

namespace Aetheus.Front.Tests.Pages.Notifications;

/// <summary>The severity of a notification is a coloured badge with its localized name, in the inbox and in the
/// bell; a notification without a severity shows none. The fake localizer echoes the resource key.</summary>
public sealed class NotificationSeverityBadgeTests : BunitContext
{
    private readonly BunitTestHelper.TestHandler _handler;

    public NotificationSeverityBadgeTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        _handler.SetAsyncJsonResponse(HttpMethod.Get, "api/notifications/me/unread-count", _ => Task.FromResult(2));
        _handler.SetJsonResponse(HttpMethod.Get, "api/notifications/me/filter-values", new UserNotificationFilterValuesDto());
        _handler.SetJsonResponse(HttpMethod.Get, "api/notifications/me/subscriptions",
            new List<ProjectSubscriptionDto> { new() { ProjectId = 4, ProjectName = "Shop" } });
        _handler.SetPaginatedJsonResponse(HttpMethod.Get, "api/notifications/me?",
        [
            Delivery(1, "disk is full", AlertSeverity.Critical),
            Delivery(2, "cpu is high", AlertSeverity.Warning),
            Delivery(3, "release shipped", AlertSeverity.Info),
            Delivery(4, "nothing to rate", null)
        ]);
    }

    [Theory]
    [InlineData(AlertSeverity.Critical, OmniTone.Danger)]
    [InlineData(AlertSeverity.Warning, OmniTone.Warning)]
    [InlineData(AlertSeverity.Info, OmniTone.Accent)]
    public void TheSeverityTone_IsTheOneOfTheAlertScreens(AlertSeverity severity, OmniTone tone) =>
        Assert.Equal(tone, NotificationLabels.SeverityTone(severity));

    [Fact]
    public void Inbox_ShowsOneLocalizedBadgePerNotificationThatHasASeverity()
    {
        var page = Render<NotificationsInbox>();

        page.WaitForAssertion(() => Assert.Equal(3, page.FindAll(".notification-severity-badge").Count));
        var texts = page.FindAll(".notification-severity-badge").Select(badge => badge.TextContent.Trim()).ToList();
        Assert.Contains("Enum_AlertSeverity_Critical", texts);
        Assert.Contains("Enum_AlertSeverity_Warning", texts);
        Assert.Contains("Enum_AlertSeverity_Info", texts);
        Assert.DoesNotContain(texts, text => text is "Critical" or "Warning" or "Info");
    }

    [Fact]
    public void Bell_ShowsTheSeverityBadgeOfEachRowThatHasOne()
    {
        var bell = Render<NotificationBell>();

        bell.Find(".notification-bell-btn").Click();

        bell.WaitForAssertion(() => Assert.Equal(3, bell.FindAll(".notification-bell-row .notification-severity-badge").Count));
        Assert.Equal(4, bell.FindAll(".notification-bell-row").Count);
        Assert.Contains("Enum_AlertSeverity_Critical",
            bell.FindAll(".notification-bell-row")[0].QuerySelector(".notification-severity-badge")!.TextContent, StringComparison.Ordinal);
        Assert.Null(bell.FindAll(".notification-bell-row")[3].QuerySelector(".notification-severity-badge"));
    }

    private static NotificationDeliveryDto Delivery(int id, string subject, AlertSeverity? severity) => new()
    {
        Id = id,
        EventType = NotificationEventTypes.PipelineFailed,
        Subject = subject,
        Severity = severity,
        Status = NotificationDeliveryStatus.NotConfigured,
        CreatedAt = new DateTime(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc)
    };
}
