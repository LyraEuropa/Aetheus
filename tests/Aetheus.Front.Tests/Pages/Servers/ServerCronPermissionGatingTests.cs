// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Servers.ServerDetailSections;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>
/// A1206-1: saving a cron job takes Server Admin (the job is a free command) and deleting one Server Write,
/// so each button is offered only to somebody the backend will accept.
/// </summary>
public sealed class ServerCronPermissionGatingTests : BunitContext
{
    private const int ServerId = 41;

    public ServerCronPermissionGatingTests() => BunitTestHelper.RegisterServices(this);

    [Theory]
    [InlineData(Permission.Read, false, false)]
    [InlineData(Permission.Write, false, true)]
    [InlineData(Permission.Admin, true, true)]
    public void TheButtonsFollowTheServerPermission(Permission level, bool canSave, bool canDelete)
    {
        Grant(level);

        var cut = RenderSection();

        Assert.Equal(canSave, Offered(cut, "Edit"));
        Assert.Equal(canDelete, Offered(cut, "Delete"));
        Assert.Contains("/usr/bin/true", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePermissionLoadedAfterTheSection_OffersTheButtonWithoutANewNavigation()
    {
        Grant(Permission.Read);
        var cut = RenderSection();
        Assert.False(Offered(cut, "Edit"));

        cut.InvokeAsync(() => Grant(Permission.Admin));

        cut.WaitForAssertion(() => Assert.True(Offered(cut, "Edit")));
    }

    [Fact]
    public async Task ClickingARow_OpensTheEditorOnlyForAServerAdmin()
    {
        var job = new CronJobDto { Id = "j1", User = "deploy", Schedule = "0 * * * *", Command = "/usr/bin/true" };
        Grant(Permission.Write);
        var cut = RenderSection();
        await cut.InvokeAsync(() => cut.Instance.OpenFromRowAsync(job)).WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken);

        Assert.DoesNotContain("EditCronJob", cut.Markup, StringComparison.Ordinal);
        Assert.False(cut.Instance.CanSaveJobs);
    }

    private void Grant(Permission level) =>
        Services.GetRequiredService<PermissionService>().SetPermissions(
            [new EffectivePermissionDto { ResourceType = ResourceType.Server, ResourceId = ServerId, Permission = level }], isAdmin: false);

    private static bool Offered(IRenderedComponent<ServerCronSection> cut, string title) =>
        cut.FindAll($"button[title='{title}']").Count > 0;

    private IRenderedComponent<ServerCronSection> RenderSection() =>
        Render<ServerCronSection>(p => p.Add(x => x.ServerId, ServerId).Add(x => x.Server, new ServerDetailDto
        {
            Id = ServerId,
            Name = "cron-srv",
            Hostname = "cron.test",
            Type = ServerType.Normal,
            Status = ServerStatus.Online,
            Tags = [],
            Services = [],
            Cron = new CronDataDto
            {
                IsInstalled = true,
                Jobs = [new CronJobDto { Id = "j1", User = "deploy", Schedule = "0 * * * *", Command = "/usr/bin/true" }]
            }
        }));
}
