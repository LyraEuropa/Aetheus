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

/// <summary>build-host-01.example, 2026-12-07: "33 container(s) run without a memory limit" was notified every 7.5 minutes (361
/// notifications). The user decided the same alert is notified at most once every six hours, and at once when it
/// rises: these tests go through the handler, the occurrence service and its repository.</summary>
public sealed class DockerContainerMemoryNotificationHandlerTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 7, 9, 0, 0, DateTimeKind.Utc);
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(Now));
    private readonly AppDbContext _db;
    private readonly INotificationService _notifications = Substitute.For<INotificationService>();
    private readonly DockerContainerMemoryNotificationHandler _sut;

    public DockerContainerMemoryNotificationHandlerTests()
    {
        _db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options,
            _time);
        _db.Roles.Add(new Role { Id = 1, Name = "Admin" });
        _db.Users.Add(new User { Id = 1, Username = "alice", IsActive = true });
        _db.UserRoles.Add(new UserRole { UserId = 1, RoleId = 1 });
        _db.SaveChanges();
        _sut = new DockerContainerMemoryNotificationHandler(
            new UserNotificationService(
                new UserNotificationRepository(_db), Substitute.For<IResourceAuthorizationService>(), _time),
            _notifications,
            new AlertOccurrenceService(new AlertOccurrenceRepository(_db), Microsoft.Extensions.Logging.Abstractions.NullLogger<AlertOccurrenceService>.Instance));
    }

    public void Dispose() => _db.Dispose();

    private static DockerContainerMemoryAlertEvent WithoutLimit(int count, DateTime at) => new(
        7, "build-host-01.example", "atlas-back-1, atlas-db-1", string.Empty, nameof(DockerContainerMemoryMonitor.MemoryState.NoLimit),
        3000, null, "Warning", $"{count} containers on server build-host-01.example run without a memory limit", at, count);

    private static DockerContainerMemoryAlertEvent NearLimit(string container, DateTime at) => new(
        7, "build-host-01.example", container, "img:1", nameof(DockerContainerMemoryMonitor.MemoryState.NearLimit),
        950, 1024, "Warning", $"Container {container} uses 950 MB of its 1024 MB memory limit", at);

    private int Sent() => _notifications.ReceivedCalls()
        .Count(call => call.GetMethodInfo().Name == nameof(INotificationService.SendEventAsync));

    private static DockerContainerMemoryAlertEvent WithoutLimitNamed(string names, int count) => new(
        7, "build-host-01.example", names, string.Empty, nameof(DockerContainerMemoryMonitor.MemoryState.NoLimit),
        3000, null, "Warning", "message", Now, count);

    [Fact]
    public async Task TheGroupedSubject_NamesTheFirstFiveContainers_ThenCountsTheRest()
    {
        var ct = TestContext.Current.CancellationToken;
        var names = string.Join(", ", Enumerable.Range(1, 20).Select(i => $"app{i:00}-1"));

        await _sut.HandleAsync(WithoutLimitNamed(names, 48), ct);

        var subject = (await _db.NotificationDeliveries.SingleAsync(ct)).Subject;
        Assert.Equal(
            "48 container(s) run without a memory limit on server build-host-01.example: "
            + "app01-1, app02-1, app03-1, app04-1, app05-1 and 43 more",
            subject);
        Assert.DoesNotContain("app06-1", subject, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheGroupedSubject_WithFewContainers_NamesThemAllWithoutAMoreSuffix()
    {
        var ct = TestContext.Current.CancellationToken;

        await _sut.HandleAsync(WithoutLimitNamed("atlas-back-1, atlas-db-1", 2), ct);

        Assert.Equal(
            "2 container(s) run without a memory limit on server build-host-01.example: atlas-back-1, atlas-db-1",
            (await _db.NotificationDeliveries.SingleAsync(ct)).Subject);
    }

    [Fact]
    public async Task TheSameGroupedAlert_WithinSixHours_IsNotifiedOnce_ButStoredEachTime()
    {
        var ct = TestContext.Current.CancellationToken;

        await _sut.HandleAsync(WithoutLimit(33, Now), ct);
        await _sut.HandleAsync(WithoutLimit(33, Now.AddMinutes(7.5)), ct);
        await _sut.HandleAsync(WithoutLimit(33, Now.AddMinutes(15)), ct);

        Assert.Equal(1, Sent());
        Assert.Single(await _db.NotificationDeliveries.ToListAsync(ct));
        Assert.Equal(3, await _db.AlertOccurrences.CountAsync(ct));
    }

    [Fact]
    public async Task MoreContainersWithoutALimit_AreNotifiedAtOnce()
    {
        var ct = TestContext.Current.CancellationToken;

        await _sut.HandleAsync(WithoutLimit(33, Now), ct);
        await _sut.HandleAsync(WithoutLimit(34, Now.AddMinutes(7.5)), ct);

        Assert.Equal(2, Sent());
        Assert.Equal(2, await _db.NotificationDeliveries.CountAsync(ct));
    }

    [Fact]
    public async Task TheSameGroupedAlert_SixHoursLater_IsNotifiedAgain()
    {
        var ct = TestContext.Current.CancellationToken;

        await _sut.HandleAsync(WithoutLimit(33, Now), ct);
        await _sut.HandleAsync(WithoutLimit(33, Now.AddHours(6)), ct);

        Assert.Equal(2, Sent());
    }

    [Fact]
    public async Task ASecondContainerNearItsLimit_IsAnotherAlert_TheSameContainerAgainIsHeldBack()
    {
        var ct = TestContext.Current.CancellationToken;

        await _sut.HandleAsync(NearLimit("atlas-back-1", Now), ct);
        await _sut.HandleAsync(NearLimit("atlas-front-1", Now.AddMinutes(1)), ct);
        await _sut.HandleAsync(NearLimit("atlas-back-1", Now.AddMinutes(2)), ct);

        Assert.Equal(2, Sent());
    }
}
