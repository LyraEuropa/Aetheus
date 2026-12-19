// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Components.Notifications.MailTemplates;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Aetheus.Back.Services.DomainEvents;
using Aetheus.Back.Services.Email;
using Aetheus.Shared.Components.Auth;
using Aetheus.Shared.Components.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests;

/// <summary>The vulnerability digest (<c>analysis.cve.detected</c>) reached an administrator twice when they both followed a
/// project and were reached by an E-mail channel rule: the subscription route and the channel route each mailed the same
/// mailbox. One notification now mails a mailbox once, whichever routes resolve to it. The real <see cref="NotificationService"/>,
/// <see cref="UserNotificationService"/> and both repositories run on an in-memory database; only the e-mail sender is a double
/// (it records every mail), so nothing here proves an SMTP delivery.</summary>
public sealed class NotificationSingleMailPerMailboxTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 17, 7, 0, 0, TimeSpan.Zero);

    private readonly AppDbContext _db;
    private readonly List<string> _mailed = [];
    private readonly NotificationService _sut;

    public NotificationSingleMailPerMailboxTests()
    {
        var time = new FakeTimeProvider(Now);
        _db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options, time);
        var authz = Substitute.For<IResourceAuthorizationService>();
        authz.GetUsernamesWithPermissionAsync(Arg.Any<IReadOnlyCollection<string>>(), ResourceType.Project, Arg.Any<int>(), Permission.Read, Arg.Any<CancellationToken>())
            .Returns(call => new HashSet<string>(call.ArgAt<IReadOnlyCollection<string>>(0), StringComparer.Ordinal));
        var emailer = Substitute.For<INotificationEmailer>();
        emailer.SendAsync(Arg.Any<IReadOnlyList<NotificationEmail>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var emails = call.Arg<IReadOnlyList<NotificationEmail>>();
                _mailed.AddRange(emails.Select(email => email.To!));
                return emails.Select(_ => EmailSendResult.Sent("no-reply@x.org")).ToList();
            });
        var userNotifications = new UserNotificationService(new UserNotificationRepository(_db), authz, time, emailer: emailer);
        var encryption = Substitute.For<IEncryptionService>();
        encryption.DecryptValue(Arg.Any<string>()).Returns(call => call.Arg<string>());
        _sut = new NotificationService(
            new NotificationRepository(_db), Substitute.For<IAuditService>(), Substitute.For<IDomainEventDispatcher>(),
            Substitute.For<IHttpClientFactory>(), Substitute.For<Microsoft.Extensions.Logging.ILogger<NotificationService>>(), encryption, time,
            userNotifications, emailer);

        _db.Roles.Add(new Role { Id = 1, Name = RoleNames.Admin });
        _db.Users.AddRange(
            new User { Id = 1, Username = "alice", Email = "alice@x.org" },
            new User { Id = 2, Username = "bob", Email = "bob@x.org" },
            new User { Id = 3, Username = "ops", Email = "ops@x.org" },
            new User { Id = 4, Username = "alice-bis", Email = " Alice@X.org " });
        _db.UserRoles.AddRange(
            new UserRole { UserId = 1, RoleId = 1 }, new UserRole { UserId = 3, RoleId = 1 }, new UserRole { UserId = 4, RoleId = 1 });
        _db.Projects.AddRange(new Project { Id = 10, Name = "Alpha" }, new Project { Id = 11, Name = "Beta" });
        _db.ProjectSubscriptions.AddRange(
            new ProjectSubscription { UserId = 1, ProjectId = 10 },
            new ProjectSubscription { UserId = 1, ProjectId = 11 },
            new ProjectSubscription { UserId = 2, ProjectId = 11 });
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    private static object CveDigest() => new
    {
        Digest = true,
        Projects = new[] { 10, 11 }.Select(id => new { ProjectId = id, OrganizationId = 1, ProjectName = $"P{id}", Severity = "High" })
    };

    private void AddEmailChannelRule(string eventType, string channelName)
    {
        var channel = new NotificationChannel { Name = channelName, Type = NotificationChannelType.Email, ConfigurationJson = "{}" };
        _db.NotificationRules.Add(new NotificationRule { EventType = eventType, Channel = channel });
        _db.SaveChanges();
    }

    [Fact]
    public async Task AnAdministratorWhoFollowsTheProjectsAndIsReachedByAnEmailChannelRule_IsMailedOnce()
    {
        AddEmailChannelRule(NotificationEventTypes.CveDetected, "admins");

        await _sut.SendEventAsync(NotificationEventTypes.CveDetected, CveDigest(), Ct);

        // alice: follower AND administrator (twice, "alice-bis" shares her mailbox with other case and spaces); bob: follower
        // only; ops: administrator only. Three mailboxes, three mails.
        Assert.Equal(1, _mailed.Count(address => Normalize(address) == "alice@x.org"));
        Assert.Equal(1, _mailed.Count(address => Normalize(address) == "bob@x.org"));
        Assert.Equal(1, _mailed.Count(address => Normalize(address) == "ops@x.org"));
        Assert.Equal(3, _mailed.Count);
    }

    [Fact]
    public async Task TwoEmailChannelRulesOfTheSameEvent_MailAnAdministratorOnce()
    {
        AddEmailChannelRule(NotificationEventTypes.CveDetected, "admins");
        AddEmailChannelRule(NotificationEventTypes.CveDetected, "admins-copy");

        await _sut.SendEventAsync(NotificationEventTypes.CveDetected, CveDigest(), Ct);

        Assert.Equal(1, _mailed.Count(address => Normalize(address) == "ops@x.org"));
    }

    [Fact]
    public async Task AnotherEventKind_AlsoMailsEachMailboxOnce_AndStillReachesTheAdministratorChannel()
    {
        // A pipeline failure on a followed project: the subscription route and the administrator channel both apply.
        AddEmailChannelRule(NotificationEventTypes.PipelineFailed, "admins");

        await _sut.SendEventAsync(NotificationEventTypes.PipelineFailed, new { ProjectId = 11, PipelineId = 1 }, Ct);

        Assert.Contains(_mailed, address => Normalize(address) == "ops@x.org");
        Assert.Equal(_mailed.Count, _mailed.Select(Normalize).Distinct().Count());
    }

    private static string Normalize(string address) => address.Trim().ToLowerInvariant();

    [Fact]
    public void TheMailboxKey_IgnoresCaseAndSurroundingSpaces_AndIsNullForABlankAddress()
    {
        Assert.Equal(NotificationMailbox.Key("alice@x.org"), NotificationMailbox.Key("  Alice@X.ORG "));
        Assert.Null(NotificationMailbox.Key(" "));
        Assert.Null(NotificationMailbox.Key(null));
    }
}
