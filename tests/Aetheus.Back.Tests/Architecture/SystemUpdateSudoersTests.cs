// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;
using Aetheus.Agent.Core.Operations;
using Aetheus.Agent.Core.Services;
using Aetheus.Shared.Components.Servers;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// O-36 (security invariant of the Controlled Sudo Escalation recipe; orchestrator decision 2026-12-13, ADR-004/019): the
/// system updates before a scheduled reboot run as root in their own oneshot unit, which the agent may only START, through
/// ONE exact sudoers grant: <c>systemctl --no-block start aetheus-system-update.service</c>, no wildcard, the very argv the
/// agent sends. The right is its own installer opt-in (<c>--enable-host-system-update</c>), never brought by
/// <c>--enable-host-reboot</c>, and is not grantable from the UI (ADR-051): the agent update supervisor knows no token for
/// it. Whatever apt does is fixed inside the root-owned helper the unit runs.
/// </summary>
public sealed class SystemUpdateSudoersTests
{
    private const string DropIn = "system-update/sudoers.d/aetheus-system-update";
    private const string Unit = "system-update/aetheus-system-update.service";
    private const string Helper = "system-update/aetheus-system-update";

    private static string Script() => LinuxHostConfigTemplates.Installer().Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>The body of a shell function of the installer, up to its closing brace.</summary>
    private static string Function(string name)
    {
        var match = Regex.Match(Script(), $@"^{name}\(\) \{{\n(?<body>.*?)^\}}$", RegexOptions.Multiline | RegexOptions.Singleline);
        Assert.True(match.Success, $"{name}() not found in the installer");
        return match.Groups["body"].Value;
    }

    /// <summary>The drop-in's command lines, continuation lines joined: what sudo matches.</summary>
    private static List<string> Rules() =>
        [.. LinuxHostConfigTemplates.Read(DropIn).Replace("\\\n", " ", StringComparison.Ordinal).Split('\n')
            .Where(line => line.Length > 0 && (!line.StartsWith('#') || line.StartsWith("#{", StringComparison.Ordinal)))
            .Where(line => !line.StartsWith("Defaults", StringComparison.Ordinal))
            .Select(line => Regex.Replace(line, @"\s+", " ").Trim())];

    [Fact]
    public void The_grant_is_one_exact_command_starting_the_unit_without_any_wildcard()
    {
        Assert.Equal(
        [
            "Cmnd_Alias AETHEUS_SYSTEM_UPDATE = /bin/systemctl --no-block start aetheus-system-update.service",
            "#{AGENT_USER}# ALL=(root) NOPASSWD: AETHEUS_SYSTEM_UPDATE"
        ], Rules());
        foreach (var rule in Rules())
        {
            Assert.DoesNotMatch(@"[*?\[\]]", rule.Replace("#{AGENT_USER}#", string.Empty, StringComparison.Ordinal));
            Assert.DoesNotContain(",", rule, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_grant_matches_the_argv_the_agent_sends()
    {
        Assert.Equal(["-n", "/bin/systemctl", "--no-block", "start", AgentHelperPaths.SystemUpdateUnit], SystemUpdateUnitRunner.StartArgv);
        Assert.Equal("Cmnd_Alias AETHEUS_SYSTEM_UPDATE = " + string.Join(' ', SystemUpdateUnitRunner.StartArgv.Skip(1)), Rules()[0]);
        Assert.Contains($"SYSTEM_UPDATE_HELPER_PATH=\"{AgentHelperPaths.SystemUpdateHelper}\"\n", Script(), StringComparison.Ordinal);
        Assert.Contains($"SYSTEM_UPDATE_UNIT_PATH=\"/etc/systemd/system/{AgentHelperPaths.SystemUpdateUnit}\"\n", Script(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_unit_runs_the_helper_as_root_outside_any_sandbox_that_breaks_dpkg_and_never_starts_on_its_own()
    {
        var unit = LinuxHostConfigTemplates.Read(Unit);

        Assert.Contains("\nType=oneshot\n", unit, StringComparison.Ordinal);
        Assert.Contains("\nExecStart=#{SYSTEM_UPDATE_HELPER_PATH}#\n", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("\nUser=", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("\n[Install]", unit, StringComparison.Ordinal);
        foreach (var directive in new[] { "ProtectSystem=", "ProtectKernelModules=", "ProtectHome=", "ReadOnlyPaths=" })
            Assert.DoesNotContain("\n" + directive, unit, StringComparison.Ordinal);
        // Finding M1: the unit's limit is only the outer net, far above the agent's wait (the task's 3000 s): reaching it
        // kills dpkg, so it must not be the bound of a normal run.
        var limit = int.Parse(Regex.Match(unit, @"\nTimeoutStartSec=(\d+)\n").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(limit, 3 * ServerSystemUpdateOrder.TimeoutSeconds, 6 * 3600);
    }

    [Fact]
    public void Only_its_own_flag_installs_it_and_the_installer_checks_the_grant_with_visudo()
    {
        var apply = Function("apply_sudoers");
        Assert.Matches(@"if \[ ""\$ENABLE_HOST_SYSTEM_UPDATE"" -eq 1 \]; then\n\s+write_system_update\n\s+else\n\s+remove_system_update\n", apply);
        Assert.DoesNotContain("system_update", Function("write_host_reboot_sudoers"), StringComparison.Ordinal);
        Assert.Contains("--enable-host-system-update)    ENABLE_HOST_SYSTEM_UPDATE=1; mark_explicit HOST_SYSTEM_UPDATE;", Script(), StringComparison.Ordinal);
        Assert.Matches(@"--enable-host-reboot\)\s+ENABLE_HOST_REBOOT=1; mark_explicit HOST_REBOOT; shift ;;", Script());

        var write = Function("write_system_update");
        Assert.Contains("render_host_config system-update/aetheus-system-update \"$SYSTEM_UPDATE_HELPER_PATH\"", write, StringComparison.Ordinal);
        Assert.Contains("chown root:root \"$SYSTEM_UPDATE_HELPER_PATH\"", write, StringComparison.Ordinal);
        Assert.Contains("render_host_config system-update/aetheus-system-update.service \"$SYSTEM_UPDATE_UNIT_PATH\"", write, StringComparison.Ordinal);
        Assert.Contains("chmod 440 \"$SYSTEM_UPDATE_SUDOERS_FILE\"", write, StringComparison.Ordinal);
        Assert.Contains("visudo -cf \"$SYSTEM_UPDATE_SUDOERS_FILE\" || {", write, StringComparison.Ordinal);
    }

    [Fact]
    public void An_upgrade_keeps_the_right_only_where_its_drop_in_is_and_the_ui_cannot_grant_it()
    {
        Assert.Matches(@"if \[ -f ""\$SYSTEM_UPDATE_SUDOERS_FILE"" \]; then\n\s+preserve HOST_SYSTEM_UPDATE ", Function("derive_existing_posture"));
        var supervisor = LinuxHostConfigTemplates.Read("agent-update/agent-posture-upgrade");
        Assert.DoesNotContain("system-update", supervisor, StringComparison.Ordinal);
    }

    [Fact]
    public void The_helper_refuses_any_argument_and_runs_apt_non_interactively_keeping_local_configuration()
    {
        var helper = LinuxHostConfigTemplates.Read(Helper);

        Assert.Contains("if [ \"$#\" -ne 0 ]; then", helper, StringComparison.Ordinal);
        Assert.Contains("DEBIAN_FRONTEND=noninteractive", helper, StringComparison.Ordinal);
        Assert.Contains("NEEDRESTART_MODE=l", helper, StringComparison.Ordinal);
        Assert.Contains("APT_LISTCHANGES_FRONTEND=none", helper, StringComparison.Ordinal);
        Assert.Contains("\nunset APT_CONFIG\n", helper, StringComparison.Ordinal);
        // Finding M1: what touches no dpkg state is bounded; dpkg itself never is, only its wait for the lock.
        Assert.Matches(@"run_bounded ""apt-get update"" 300 \\\n\s+/usr/bin/apt-get -q -o DPkg::Lock::Timeout=300 update\n", helper);
        Assert.Matches(@"run_bounded ""apt-get upgrade \(download\)"" \d+ \\\n\s+/usr/bin/apt-get -q -y -d -o DPkg::Lock::Timeout=300 upgrade --with-new-pkgs\n", helper);
        Assert.Matches(@"run_dpkg_step ""apt-get upgrade \(install\)"" \\\n\s+/usr/bin/apt-get -q -y --no-download -o DPkg::Lock::Timeout=""\$LOCK_WAIT"" \\\n\s+-o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold \\\n\s+upgrade --with-new-pkgs\n", helper);
        Assert.Matches(@"\n\s+/usr/bin/dpkg --force-confdef --force-confold --configure -a >", helper);
        // One timeout, inside run_bounded, and only the index refresh and the download go through it.
        Assert.Single(Regex.Matches(helper, @"/usr/bin/timeout "));
        Assert.Equal(2, Regex.Matches(helper, @"\nrun_bounded """).Count);
        Assert.Contains($"STATE_DIR={Path.GetDirectoryName(AgentHelperPaths.SystemUpdateLog)!.Replace('\\', '/')}\n", helper, StringComparison.Ordinal);
        Assert.Contains(SystemUpdateUnitRunner.StartedMarker, helper, StringComparison.Ordinal);
        Assert.Contains(SystemUpdateUnitRunner.ExitMarker.TrimEnd(), helper, StringComparison.Ordinal);
        // Never a command built from input: no eval, and nothing removed.
        var commands = string.Join('\n', helper.Split('\n').Where(line => !line.TrimStart().StartsWith('#')));
        Assert.DoesNotContain("eval", commands, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(remove|purge|autoremove|dist-upgrade|full-upgrade)", commands);
    }
}
