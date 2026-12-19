// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Resources;
using Aetheus.Front.Components.Servers.ServerDetailSections;
using Aetheus.Front.Resources;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>O-37: the server page shows the zombies of the host with their parent and cgroup, and the last report that
/// held any once they are gone. Texts come from the real English resources.</summary>
public sealed class ZombieProcessesCardTests : BunitContext
{
    private static readonly ZombieProcessSampleDto Zombie = new()
    {
        Pid = 901,
        ParentPid = 900,
        Command = "sh",
        ParentCommand = "containerd-shim",
        Cgroup = "/system.slice/docker-abc123.scope",
        ParentCgroup = "/system.slice/containerd.service",
        UnreapedForSeconds = 90
    };

    public ZombieProcessesCardTests()
    {
        BunitTestHelper.RegisterServices(this);
        Services.AddSingleton<IStringLocalizer<AppStrings>>(new EnglishResourceLocalizer());
    }

    private IRenderedComponent<ZombieProcessesCard> RenderCard(ZombieProcessStatusDto? status) =>
        Render<ZombieProcessesCard>(p => p.Add(x => x.Status, status));

    [Fact]
    public void AgentThatNeverReported_SaysSo()
    {
        Assert.Contains("only Linux agents sample zombie processes", RenderCard(null).Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void CurrentZombies_AreListedWithParentAndCgroups()
    {
        var report = new ZombieProcessReportDto { Count = 1, Samples = [Zombie] };
        var cut = RenderCard(new ZombieProcessStatusDto { Latest = report, LastSeen = report, LastSeenAtUtc = DateTime.UtcNow });

        Assert.Contains("1 zombie process(es) unreaped for more than a minute", cut.Markup, StringComparison.Ordinal);
        var line = Assert.Single(cut.FindAll("code")).TextContent;
        Assert.Contains("pid 901 (sh), parent 900 (containerd-shim)", line, StringComparison.Ordinal);
        Assert.Contains("cgroup /system.slice/docker-abc123.scope, parent cgroup /system.slice/containerd.service", line, StringComparison.Ordinal);
        Assert.DoesNotContain("Last report with zombies", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void NoZombieNow_ShowsTheLastReportThatHadSome()
    {
        var cut = RenderCard(new ZombieProcessStatusDto
        {
            Latest = new ZombieProcessReportDto(),
            LastSeen = new ZombieProcessReportDto { Count = 2, Samples = [Zombie] },
            LastSeenAtUtc = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc)
        });

        Assert.Contains("No zombie process unreaped for more than a minute", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Last report with zombies", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("2 zombie process(es).", cut.Markup, StringComparison.Ordinal);
        Assert.Single(cut.FindAll("code"));
    }

    [Fact]
    public void ReportWithNullSamples_RendersWithoutThem()
    {
        var cut = RenderCard(new ZombieProcessStatusDto
        {
            Latest = new ZombieProcessReportDto { Count = 2, Samples = null! },
            LastSeen = new ZombieProcessReportDto { Count = 2, Samples = [null!, Zombie] },
            LastSeenAtUtc = DateTime.UtcNow
        });

        Assert.Contains("2 zombie process(es) unreaped for more than a minute", cut.Markup, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll("code"));
    }

    [Fact]
    public void NoZombieNow_LastSeenWithNullElement_ListsOnlyTheRealSample()
    {
        var cut = RenderCard(new ZombieProcessStatusDto
        {
            Latest = new ZombieProcessReportDto { Samples = null! },
            LastSeen = new ZombieProcessReportDto { Count = 2, Samples = [null!, Zombie] },
            LastSeenAtUtc = DateTime.UtcNow
        });

        Assert.Contains("Last report with zombies", cut.Markup, StringComparison.Ordinal);
        Assert.Single(cut.FindAll("code"));
    }

    private sealed class EnglishResourceLocalizer : IStringLocalizer<AppStrings>
    {
        private static readonly ResourceManager Resources =
            new("Aetheus.Front.Resources.AppStrings", typeof(AppStrings).Assembly);

        public LocalizedString this[string name] =>
            Resources.GetString(name, CultureInfo.InvariantCulture) is { } value
                ? new LocalizedString(name, value)
                : new LocalizedString(name, name, resourceNotFound: true);

        public LocalizedString this[string name, params object[] arguments] =>
            new(name, string.Format(CultureInfo.CurrentCulture, this[name].Value, arguments));

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }
}
