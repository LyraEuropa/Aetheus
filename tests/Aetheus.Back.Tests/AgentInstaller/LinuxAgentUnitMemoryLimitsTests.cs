// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Aetheus.Back.Tests.Architecture;

namespace Aetheus.Back.Tests.AgentInstaller;

/// <summary>
/// The memory backstop of the Linux agent's cgroup (incident of 2026-11-27: a compile beside a deployment froze
/// a 16 GB host for six hours). These tests run the installer's own <c>compute_agent_memory_limits</c> and
/// <c>render_host_config</c>, cut out of install-agent-linux.sh, against the real unit template and manifest,
/// with a MemTotal the test chooses: the rendered unit is what a host would receive.
/// </summary>
public sealed class LinuxAgentUnitMemoryLimitsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("aetheus-unit-memory-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string LimitsFile => Path.Combine(_root, "memory-limits");

    [Fact]
    public async Task RenderedUnit_DerivesTheMemoryLimitsFromMemTotal()
    {
        // 16 000 MiB of RAM: MemoryHigh 40 %, MemoryMax 50 %, swap bounded at 2G.
        var unit = await RenderAsync(memTotalKib: 16_384_000);

        Assert.Contains("\nMemoryAccounting=yes\n", unit, StringComparison.Ordinal);
        // MemoryHigh is each step's own (task isolation, incident of 2026-11-29): on the unit it would throttle the
        // agent with its steps.
        Assert.Contains("\nEnvironment=AETHEUS_TASK_MEMORY_HIGH=6400M\n", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("\nMemoryHigh=", unit, StringComparison.Ordinal);
        Assert.Contains("\nMemoryMax=8000M\n", unit, StringComparison.Ordinal);
        Assert.Contains("\nMemorySwapMax=2G\n", unit, StringComparison.Ordinal);
        Assert.Contains("\nOOMPolicy=continue\n", unit, StringComparison.Ordinal);
        Assert.Contains("\nTasksMax=4096\n", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("#{", unit, StringComparison.Ordinal);
        Assert.False(File.Exists(LimitsFile), "Defaults are recomputed on every run, never recorded.");
    }

    [Fact]
    public async Task RenderedUnit_FollowsTheHostRam_OnEveryRender()
    {
        var unit = await RenderAsync(memTotalKib: 32_768_000);

        Assert.Contains("\nEnvironment=AETHEUS_TASK_MEMORY_HIGH=12800M\n", unit, StringComparison.Ordinal);
        Assert.Contains("\nMemoryMax=16000M\n", unit, StringComparison.Ordinal);
    }

    // Review finding 7: on a host of 8 GiB or less, half the memory is too little for a .NET build; the agent may
    // use all but 2 GiB, and every render says the cap and how to raise it.
    [Theory]
    [InlineData(8_192_000, "3200M", "5952M")]   // 8000 MiB: 8000 - 2048 beats 50 %
    [InlineData(6_291_456, "2457M", "4096M")]   // 6 GiB
    [InlineData(4_194_304, "1638M", "2048M")]   // 4 GiB: both give 2048
    [InlineData(2_097_152, "819M", "1024M")]    // 2 GiB: 50 % beats 0
    [InlineData(8_589_934, "3355M", "4194M")]   // just above 8 GiB: 50 % again
    public async Task SmallHost_KeepsTwoGibForTheSystem_AndSaysTheCap(long memTotalKib, string high, string max)
    {
        var (unit, log) = await RenderLoggedAsync(memTotalKib);

        Assert.Contains($"\nEnvironment=AETHEUS_TASK_MEMORY_HIGH={high}\n", unit, StringComparison.Ordinal);
        Assert.Contains($"\nMemoryMax={max}\n", unit, StringComparison.Ordinal);
        // D17-IA: the default limits are information; a normal install prints no WARN (only a MemoryMax under 1 GiB does).
        Assert.Contains("[INFO]   Agent memory limits:", log, StringComparison.Ordinal);
        Assert.DoesNotContain("[WARN]", log, StringComparison.Ordinal);
        Assert.Contains($"MemoryMax={max}", log, StringComparison.Ordinal);
        Assert.Contains("--memory-max", log, StringComparison.Ordinal);
    }

    // Review finding 5: a MemoryHigh above MemoryMax never applies, so the installer refuses it.
    [Theory]
    [InlineData("7G", "6G", 1)]
    [InlineData("6145M", "6G", 1)]
    [InlineData("6G", "6144M", 0)]
    [InlineData("50%", "4G", 0)]
    [InlineData("8G", "infinity", 0)]
    public async Task MemoryHighAboveMemoryMax_IsRefused(string high, string max, int expectedExit)
    {
        var (exit, output) = await RenderExitAsync(16_384_000, ("MEMORY_HIGH_OPTION", high), ("MEMORY_MAX_OPTION", max));

        Assert.Equal(expectedExit, exit);
        if (expectedExit != 0)
            Assert.Contains("is above MemoryMax", output, StringComparison.Ordinal);
    }

    // A MemoryMax chosen alone below the default MemoryHigh (40 % of 16 GB) is accepted: the default high follows
    // it down to 80 % of it instead of the install being refused.
    [Fact]
    public async Task MemoryMaxChosenAlone_BelowTheDefaultHigh_LowersTheDefaultHigh()
    {
        var unit = await RenderAsync(16_384_000, ("MEMORY_MAX_OPTION", "4G"));

        Assert.Contains("\nMemoryMax=4G\n", unit, StringComparison.Ordinal);
        Assert.Contains("\nEnvironment=AETHEUS_TASK_MEMORY_HIGH=3276M\n", unit, StringComparison.Ordinal);
    }

    // Review finding 6: the recorded file is read with portable sed -E, and a line that is not a limit is ignored.
    [Fact]
    public async Task RecordedLimits_AreReadPortably_AndAnInvalidLineIsIgnored()
    {
        File.WriteAllText(LimitsFile, "MemoryMax=7G\nMemorySwapMax=1G;rm -rf /\nMemoryHigh=2T\n", new UTF8Encoding(false));

        var (unit, log) = await RenderLoggedAsync(16_384_000);

        Assert.Contains("\nMemoryMax=7G\n", unit, StringComparison.Ordinal);
        Assert.Contains("\nMemorySwapMax=2G\n", unit, StringComparison.Ordinal);
        Assert.Contains("\nEnvironment=AETHEUS_TASK_MEMORY_HIGH=6400M\n", unit, StringComparison.Ordinal);
        Assert.Contains("Ignoring the recorded memory limit 2T", log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RenderedUnit_UnreadableMemTotal_UsesSharesOfThePhysicalMemory()
    {
        var unit = await RenderAsync(memTotalKib: null);

        Assert.Contains("\nEnvironment=AETHEUS_TASK_MEMORY_HIGH=40%\n", unit, StringComparison.Ordinal);
        Assert.Contains("\nMemoryMax=50%\n", unit, StringComparison.Ordinal);
    }

    /// <summary>The update path: the agent update from the UI runs <c>install-agent-linux.sh --upgrade --yes</c>
    /// with no memory option, so a value the operator chose once must come back from the recorded file, and
    /// <c>auto</c> must return to the default.</summary>
    [Fact]
    public async Task OperatorChoice_SurvivesALaterUpgradeWithoutTheOption_AndAutoRestoresTheDefault()
    {
        var chosen = await RenderAsync(16_384_000, ("MEMORY_MAX_OPTION", "7G"), ("MEMORY_SWAP_MAX_OPTION", "1G"));
        Assert.Contains("\nMemoryMax=7G\n", chosen, StringComparison.Ordinal);
        Assert.Contains("\nMemorySwapMax=1G\n", chosen, StringComparison.Ordinal);
        Assert.Contains("\nEnvironment=AETHEUS_TASK_MEMORY_HIGH=6400M\n", chosen, StringComparison.Ordinal);

        var upgraded = await RenderAsync(16_384_000);
        Assert.Contains("\nMemoryMax=7G\n", upgraded, StringComparison.Ordinal);
        Assert.Contains("\nMemorySwapMax=1G\n", upgraded, StringComparison.Ordinal);

        var reset = await RenderAsync(16_384_000, ("MEMORY_MAX_OPTION", "auto"), ("MEMORY_SWAP_MAX_OPTION", "auto"));
        Assert.Contains("\nMemoryMax=8000M\n", reset, StringComparison.Ordinal);
        Assert.Contains("\nMemorySwapMax=2G\n", reset, StringComparison.Ordinal);
        Assert.False(File.Exists(LimitsFile));
    }

    [Theory]
    [InlineData("6G", 0)]
    [InlineData("6144M", 0)]
    [InlineData("50%", 0)]
    [InlineData("infinity", 0)]
    [InlineData("auto", 0)]
    [InlineData("6G\nMemoryMax=infinity", 1)]
    [InlineData("6G;rm", 1)]
    [InlineData("0", 1)]
    [InlineData("150%", 1)]
    [InlineData("", 1)]
    // Review finding 5: a size is capped at 1T, whatever its suffix.
    [InlineData("1T", 0)]
    [InlineData("1024G", 0)]
    [InlineData("1099511627776", 0)]
    [InlineData("2T", 1)]
    [InlineData("1025G", 1)]
    [InlineData("1048577M", 1)]
    [InlineData("1073741825K", 1)]
    [InlineData("1099511627777", 1)]
    [InlineData("9999999999999T", 1)]
    public async Task MemoryOption_AcceptsOnlyTheShapesSystemdReads(string value, int expectedExit)
    {
        var script = InstallerFunctions("memory_limit_valid", "require_memory_limit")
            + "require_memory_limit \"$CANDIDATE\" memory-max >/dev/null\n";
        var (exit, _, _) = await RunAsync(script, ("CANDIDATE", value));
        Assert.Equal(expectedExit, exit);
    }

    /// <summary>Both a fresh install and every --upgrade (the UI agent update included) render the unit through
    /// write_systemd_unit, which computes the limits right before the render.</summary>
    [Fact]
    public void EveryInstallAndUpgrade_RecomputesTheLimitsBeforeRenderingTheUnit()
    {
        var installer = LinuxHostConfigTemplates.Installer().ReplaceLineEndings("\n");
        var writeUnit = Function(installer, "write_systemd_unit");
        Assert.Matches(
            new Regex(@"\n    compute_agent_memory_limits\n    render_host_config agent/aetheus-agent\.service ""\$SYSTEMD_UNIT_PATH""\n"),
            writeUnit);

        var upgrade = installer[installer.IndexOf("if [ \"$MODE\" = \"upgrade\" ]; then", StringComparison.Ordinal)..];
        Assert.Contains("\n    write_systemd_unit\n", upgrade[..upgrade.IndexOf("\nfi\n", StringComparison.Ordinal)], StringComparison.Ordinal);
        Assert.Contains(
            "sh \"$payload/install-agent-linux.sh\" \"$@\"",
            LinuxHostConfigTemplates.Read("agent-update/agent-posture-upgrade"),
            StringComparison.Ordinal);
    }

    private async Task<string> RenderAsync(long? memTotalKib, params (string Name, string Value)[] options) =>
        (await RenderLoggedAsync(memTotalKib, options)).Unit;

    private async Task<(string Unit, string Log)> RenderLoggedAsync(long? memTotalKib, params (string Name, string Value)[] options)
    {
        var (exit, log) = await RenderExitAsync(memTotalKib, options);
        Assert.True(exit == 0, $"The unit did not render (exit {exit}): {log}");
        return (File.ReadAllText(Path.Combine(_root, "unit")).ReplaceLineEndings("\n"), log);
    }

    private async Task<(int ExitCode, string Log)> RenderExitAsync(long? memTotalKib, params (string Name, string Value)[] options)
    {
        var meminfo = Path.Combine(_root, "meminfo");
        File.WriteAllText(
            meminfo,
            memTotalKib is { } total ? $"MemTotal:       {total} kB\nMemFree:         1000 kB\n" : "garbage\n",
            new UTF8Encoding(false));
        var unit = Path.Combine(_root, "unit");
        var script = new StringBuilder()
            .Append(InstallerFunctions(
                "log_info", "log_warn", "log_error", "render_host_config", "memory_limit_valid", "memory_limit_mib",
                "compute_agent_memory_limits"))
            .Append("HOST_CONFIG_DIR=\"$HOST_CONFIG\"\nMEMINFO_PATH=\"$MEMINFO\"\nAGENT_MEMORY_LIMITS_FILE=\"$LIMITS\"\n")
            .Append("MEMORY_HIGH_OPTION=\"${MEMORY_HIGH_OPTION:-}\"\nMEMORY_MAX_OPTION=\"${MEMORY_MAX_OPTION:-}\"\n")
            .Append("MEMORY_SWAP_MAX_OPTION=\"${MEMORY_SWAP_MAX_OPTION:-}\"\n")
            .Append("AGENT_USER=aetheus-agent AGENT_GROUP=aetheus-agent INSTALL_DIR=/opt/aetheus-agent WORK_DIR=/var/lib/aetheus-agent\n")
            .Append("STATE_DIRECTORY_MODE=0700 JOURNAL_GROUP_BLOCK='# journal' EXEC_START=/opt/aetheus-agent/Aetheus.Agent.Linux\n")
            .Append("NNP_BLOCK=NoNewPrivileges=true PROTECT_SYSTEM_BLOCK=ProtectSystem=strict PROTECT_HOME_BLOCK=ProtectHome=true\n")
            .Append("READ_WRITE_PATHS_BLOCK='' SANDBOX_PRIV_BLOCK='# sandbox' ADDRESS_FAMILIES='AF_UNIX AF_INET AF_INET6'\n")
            .Append("compute_agent_memory_limits\nrender_host_config agent/aetheus-agent.service \"$UNIT\"\n")
            .ToString();
        var (exit, output, errors) = await RunAsync(
            script,
            [
                ("HOST_CONFIG", ShellPath(Path.Combine(RepositoryScan.Root, "deploy", "agent-host-config"))),
                ("MEMINFO", ShellPath(meminfo)),
                ("LIMITS", ShellPath(LimitsFile)),
                ("UNIT", ShellPath(unit)),
                .. options
            ]);
        return (exit, output + errors);
    }

    private async Task<(int ExitCode, string Output, string Errors)> RunAsync(
        string script, params (string Name, string Value)[] environment)
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(_root, "script.sh");
        await File.WriteAllTextAsync(path, script.ReplaceLineEndings("\n"), new UTF8Encoding(false), ct);
        var shell = ExecutableLocator.Require("sh", OperatingSystem.IsWindows() ? @"C:\Program Files\Git\bin\sh.exe" : "/bin/sh");
        var startInfo = new ProcessStartInfo(shell)
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-e");
        startInfo.ArgumentList.Add("script.sh");
        foreach (var (name, value) in environment)
            startInfo.Environment[name] = value;
        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return (process.ExitCode, await output, await errors);
    }

    /// <summary>The named functions of install-agent-linux.sh, as the installer defines them.</summary>
    private static string InstallerFunctions(params string[] names)
    {
        var installer = LinuxHostConfigTemplates.Installer().ReplaceLineEndings("\n");
        return string.Concat(names.Select(name => Function(installer, name) + "\n"));
    }

    private static string Function(string installer, string name)
    {
        var oneLine = Regex.Match(installer, $@"(?m)^{Regex.Escape(name)}\(\) +\{{.*\}}$");
        if (oneLine.Success)
            return oneLine.Value;
        var start = installer.IndexOf($"\n{name}() {{\n", StringComparison.Ordinal);
        Assert.True(start >= 0, $"install-agent-linux.sh defines no function {name}.");
        var end = installer.IndexOf("\n}\n", start + 1, StringComparison.Ordinal);
        return installer[(start + 1)..(end + 2)];
    }

    private static string ShellPath(string path) =>
        OperatingSystem.IsWindows()
            ? "/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/')
            : path;
}
