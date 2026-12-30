// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Organizations;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.SignalR;
using NSubstitute;

namespace Aetheus.Back.Tests.Servers;

/// <summary>Who is told that their rights changed when a server changes organization. The move itself is proved on
/// PostgreSQL (ServerMoveIntegrationTests).</summary>
public sealed class ServerMoveServiceTests
{
    [Fact]
    public async Task TheMembersOfBothOrganizations_AreTold_ButNotTheAdministratorWhoMoves()
    {
        var ct = TestContext.Current.CancellationToken;
        var repo = Substitute.For<IServerMoveRepository>();
        repo.FindAsync(5, ct).Returns(new Server { Id = 5, Name = "zz-server", OrganizationId = 1, Organization = new Organization { Name = "zz-former" } });
        repo.FindOrganizationNameAsync(2, ct).Returns("zz-next");
        repo.MoveAsync(Arg.Any<Server>(), 2, Arg.Any<DateTime>(), ct).Returns(ServerMoveOutcome.Moved);
        var organizations = Substitute.For<IOrganizationRepository>();
        organizations.GetMembersForNotificationAsync(1, ct).Returns([(10, "Zz-Admin"), (11, "zz-former-member")]);
        organizations.GetMembersForNotificationAsync(2, ct).Returns([(10, "Zz-Admin"), (12, "zz-next-member")]);
        var notifier = Substitute.For<IUserChangeNotifier>();
        var service = new ServerMoveService(repo, organizations, Substitute.For<IServerLifecycleService>(), Substitute.For<IResourceAuthorizationService>(),
            notifier, Substitute.For<IHubContext<ServerHub>>(), Substitute.For<IAuditService>(), TimeProvider.System);

        Assert.True(await service.MoveAsync(5, 2, "zz-admin", ct));

        await notifier.Received(1).NotifyPermissionsChangedAsync(11, Arg.Any<string>(), ct);
        await notifier.Received(1).NotifyPermissionsChangedAsync(12, Arg.Any<string>(), ct);
        await notifier.DidNotReceive().NotifyPermissionsChangedAsync(10, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
