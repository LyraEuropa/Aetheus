// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Alerts;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Servers.Events;
using NSubstitute;

namespace Aetheus.Back.Tests.Servers;

/// <summary>PLAN-010 lot 1: a container risk is kept as an administrator notification and sent to the
/// mail and webhook channels, not only toasted to the browsers connected at that moment.</summary>
public sealed class DockerContainerRiskNotificationHandlerTests
{
    [Fact]
    public async Task HandleAsync_RecordsAnAdministratorNotification_AndPublishesAlertTriggered()
    {
        var userNotifications = Substitute.For<IUserNotificationService>();
        var notifications = Substitute.For<INotificationService>();
        var occurrences = Substitute.For<IAlertOccurrenceService>();
        occurrences.RecordAsync(Arg.Any<NewAlertOccurrence>(), Arg.Any<CancellationToken>()).Returns(new RecordedAlertOccurrence(42L, Throttled: false));
        var handler = new DockerContainerRiskNotificationHandler(userNotifications, notifications, occurrences);

        await handler.HandleAsync(new DockerContainerRiskDetectedEvent(
            7, "web-1", "probe", "alpine:3.20", "privileged", "Critical", "message", false,
            new DateTime(2026, 10, 17, 8, 0, 0, DateTimeKind.Utc)), TestContext.Current.CancellationToken);

        // R-52: the alert is stored first and its identifier travels in the event, so the mail's button opens it.
        await occurrences.Received(1).RecordAsync(
            Arg.Is<NewAlertOccurrence>(occurrence => occurrence.ServerId == 7
                && occurrence.Metric == "DockerContainerRisk"
                && occurrence.Severity == AlertSeverity.Critical
                && occurrence.Message == "message"),
            Arg.Any<CancellationToken>());
        await notifications.Received(1).SendEventAsync(
            "alert.triggered",
            Arg.Is<object>(payload => System.Text.Json.JsonSerializer.Serialize(payload).Contains("\"AlertId\":42", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());

        await userNotifications.Received(1).RecordAdministratorEventAsync(
            "alert.triggered",
            "Sec-Audit: container probe has host access on server web-1",
            Arg.Is<string>(json => json.Contains("\"ContainerName\":\"probe\"", StringComparison.Ordinal)
                && json.Contains("\"Metric\":\"DockerContainerRisk\"", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        await notifications.Received(1).SendEventAsync("alert.triggered", Arg.Any<object>(), Arg.Any<CancellationToken>());
    }

    /// <summary>AL27: the six-hour throttle compares the subject, so the alert of another container under the same name
    /// must not carry the subject of the first one; an agent without identity keeps the name alone.</summary>
    [Fact]
    public async Task HandleAsync_AnotherContainerUnderTheSameName_IsAnotherAlertForTheThrottle()
    {
        var subjects = new List<string?>();
        var occurrences = Substitute.For<IAlertOccurrenceService>();
        occurrences.RecordAsync(Arg.Do<NewAlertOccurrence>(o => subjects.Add(o.Subject)), Arg.Any<CancellationToken>())
            .Returns(new RecordedAlertOccurrence(42L, Throttled: false));
        var handler = new DockerContainerRiskNotificationHandler(
            Substitute.For<IUserNotificationService>(), Substitute.For<INotificationService>(), occurrences);
        var first = new DockerContainerRiskDetectedEvent(
            7, "web-1", new string('n', 300), "node:22", "privileged", "Critical", "message", false,
            new DateTime(2026, 12, 26, 8, 0, 0, DateTimeKind.Utc), null, "0011223344556677");

        await handler.HandleAsync(first, TestContext.Current.CancellationToken);
        await handler.HandleAsync(first with { Identity = "8899aabbccddeeff", IsChange = true }, TestContext.Current.CancellationToken);
        await handler.HandleAsync(first with { ContainerName = "probe", Identity = null }, TestContext.Current.CancellationToken);

        Assert.NotEqual(subjects[0], subjects[1]);
        // The stored subject is cut at 200 characters: the identity must survive it.
        Assert.All(subjects, subject => Assert.InRange(subject!.Length, 1, 200));
        Assert.Equal("probe", subjects[2]);
    }

    [Fact]
    public async Task HandleAsync_OnADevelopmentWorkstation_KeepsTheInAppNotification_WithoutMailOrChannel()
    {
        var userNotifications = Substitute.For<IUserNotificationService>();
        var notifications = Substitute.For<INotificationService>();
        var occurrences = Substitute.For<IAlertOccurrenceService>();
        occurrences.RecordAsync(Arg.Any<NewAlertOccurrence>(), Arg.Any<CancellationToken>()).Returns(new RecordedAlertOccurrence(42L, Throttled: false));
        var handler = new DockerContainerRiskNotificationHandler(userNotifications, notifications, occurrences);

        await handler.HandleAsync(new DockerContainerRiskDetectedEvent(
            6, "desk", "zz-lab", "alpine:3", "privileged", "Critical", "message", false,
            new DateTime(2026, 12, 27, 8, 0, 0, DateTimeKind.Utc), DevelopmentWorkstation: true), TestContext.Current.CancellationToken);

        await occurrences.Received(1).RecordAsync(
            Arg.Is<NewAlertOccurrence>(occurrence => occurrence.WithoutNotification && occurrence.ServerId == 6),
            Arg.Any<CancellationToken>());
        await userNotifications.Received(1).RecordAdministratorEventAsync(
            "alert.triggered", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(),
            Arg.Is<string>(reason => reason.Contains("development workstation", StringComparison.Ordinal)));
        Assert.Empty(notifications.ReceivedCalls());
    }
}
