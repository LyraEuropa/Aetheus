// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Collectors.MachineJobs;

namespace Aetheus.Agent.Core.Tests;

/// <summary>The name of a machine job is the program its cron command runs, never a shell wrapper or a lookup that only tests
/// the program exists: the Debian sysstat line used to be named "command" (about 144 planner entries a day).</summary>
public sealed class CronCommandProgramTests
{
    [Theory]
    [InlineData("command -v debian-sa1 > /dev/null && debian-sa1 1 1", "debian-sa1")]
    [InlineData("command -v debian-sa1 > /dev/null && debian-sa1 60 2", "debian-sa1")]
    [InlineData("command -V debian-sa1 > /dev/null && debian-sa1 1 1", "debian-sa1")]
    [InlineData("command foo --bar", "foo")]
    [InlineData("command -v foo", "foo")]
    [InlineData("type foo > /dev/null && /usr/local/bin/foo --token=hunter2", "foo")]
    [InlineData("which foo >/dev/null 2>&1 && foo run", "foo")]
    [InlineData("hash foo 2>/dev/null && foo run", "foo")]
    [InlineData("sudo command foo --bar", "foo")]
    [InlineData("cd / && run-parts --report /etc/cron.hourly", "run-parts")]
    [InlineData("/usr/bin/php /var/www/cron.php --token=hunter2", "php")]
    public void ProgramOf_SkipsWrappersAndLookups_AndNamesTheProgram(string command, string expected) =>
        Assert.Equal(expected, CronCommand.ProgramOf(command));
}
