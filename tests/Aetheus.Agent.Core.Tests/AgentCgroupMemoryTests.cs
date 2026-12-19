// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Services;
using Aetheus.Agent.Linux.Collectors;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// The agent's own cgroup v2 (review of the 2026-11-27 memory lot): the admission check measures the room under the
/// unit's MemoryMax and the step classification reads the cgroup's own OOM kills. Every unreadable or malformed file
/// leaves the host reading alone.
/// </summary>
public sealed class AgentCgroupMemoryTests
{
    private const string Unit = "/sys/fs/cgroup/system.slice/aetheus-agent.service";

    private static Func<string, string[]> Files(Dictionary<string, string[]> files) =>
        path => files.TryGetValue(path, out var lines) ? lines : throw new FileNotFoundException(path);

    private static Dictionary<string, string[]> AgentUnit() => new()
    {
        ["/proc/self/cgroup"] = ["0::/system.slice/aetheus-agent.service"],
        [Unit + "/memory.max"] = ["8589934592"],
        [Unit + "/memory.current"] = ["7516192768"],
        [Unit + "/memory.stat"] = ["anon 6442450944", "file 1073741824", "inactive_file 536870912"],
        [Unit + "/memory.events"] = ["low 0", "high 12", "max 3", "oom 1", "oom_kill 2", "oom_group_kill 0"]
    };

    [Fact]
    public void Usage_IsTheLimitAndTheWorkingSetOfTheAgentsCgroup()
    {
        var cgroup = new AgentCgroupMemory(Files(AgentUnit()));

        Assert.Equal((8589934592L, 7516192768L - 536870912L), cgroup.ReadUsage());
        Assert.Equal(2, cgroup.ReadOomKills());
    }

    // Task isolation (incident of 2026-11-29): the agent moved itself into <unit>/agent, its tasks run in siblings.
    // The limits, the whole usage and every kill are the unit's, one level up.
    [Fact]
    public void AgentInItsLeafUnderTheDelegatedUnit_ReadsTheUnitsCgroup()
    {
        var files = AgentUnit();
        files["/proc/self/cgroup"] = ["0::/system.slice/aetheus-agent.service/agent"];
        var cgroup = new AgentCgroupMemory(Files(files));

        Assert.Equal(Unit, cgroup.UnitDirectory());
        Assert.Equal((8589934592L, 7516192768L - 536870912L), cgroup.ReadUsage());
        Assert.Equal(2, cgroup.ReadOomKills());
        Assert.Equal("/system.slice/aetheus-agent.service", cgroup.ReadLimits("/missing")?.CgroupPath);

        // Only the agent's own leaf under a unit is read one level up.
        files["/proc/self/cgroup"] = ["0::/user.slice/agent"];
        Assert.Equal("/sys/fs/cgroup/user.slice/agent", new AgentCgroupMemory(Files(files)).UnitDirectory());
    }

    [Fact]
    public void UnlimitedOrUnreadableCgroup_GivesNoLimit()
    {
        var unlimited = AgentUnit();
        unlimited[Unit + "/memory.max"] = ["max"];
        Assert.Equal((null, 7516192768L - 536870912L), new AgentCgroupMemory(Files(unlimited)).ReadUsage());

        var v1 = new Dictionary<string, string[]> { ["/proc/self/cgroup"] = ["12:memory:/system.slice/x.service"] };
        Assert.Equal((null, null), new AgentCgroupMemory(Files(v1)).ReadUsage());
        Assert.Null(new AgentCgroupMemory(Files(v1)).ReadOomKills());

        var malformed = AgentUnit();
        malformed[Unit + "/memory.current"] = ["lots"];
        malformed[Unit + "/memory.events"] = ["oom_kill -1"];
        Assert.Equal((8589934592L, null), new AgentCgroupMemory(Files(malformed)).ReadUsage());
        Assert.Null(new AgentCgroupMemory(Files(malformed)).ReadOomKills());

        var escaping = new Dictionary<string, string[]> { ["/proc/self/cgroup"] = ["0::/../../etc"] };
        Assert.Equal((null, null), new AgentCgroupMemory(Files(escaping)).ReadUsage());
    }

    // Lot L1c: the operator reads the effective limits and the recorded overrides from the server page.
    [Fact]
    public void Limits_AreTheCgroupValuesAndTheRecordedOverrides()
    {
        var files = AgentUnit();
        files[Unit + "/memory.high"] = ["6871947673"];
        files[Unit + "/memory.swap.max"] = ["max"];
        files[AgentCgroupMemory.RecordedLimitsFile] = ["MemoryMax=8G", "MemorySwapMax=infinity"];

        var limits = new AgentCgroupMemory(Files(files)).ReadLimits();

        Assert.Equal(new AgentMemoryLimitsDto
        {
            CgroupPath = "/system.slice/aetheus-agent.service",
            MemoryMax = "8589934592",
            MemoryHigh = "6871947673",
            MemorySwapMax = "max",
            RecordedMemoryMax = "8G",
            RecordedMemorySwapMax = "infinity"
        }, limits);
    }

    [Fact]
    public void Limits_WithoutRecordFile_AreTheCgroupValuesAlone_AndMalformedValuesAreDropped()
    {
        var files = AgentUnit();
        files[Unit + "/memory.high"] = ["lots"];

        var limits = new AgentCgroupMemory(Files(files)).ReadLimits();

        Assert.NotNull(limits);
        Assert.Equal("8589934592", limits.MemoryMax);
        Assert.Null(limits.MemoryHigh);
        Assert.Null(limits.MemorySwapMax);
        Assert.Null(limits.RecordedMemoryMax);
        Assert.Null(limits.RecordedMemoryHigh);
        Assert.Null(limits.RecordedMemorySwapMax);

        files[AgentCgroupMemory.RecordedLimitsFile] = ["MemoryMax=; rm -rf /", "MemoryHigh=40%"];
        limits = new AgentCgroupMemory(Files(files)).ReadLimits();
        Assert.Null(limits!.RecordedMemoryMax);
        Assert.Equal("40%", limits.RecordedMemoryHigh);
    }

    [Fact]
    public void Limits_AreNull_WithoutAUnifiedCgroup()
    {
        var v1 = new Dictionary<string, string[]> { ["/proc/self/cgroup"] = ["12:memory:/system.slice/x.service"] };
        Assert.Null(new AgentCgroupMemory(Files(v1)).ReadLimits());
        Assert.Null(new AgentCgroupMemory(Files([])).ReadLimits());
    }

    [Fact]
    public void LinuxReader_CombinesMemInfoWithTheAgentsCgroup()
    {
        var files = AgentUnit();
        files["/proc/meminfo"] = ["MemTotal:       16384000 kB", "MemFree:          100000 kB", "MemAvailable:   12000000 kB"];
        var reader = new LinuxMetricsCollector(NullLogger<LinuxMetricsCollector>.Instance, Files(files));

        Assert.Equal(
            new HostMemorySnapshot(16_384_000L * 1024, 12_000_000L * 1024, 8589934592L, 7516192768L - 536870912L),
            reader.ReadMemory());
    }

    // Review finding 11: a malformed /proc/meminfo is no reading, never an exception escaping the poll.
    [Theory]
    [InlineData("MemTotal: 1 kB")]
    [InlineData("MemTotal:", "MemAvailable: 10 kB")]
    [InlineData("MemTotal: 16x kB", "MemAvailable: 10 kB")]
    [InlineData("MemTotal: 1,5 kB", "MemAvailable: 10 kB")]
    [InlineData("MemTotal: 99999999999999999999 kB", "MemAvailable: 10 kB")]
    public void LinuxReader_MalformedMemInfo_IsNoReading(params string[] memInfo)
    {
        var files = new Dictionary<string, string[]> { ["/proc/meminfo"] = memInfo };
        var reader = new LinuxMetricsCollector(NullLogger<LinuxMetricsCollector>.Instance, Files(files));

        Assert.Null(reader.ReadMemory());
    }

    [Fact]
    public void LinuxReader_WithoutCgroup_KeepsTheHostReading()
    {
        var files = new Dictionary<string, string[]>
        {
            ["/proc/meminfo"] = ["MemTotal:       16384000 kB", "MemAvailable:    1024000 kB"]
        };
        var reader = new LinuxMetricsCollector(NullLogger<LinuxMetricsCollector>.Instance, Files(files));

        Assert.Equal(new HostMemorySnapshot(16_384_000L * 1024, 1_024_000L * 1024), reader.ReadMemory());
    }
}
