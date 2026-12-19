// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Resources;
using Aetheus.Front.Components.Servers.ServerDetailSections;
using Aetheus.Front.Resources;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>
/// Lot L1c: the server page shows the agent's configuration and the memory limits of its cgroup, so an operator
/// reads them without SSH. Texts come from the real English resources.
/// </summary>
public sealed class AgentConfigurationCardTests : BunitContext
{
    public AgentConfigurationCardTests()
    {
        BunitTestHelper.RegisterServices(this);
        Services.AddSingleton<IStringLocalizer<AppStrings>>(new EnglishResourceLocalizer());
    }

    private IRenderedComponent<AgentConfigurationCard> RenderCard(AgentConfigurationDto? configuration) =>
        Render<AgentConfigurationCard>(p => p.Add(x => x.Configuration, configuration));

    private static string ValueOf(IRenderedComponent<AgentConfigurationCard> cut, string term) =>
        cut.FindAll("dt").Single(dt => dt.TextContent.Trim() == term).NextElementSibling!.TextContent.Trim();

    [Fact]
    public void AgentThatNeverReported_SaysSo()
    {
        var cut = RenderCard(null);

        Assert.Contains("does not report its configuration", cut.Markup, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll("dl"));
    }

    [Fact]
    public void Limits_ShowSizesUnlimitedAndTheRecordedSettings()
    {
        var cut = RenderCard(new AgentConfigurationDto
        {
            ServerUrl = "https://aetheus.example.org",
            HeartbeatIntervalSeconds = 30,
            MemoryLimits = new AgentMemoryLimitsDto
            {
                CgroupPath = "/system.slice/aetheus-agent.service",
                MemoryMax = "8589934592",
                MemoryHigh = null,
                MemorySwapMax = "max",
                RecordedMemoryMax = "8G",
                RecordedMemorySwapMax = "infinity"
            }
        });

        Assert.Equal("https://aetheus.example.org", ValueOf(cut, "Backend address"));
        Assert.Equal("30 s", ValueOf(cut, "Heartbeat interval"));
        Assert.Equal("Not reported", ValueOf(cut, "Account"));
        Assert.Equal($"{DisplayFormatting.Size(8589934592)} (recorded setting: 8G)", ValueOf(cut, "Hard limit (MemoryMax)"));
        Assert.Equal("Not readable", ValueOf(cut, "Throttling threshold (MemoryHigh)"));
        Assert.Equal("Unlimited (recorded setting: unlimited)", ValueOf(cut, "Swap limit (MemorySwapMax)"));
        Assert.Equal("MemoryMax=8G, MemorySwapMax=unlimited", ValueOf(cut, "Recorded settings"));
        Assert.Equal("/system.slice/aetheus-agent.service", ValueOf(cut, "Control group"));
    }

    [Fact]
    public void NoRecordedSetting_ReadsAsInstallerDefaults_AndNoCgroupAsUnreadable()
    {
        var withDefaults = RenderCard(new AgentConfigurationDto { MemoryLimits = new AgentMemoryLimitsDto { MemoryMax = "max" } });
        Assert.Equal("Installer defaults", ValueOf(withDefaults, "Recorded settings"));
        Assert.Equal("Unlimited", ValueOf(withDefaults, "Hard limit (MemoryMax)"));

        var windows = RenderCard(new AgentConfigurationDto { RunAsUser = "LocalSystem" });
        Assert.Contains("Not readable: Windows host", windows.Markup, StringComparison.Ordinal);
    }

    // Incident of 2026-11-29: whether each step runs in its own cgroup, its MemoryHigh, or why it does not.
    [Fact]
    public void TaskIsolation_ShowsTheStepsMemoryHigh_OrTheAgentsReason()
    {
        var isolated = RenderCard(new AgentConfigurationDto
        {
            MemoryLimits = new AgentMemoryLimitsDto { MemoryMax = "8589934592", TasksIsolated = true, TaskMemoryHigh = "6871947673" }
        });
        Assert.Equal(
            $"Each step in its own control group, MemoryHigh {DisplayFormatting.Size(6871947673)}",
            ValueOf(isolated, "Step isolation"));

        var shared = RenderCard(new AgentConfigurationDto
        {
            MemoryLimits = new AgentMemoryLimitsDto { TasksIsolated = false, TaskIsolationReason = "the host is not Linux" }
        });
        Assert.Equal("Steps in the agent's control group: the host is not Linux", ValueOf(shared, "Step isolation"));

        var older = RenderCard(new AgentConfigurationDto { MemoryLimits = new AgentMemoryLimitsDto { MemoryMax = "max" } });
        Assert.Equal("Not reported", ValueOf(older, "Step isolation"));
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
