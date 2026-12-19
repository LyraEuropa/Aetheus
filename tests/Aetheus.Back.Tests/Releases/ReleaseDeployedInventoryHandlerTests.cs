// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Inventory;
using Aetheus.Back.Components.Releases;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data.Entities;
using NSubstitute;

namespace Aetheus.Back.Tests.Releases;

/// <summary>A deployed release changes what the CVE watch reads as production: its project is read again at once.</summary>
public sealed class ReleaseDeployedInventoryHandlerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ADeployedRelease_AsksForANewInventoryOfItsProject()
    {
        var releases = Substitute.For<IReleaseRepository>();
        releases.FindReleaseAsync(12, Arg.Any<CancellationToken>()).Returns(new Release { Id = 12, ProjectId = 36, Version = "0.1.10" });
        var trigger = Substitute.For<IProjectInventoryTrigger>();

        await new ReleaseDeployedInventoryHandler(releases, trigger).HandleAsync(new ReleaseDeployedEvent(12, 4726, "prod", IsRollback: false), Ct);

        trigger.Received(1).Request(36);
    }

    [Fact]
    public async Task AnUnknownRelease_AsksForNothing()
    {
        var releases = Substitute.For<IReleaseRepository>();
        var trigger = Substitute.For<IProjectInventoryTrigger>();

        await new ReleaseDeployedInventoryHandler(releases, trigger).HandleAsync(new ReleaseDeployedEvent(99, null, null, IsRollback: true), Ct);

        trigger.DidNotReceiveWithAnyArgs().Request(default);
    }
}
