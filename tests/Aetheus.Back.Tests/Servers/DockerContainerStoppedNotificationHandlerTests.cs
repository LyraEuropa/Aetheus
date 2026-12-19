// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Alerts;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Servers.Events;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Servers;

/// <summary>Recette R-77: a stopped production container is an alert with its own page, an administrator notification
/// and an <c>alert.triggered</c> event; the same container alerted again within six hours is stored, not notified.</summary>
public sealed class DockerContainerStoppedNotificationHandlerTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 5, 8, 5, 0, DateTimeKind.Utc);
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(Now));
    private readonly AppDbContext _db;
    private readonly INotificationService _notifications = Substitute.For<INotificationService>();
    private readonly DockerContainerStoppedNotificationHandler _sut;

    public DockerContainerStoppedNotificationHandlerTests()
    {
        _db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options,
            _time);
        _db.Roles.Add(new Role { Id = 1, Name = "Admin" });
        _db.Users.Add(new User { Id = 1, Username = "alice", IsActive = true });
        _db.UserRoles.Add(new UserRole { UserId = 1, RoleId = 1 });
        _db.SaveChanges();
        _sut = new DockerContainerStoppedNotificationHandler(
            new UserNotificationService(
                new UserNotificationRepository(_db), Substitute.For<IResourceAuthorizationService>(), _time),
            _notifications,
            new AlertOccurrenceService(new AlertOccurrenceRepository(_db), Microsoft.Extensions.Logging.Abstractions.NullLogger<AlertOccurrenceService>.Instance));
    }

    public void Dispose() => _db.Dispose();

    private static DockerContainerStoppedEvent Stopped(string container, DateTime at) => new(
        7, "build-host-01.example", container, "atlastest-prod", "postgres:18",
        nameof(DockerContainerStoppedMonitor.DownState.Stopped), 0, at.AddMinutes(-5), "Warning",
        $"Container {container} of production stack atlastest-prod on server build-host-01.example has been stopped", at);

    private int Sent() => _notifications.ReceivedCalls()
        .Count(call => call.GetMethodInfo().Name == nameof(INotificationService.SendEventAsync));

    [Fact]
    public async Task AStoppedContainer_IsStoredNotifiedAndPublished()
    {
        var ct = TestContext.Current.CancellationToken;

        await _sut.HandleAsync(Stopped("atlastest-prod-database", Now), ct);

        Assert.Equal(1, Sent());
        var occurrence = Assert.Single(await _db.AlertOccurrences.ToListAsync(ct));
        Assert.Equal(DockerContainerStoppedMonitor.Metric, occurrence.Metric);
        Assert.Equal("atlastest-prod-database", occurrence.Subject);
        Assert.Single(await _db.NotificationDeliveries.ToListAsync(ct));
    }

    [Fact]
    public async Task TheSameContainerAgainWithinSixHours_IsStoredButNotNotified_AnotherContainerIs()
    {
        var ct = TestContext.Current.CancellationToken;

        await _sut.HandleAsync(Stopped("atlastest-prod-database", Now), ct);
        await _sut.HandleAsync(Stopped("atlastest-prod-database", Now.AddMinutes(20)), ct);
        await _sut.HandleAsync(Stopped("atlastest-prod-turn", Now.AddMinutes(21)), ct);

        Assert.Equal(2, Sent());
        Assert.Equal(2, await _db.NotificationDeliveries.CountAsync(ct));
        Assert.Equal(3, await _db.AlertOccurrences.CountAsync(ct));
    }
}
