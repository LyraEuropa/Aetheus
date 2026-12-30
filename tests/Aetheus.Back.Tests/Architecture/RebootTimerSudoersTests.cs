// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// ADR-066 (Controlled Sudo Escalation recipe, vetted helper): the agent sets the hour of the host's own nightly reboot
/// through ONE root-owned helper, <c>reboot-timer</c>, granted by path with the host-reboot right and nothing else. The
/// behaviour itself (refused arguments, files, clock changes) is proved by <c>tests/js/deploy</c> and
/// <c>tests/nightly-reboot</c>; this holds the shape of the grant and of the reboot unit.
/// </summary>
public sealed class RebootTimerSudoersTests
{
    private const string DropIn = "reboot/sudoers.d/aetheus-reboot-timer";

    private static string Installer() => LinuxHostConfigTemplates.Installer().Replace("\r\n", "\n", StringComparison.Ordinal);

    private static List<string> Settings(string template) =>
        [.. LinuxHostConfigTemplates.Read(template).Split('\n')
            .Where(line => line.Length > 0 && (!line.StartsWith('#') || line.StartsWith("#{", StringComparison.Ordinal)))];

    [Fact]
    public void The_grant_is_the_helper_alone_in_a_reset_environment()
    {
        Assert.Equal(
        [
            "Cmnd_Alias AETHEUS_REBOOT_TIMER = #{REBOOT_TIMER_HELPER_PATH}#",
            "Defaults!AETHEUS_REBOOT_TIMER timestamp_timeout=0",
            "Defaults!AETHEUS_REBOOT_TIMER env_reset",
            "Defaults!AETHEUS_REBOOT_TIMER !setenv",
            "Defaults!AETHEUS_REBOOT_TIMER secure_path=\"/usr/sbin:/usr/bin:/sbin:/bin\"",
            "#{AGENT_USER}# ALL=(root) NOPASSWD: AETHEUS_REBOOT_TIMER"
        ], Settings(DropIn));
        Assert.Contains("REBOOT_TIMER_HELPER_PATH=\"/usr/local/lib/aetheus/reboot-timer\"\n", Installer(), StringComparison.Ordinal);
    }

    [Fact]
    public void Only_the_host_reboot_right_brings_it_and_the_ui_cannot_grant_it()
    {
        Assert.Single(Regex.Matches(Installer(), @"^\s+write_reboot_timer$", RegexOptions.Multiline));
        Assert.DoesNotContain("--enable-reboot-timer", Installer(), StringComparison.Ordinal);
        Assert.DoesNotContain("reboot-timer", LinuxHostConfigTemplates.Read("agent-update/agent-posture-upgrade"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_reboot_is_direct_never_a_script_and_no_limit_of_the_unit_can_cancel_it()
    {
        var unit = Settings("reboot/aetheus-nightly-reboot.service");

        Assert.Equal(["ExecStart=/bin/systemctl reboot"], unit.Where(line => line.StartsWith("ExecStart=", StringComparison.Ordinal)));
        // The wait for packages may fail or run out of time ("-", timeout): the reboot follows either way.
        Assert.Contains("ExecStartPre=-/usr/bin/timeout --kill-after=10 930 /usr/local/lib/aetheus/nightly-reboot-check wait-packages", unit);
        Assert.Contains("TimeoutStartSec=infinity", unit);
        Assert.DoesNotContain("[Install]", unit);
    }
}
