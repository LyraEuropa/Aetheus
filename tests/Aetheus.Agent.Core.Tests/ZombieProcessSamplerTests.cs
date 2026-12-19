// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Collectors.Zombies;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// O-37: the agent samples the zombies of a fake <c>/proc</c> tree written on disk: a zombie seen for less than a minute
/// is the normal gap before its parent reaps it, an older one is reported with its parent and cgroups, a host without
/// <c>/proc</c> reports nothing, and a malformed or vanished entry is skipped.
/// </summary>
public sealed class ZombieProcessSamplerTests : IDisposable
{
    private readonly string _proc = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"aetheus-zombie-proc-{Guid.NewGuid():N}")).FullName;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
    private readonly CapturingLogger _logger = new();

    public void Dispose() => Directory.Delete(_proc, recursive: true);

    private ZombieProcessSampler Sampler(bool isLinux = true) => new(_proc, isLinux, _time, _logger);

    private void WriteProcess(int pid, string comm, char state, int ppid, long startTicks = 1000, string? cgroup = null)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_proc, pid.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var rest = string.Join(' ', Enumerable.Range(5, 17).Select(field => field.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        File.WriteAllText(Path.Combine(directory.FullName, "stat"), $"{pid} ({comm}) {state} {ppid} {rest} {startTicks} 0 0\n");
        File.WriteAllText(Path.Combine(directory.FullName, "comm"), comm + "\n");
        if (cgroup is not null) File.WriteAllText(Path.Combine(directory.FullName, "cgroup"), cgroup);
    }

    [Fact]
    public void ZombieYoungerThanAMinute_IsNotReported_AndNothingIsLogged()
    {
        WriteProcess(1, "systemd", 'S', 0);
        WriteProcess(42, "sh", 'Z', 1);
        var sampler = Sampler();

        var first = sampler.Sample();
        _time.Advance(TimeSpan.FromSeconds(59));
        var second = sampler.Sample();

        Assert.NotNull(first);
        Assert.Equal(0, first.Count);
        Assert.NotNull(second);
        Assert.Equal(0, second.Count);
        Assert.Empty(second.Samples);
        Assert.Empty(_logger.Messages);
    }

    [Fact]
    public void ZombieOlderThanAMinute_IsReported_WithParentAndCgroups_AndLoggedOnceAtInformation()
    {
        WriteProcess(900, "containerd-shim", 'S', 1, cgroup: "0::/system.slice/containerd.service\n");
        WriteProcess(901, "defunct (worker)", 'Z', 900, cgroup: "0::/system.slice/docker-abc123.scope\n");
        WriteProcess(902, "bash", 'S', 900);
        var sampler = Sampler();

        sampler.Sample();
        _time.Advance(TimeSpan.FromSeconds(90));
        var report = sampler.Sample();
        _time.Advance(TimeSpan.FromSeconds(30));
        var again = sampler.Sample();

        Assert.NotNull(report);
        Assert.Equal(1, report.Count);
        var zombie = Assert.Single(report.Samples);
        Assert.Equal(901, zombie.Pid);
        Assert.Equal("defunct (worker)", zombie.Command);
        Assert.Equal(900, zombie.ParentPid);
        Assert.Equal("containerd-shim", zombie.ParentCommand);
        Assert.Equal("/system.slice/docker-abc123.scope", zombie.Cgroup);
        Assert.Equal("/system.slice/containerd.service", zombie.ParentCgroup);
        Assert.Equal(90, zombie.UnreapedForSeconds);
        Assert.Equal(120, Assert.Single(again!.Samples).UnreapedForSeconds);
        var logged = Assert.Single(_logger.Messages);
        Assert.Equal(LogLevel.Information, logged.Level);
        Assert.Contains("901", logged.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ReapedZombie_IsForgotten_AndAReusedPidStartsAfresh()
    {
        WriteProcess(50, "sh", 'Z', 1, startTicks: 100);
        var sampler = Sampler();
        sampler.Sample();
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, sampler.Sample()!.Count);

        // Same pid, another process (another start time): a new zombie, younger than a minute.
        WriteProcess(50, "sh", 'Z', 1, startTicks: 5000);
        Assert.Equal(0, sampler.Sample()!.Count);
    }

    [Fact]
    public void ManyZombies_AreCounted_ButSamplesAreBounded()
    {
        for (var pid = 100; pid < 100 + ZombieProcessReportDto.MaxSamples + 4; pid++)
            WriteProcess(pid, "child", 'Z', 1);
        var sampler = Sampler();
        sampler.Sample();
        _time.Advance(TimeSpan.FromMinutes(5));

        var report = sampler.Sample();

        Assert.Equal(ZombieProcessReportDto.MaxSamples + 4, report!.Count);
        Assert.Equal(ZombieProcessReportDto.MaxSamples, report.Samples.Count);
    }

    [Fact]
    public void NonLinux_ReportsNothing()
    {
        WriteProcess(42, "sh", 'Z', 1);

        Assert.Null(Sampler(isLinux: false).Sample());
    }

    [Fact]
    public void MissingProcDirectory_IsUnknown_NotZero()
    {
        var sampler = new ZombieProcessSampler(Path.Combine(_proc, "absent"), isLinux: true, _time, _logger);

        Assert.Null(sampler.Sample());
    }

    [Fact]
    public void MalformedStatLines_AndNonProcessEntries_AreSkipped()
    {
        Directory.CreateDirectory(Path.Combine(_proc, "sys"));
        Directory.CreateDirectory(Path.Combine(_proc, "7")); // vanished between listing and read: no stat file
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(_proc, "8")).FullName, "stat"), "garbage");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(_proc, "9")).FullName, "stat"), "9 (sh) Z notanumber 1 2");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(_proc, "10")).FullName, "stat"), "11 (sh) Z 1 2 3");
        WriteProcess(12, "sh", 'Z', 1);
        var sampler = Sampler();
        sampler.Sample();
        _time.Advance(TimeSpan.FromMinutes(2));

        var report = sampler.Sample();

        Assert.Equal(12, Assert.Single(report!.Samples).Pid);
        Assert.Null(report.Samples[0].Cgroup);
    }

    [Theory]
    [InlineData("0::/system.slice/aetheus-agent.service/task-17\n", "/system.slice/aetheus-agent.service/task-17")]
    [InlineData("12:memory:/docker/abc\n11:cpu:/docker/abc\n", "/docker/abc")]
    [InlineData("12:memory:/docker/abc\n0::/user.slice\n", "/user.slice")]
    [InlineData("", null)]
    [InlineData("nonsense", null)]
    public void CgroupPath_PrefersTheUnifiedHierarchy(string text, string? expected) =>
        Assert.Equal(expected, ZombieProcessSampler.CgroupPath(text));

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, string Text)> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add((logLevel, formatter(state, exception)));
    }
}
