// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Configuration;
using Aetheus.Agent.Core.Executors;
using Aetheus.Agent.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// Lot L1c: the heartbeat carries the agent's non-secret configuration, memory limits included, so the server page
/// shows them; until then GET api/servers/{id} returned <c>"agentConfiguration": null</c> for every agent, because no
/// agent ever filled it.
/// </summary>
public sealed class AgentConfigurationReporterTests
{
    private const string Unit = "/sys/fs/cgroup/system.slice/aetheus-agent.service";

    private static Func<string, string[]> Files(Dictionary<string, string[]> files) =>
        path => files.TryGetValue(path, out var lines) ? lines : throw new FileNotFoundException(path);

    [Fact]
    public void Build_ReportsTheOptions_ThePosture_AndTheCgroupLimits()
    {
        var files = new Dictionary<string, string[]>
        {
            ["/proc/self/cgroup"] = ["0::/system.slice/aetheus-agent.service"],
            [Unit + "/memory.max"] = ["4294967296"],
            [Unit + "/memory.high"] = ["3435973836"],
            [Unit + "/memory.swap.max"] = ["2147483648"],
            [AgentConfigurationReporter.PostureVersionFile] = ["7 "]
        };
        var options = new AetheusAgentOptions
        {
            ServerUrl = "https://aetheus.example.org",
            WorkDirectory = "/var/lib/aetheus-agent",
            HeartbeatIntervalSeconds = 30
        };

        var configuration = new AgentConfigurationReporter(options, Files(files)).Build();

        Assert.Equal("https://aetheus.example.org", configuration.ServerUrl);
        Assert.Equal("/var/lib/aetheus-agent", configuration.WorkDirectory);
        Assert.Equal(AppContext.BaseDirectory, configuration.InstallDirectory);
        Assert.Equal(Environment.UserName, configuration.RunAsUser);
        Assert.Equal("7", configuration.PostureVersion);
        Assert.Equal(30, configuration.HeartbeatIntervalSeconds);
        Assert.Equal("4294967296", configuration.MemoryLimits?.MemoryMax);
        Assert.Equal("3435973836", configuration.MemoryLimits?.MemoryHigh);
        Assert.Equal("2147483648", configuration.MemoryLimits?.MemorySwapMax);
    }

    // Task isolation (incident of 2026-11-29): whether steps run in their own cgroup is visible on the server page, and
    // so is the reason they do not.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Build_ReportsWhetherStepsRunInTheirOwnCgroup(bool isolated)
    {
        var files = new Dictionary<string, string[]>
        {
            ["/proc/self/cgroup"] = ["0::/system.slice/aetheus-agent.service/agent"],
            [Unit + "/memory.max"] = ["4294967296"]
        };
        // The verdict is fixed: the real probe would act on the test host's own cgroup.
        var taskScope = new TaskProcessScope(
            () => isolated
                ? new TaskScopeAvailability(new DelegatedCgroupTree(Unit), 3435973836, null)
                : TaskScopeAvailability.Unavailable("the agent's cgroup is not delegated to it: Read-only file system"),
            NullLogger.Instance);

        var limits = new AgentConfigurationReporter(new AetheusAgentOptions(), Files(files)).Build(taskScope.Report).MemoryLimits;

        Assert.Equal("4294967296", limits?.MemoryMax);
        Assert.Equal(isolated, limits?.TasksIsolated);
        Assert.Equal(isolated ? "3435973836" : null, limits?.TaskMemoryHigh);
        Assert.Equal(isolated ? null : "the agent's cgroup is not delegated to it: Read-only file system", limits?.TaskIsolationReason);
    }

    [Fact]
    public void Build_WithoutCgroupOrPosture_LeavesThemNull()
    {
        var configuration = new AgentConfigurationReporter(new AetheusAgentOptions(), Files([])).Build();

        Assert.Null(configuration.MemoryLimits);
        Assert.Null(configuration.PostureVersion);
    }

    [Fact]
    public void Build_DropsAUrlWithCredentials_AndValuesTooLongForTheBackend()
    {
        var options = new AetheusAgentOptions
        {
            ServerUrl = "https://user:secret@aetheus.example.org",
            WorkDirectory = new string('a', 501)
        };

        var configuration = new AgentConfigurationReporter(options, Files([])).Build();

        Assert.Null(configuration.ServerUrl);
        Assert.Null(configuration.WorkDirectory);
    }
}
