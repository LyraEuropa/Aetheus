// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests;

/// <summary>The severity shown on a notification: the one in an alert payload, else the fixed one of its event
/// type, else none.</summary>
public sealed class NotificationSeverityTests : IDisposable
{
    private readonly AppDbContext _db;
    private readonly UserNotificationService _sut;

    public NotificationSeverityTests()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero));
        _db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options, time);
        _sut = new UserNotificationService(
            new UserNotificationRepository(_db), Substitute.For<IResourceAuthorizationService>(), time);
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("{\"Severity\":\"Critical\"}", AlertSeverity.Critical)]
    [InlineData("{\"Severity\":\"Warning\"}", AlertSeverity.Warning)]
    [InlineData("{\"Severity\":\"info\"}", AlertSeverity.Info)]
    [InlineData("{\"severity\":2}", AlertSeverity.Critical)]
    public void AnAlert_CarriesItsOwnSeverity(string payload, AlertSeverity expected) =>
        Assert.Equal(expected, NotificationSeverity.Resolve("alert.triggered", payload));

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Severity\":\"Catastrophic\"}")]
    [InlineData("{\"Severity\":7}")]
    [InlineData("{\"Severity\":null}")]
    [InlineData("not json")]
    [InlineData("")]
    public void AnAlert_WithoutAReadableSeverity_HasNone(string payload) =>
        Assert.Null(NotificationSeverity.Resolve("alert.triggered", payload));

    [Theory]
    [InlineData("pipeline.failed", AlertSeverity.Critical)]
    [InlineData("app.down", AlertSeverity.Critical)]
    [InlineData("analysis.gate.blocked", AlertSeverity.Critical)]
    [InlineData("certbot.certificate-expiring", AlertSeverity.Warning)]
    [InlineData("project.storage.quota", AlertSeverity.Warning)]
    [InlineData("release.deployed", AlertSeverity.Info)]
    [InlineData("pipeline.succeeded", AlertSeverity.Info)]
    [InlineData("app.recovered", AlertSeverity.Info)]
    public void AnEventType_HasItsFixedSeverity(string eventType, AlertSeverity expected) =>
        Assert.Equal(expected, NotificationSeverity.Resolve(eventType, "{}"));

    [Theory]
    [InlineData("pipeline.approval-requested")]
    [InlineData("ai-task.completed")]
    [InlineData("analysis.report.completed")]
    [InlineData("some.unknown-event")]
    public void AnEventTypeWithoutSeverity_HasNone(string eventType) =>
        Assert.Null(NotificationSeverity.Resolve(eventType, "{\"Severity\":\"Critical\"}"));

    [Fact]
    public void AVulnerabilityDigest_IsCritical_OnlyWhenAnExploitedVulnerabilityIsInIt()
    {
        const string exploited = "{\"Projects\":[{\"ProjectId\":1,\"ProjectName\":\"A\",\"ExploitedCount\":1,\"VulnerabilityCount\":1}]}";
        const string high = "{\"Projects\":[{\"ProjectId\":1,\"ProjectName\":\"A\",\"Severity\":\"High\",\"ExploitedCount\":0,\"VulnerabilityCount\":1}]}";
        Assert.Equal(AlertSeverity.Critical, NotificationSeverity.Resolve("analysis.cve.detected", exploited));
        Assert.Equal(AlertSeverity.Warning, NotificationSeverity.Resolve("analysis.cve.detected", high));
        Assert.Equal(AlertSeverity.Warning, NotificationSeverity.Resolve("analysis.cve.detected", "{}"));
    }

    [Fact]
    public void EveryFixedSeverity_OfTheCatalogue_IsADefinedValue() =>
        Assert.All(NotificationEventTypes.All.Where(descriptor => descriptor.Severity is not null),
            descriptor => Assert.True(Enum.IsDefined(descriptor.Severity!.Value), descriptor.EventType));

    [Fact]
    public async Task TheDeliveryList_CarriesTheSeverityOfEachDelivery()
    {
        _db.Users.Add(new User { Id = 1, Username = "alice" });
        _db.NotificationDeliveries.AddRange(
            Delivery(1, "alert.triggered", "{\"Severity\":\"Critical\"}"),
            Delivery(2, "release.deployed", "{}"),
            Delivery(3, "pipeline.approval-requested", "{}"));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var page = await _sut.GetDeliveriesAsync(1, new UserNotificationPageRequest(), TestContext.Current.CancellationToken);

        var byId = page.Items.ToDictionary(item => item.Id);
        Assert.Equal(AlertSeverity.Critical, byId[1].Severity);
        Assert.Equal(AlertSeverity.Info, byId[2].Severity);
        Assert.Null(byId[3].Severity);
    }

    private static NotificationDelivery Delivery(int id, string eventType, string payload) => new()
    {
        Id = id,
        RecipientUserId = 1,
        EventType = eventType,
        Subject = "subject " + id,
        PayloadJson = payload,
        Status = NotificationDeliveryStatus.NotConfigured,
        CreatedAt = new DateTime(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc)
    };
}
