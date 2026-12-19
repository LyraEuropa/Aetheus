// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Collectors.MachineReboot;
using Aetheus.Agent.Core.Operations;
using Aetheus.Agent.Core.Services;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// O-36: how the agent tells that packages are being installed (no reboot in the middle of dpkg) or that dpkg was left
/// half-done (no reboot after a failed dpkg). systemctl, stat and dpkg are a substituted shell; /proc/locks is a string and
/// /var/lib/dpkg/updates a flag. Nothing of this machine is read.
/// </summary>
public sealed class HostPackageActivityProbeTests
{
    // A held write lock on device 08:01 inode 131090, as the kernel lists it, and an unrelated one on 00:19.
    private const string Locks = "1: POSIX  ADVISORY  WRITE 4242 08:01:131090 0 EOF\n2: FLOCK  ADVISORY  WRITE 77 00:19:555 0 EOF\n";

    private readonly IShellRunner _shell = Substitute.For<IShellRunner>();
    private string _unit = "ActiveState=inactive\n";
    private int _unitExit;
    // stat --format=%D:%i: device 0x801 (major 8, minor 1), as glibc encodes it.
    private string _stat = "801:131090\n801:131091\n";
    private int _statExit;
    private string? _procLocks = Locks;
    // Whether /var/lib/dpkg/updates holds files; null when it could not be listed.
    private bool? _updatesPending = false;
    private string _audit = string.Empty;
    private int? _auditExit;

    public HostPackageActivityProbeTests()
    {
        _shell.RunExecAsync("systemctl", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(_ => new ShellExecResult(_unitExit, _unit, _unitExit == 0 ? string.Empty : "Failed to connect to bus"));
        _shell.RunExecAsync("stat", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(_ => new ShellExecResult(_statExit, _stat, _statExit == 0 ? string.Empty : "stat: cannot statx '/var/lib/dpkg/lock-frontend'"));
        _shell.RunExecAsync("dpkg", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(_ => new ShellExecResult(_auditExit ?? (_audit.Length > 0 ? 1 : 0), _audit, _auditExit is null ? string.Empty : "dpkg: error"));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<HostPackageState> ReadAsync(bool isLinux = true) =>
        new HostPackageActivityProbe(_shell,
            path => path == HostPackageActivityProbe.ProcLocks ? _procLocks : null,
            path => path == HostPackageActivityProbe.DpkgUpdates ? _updatesPending : false,
            isLinux).ReadAsync(Ct);

    [Theory]
    [InlineData("active")]
    [InlineData("activating")]
    [InlineData("deactivating")]
    public async Task The_update_unit_still_running_is_activity(string state)
    {
        _unit = $"ActiveState={state}\n";

        var read = await ReadAsync();

        Assert.True(read.UpdateUnitRunning);
        Assert.Equal("aetheus-system-update.service is running", read.Installing);
        Assert.Null(read.Interrupted);
    }

    [Fact]
    public async Task A_held_dpkg_lock_is_activity()
    {
        var read = await ReadAsync();

        Assert.False(read.UpdateUnitRunning);
        Assert.Equal(HostPackageActivityProbe.LockHeld, read.Installing);
        await _shell.Received(1).RunExecAsync("stat",
            Arg.Is<IReadOnlyList<string>>(argv => argv.SequenceEqual(new[] { "-L", "--format=%D:%i", "--", "/var/lib/dpkg/lock-frontend", "/var/lib/dpkg/lock" })),
            Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>());
    }

    [Fact]
    public async Task The_same_inode_on_another_device_is_not_the_dpkg_lock()
    {
        // Inode 131090 again, but on device 0xfd01 (major 253, minor 1): another file system, another file.
        _stat = "fd01:131090\nfd01:131091\n";

        Assert.Null((await ReadAsync()).Installing);
    }

    [Fact]
    public async Task Locks_on_other_files_are_not_activity()
    {
        _stat = "801:999\n801:998\n";

        Assert.Equal(new HostPackageState(false, null, null), await ReadAsync());
    }

    [Fact]
    public async Task An_unreadable_lock_table_is_an_unknown_state_never_a_clean_one()
    {
        _procLocks = null;
        _updatesPending = true; // not read: an unknown state says nothing of dpkg's journal either

        var read = await ReadAsync();

        Assert.Null(read.Installing);
        Assert.Null(read.Interrupted);
        Assert.NotNull(read.Unreadable);
        Assert.Contains(HostPackageActivityProbe.ProcLocks, read.Unreadable, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_lock_table_holds_no_lock()
    {
        _procLocks = string.Empty;

        Assert.Equal(new HostPackageState(false, null, null), await ReadAsync());
    }

    [Fact]
    public async Task A_failing_systemctl_show_is_an_unknown_state_never_a_clean_one()
    {
        _unitExit = 1;
        _stat = "801:999\n801:998\n";
        _updatesPending = true;

        var read = await ReadAsync();

        Assert.False(read.UpdateUnitRunning);
        Assert.Null(read.Installing);
        Assert.Null(read.Interrupted);
        Assert.NotNull(read.Unreadable);
        Assert.Contains("systemctl show", read.Unreadable, StringComparison.Ordinal);
        Assert.Contains("exit 1", read.Unreadable, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_systemctl_show_still_says_a_held_dpkg_lock()
    {
        _unitExit = 1;

        var read = await ReadAsync();

        Assert.Equal(HostPackageActivityProbe.LockHeld, read.Installing);
        Assert.NotNull(read.Unreadable);
    }

    [Theory]
    [InlineData(1, "")] // no dpkg lock file could be read
    [InlineData(1, "801:999\n")] // one of the two could not be read
    [InlineData(0, "")] // nothing printed at all
    [InlineData(0, "not-a-device\n801:999\n")] // a line that is no device:inode
    public async Task Dpkg_lock_files_whose_device_and_inode_cannot_be_read_are_an_unknown_state(int exit, string stat)
    {
        _statExit = exit;
        _stat = stat;

        var read = await ReadAsync();

        Assert.Null(read.Installing);
        Assert.Null(read.Interrupted);
        Assert.NotNull(read.Unreadable);
        Assert.Contains("dpkg lock", read.Unreadable, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_dpkg_audit_that_fails_without_saying_anything_is_an_unknown_state_never_a_clean_one()
    {
        _stat = "801:999\n801:998\n";
        _auditExit = 2;

        var read = await ReadAsync();

        Assert.Null(read.Installing);
        Assert.Null(read.Interrupted);
        Assert.NotNull(read.Unreadable);
        Assert.Contains("dpkg --audit", read.Unreadable, StringComparison.Ordinal);
        Assert.Contains("exit 2", read.Unreadable, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unlistable_dpkg_journal_is_an_unknown_state_never_a_clean_one()
    {
        _stat = "801:999\n801:998\n";
        _updatesPending = null;

        var read = await ReadAsync();

        Assert.Null(read.Interrupted);
        Assert.NotNull(read.Unreadable);
        Assert.Contains(HostPackageActivityProbe.DpkgUpdates, read.Unreadable, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_reading_answering_and_nothing_to_report_is_a_clean_state()
    {
        _stat = "801:999\n801:998\n";

        Assert.Equal(new HostPackageState(false, null, null, null), await ReadAsync());
    }

    [Fact]
    public async Task Files_left_in_dpkgs_updates_directory_say_dpkg_was_interrupted()
    {
        _stat = "801:999\n801:998\n";
        _updatesPending = true;

        var read = await ReadAsync();

        Assert.Null(read.Installing);
        Assert.StartsWith("dpkg was interrupted", read.Interrupted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Anything_dpkg_audit_reports_says_dpkg_was_left_half_done()
    {
        _stat = "801:999\n801:998\n";
        _audit = "The following packages are only half configured, probably due to problems\nconfiguring them the first time.\n";

        var read = await ReadAsync();

        Assert.StartsWith("dpkg --audit reports packages left half-done: The following packages are only half configured",
            read.Interrupted, StringComparison.Ordinal);
        await _shell.Received(1).RunExecAsync("dpkg",
            Arg.Is<IReadOnlyList<string>>(argv => argv.SequenceEqual(new[] { "--audit" })), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>());
    }

    [Fact]
    public async Task While_packages_install_an_unfinished_dpkg_is_normal_and_not_reported()
    {
        _updatesPending = true;

        var read = await ReadAsync();

        Assert.NotNull(read.Installing);
        Assert.Null(read.Interrupted);
    }

    [Fact]
    public async Task Off_linux_nothing_is_read()
    {
        Assert.Equal(HostPackageState.NotRead, await ReadAsync(isLinux: false));
        Assert.Empty(_shell.ReceivedCalls());
    }

    [Fact]
    public void The_lock_table_gives_device_and_inode_of_every_locked_file() =>
        Assert.Equal([new LockedFile(0, 0x19, 555), new LockedFile(8, 1, 131090)],
            ProcLocksReader.HeldFiles(Locks).OrderBy(file => file.Inode));

    [Theory]
    [InlineData("801:131090", 8u, 1u)]
    [InlineData("fd01:42", 253u, 1u)]
    [InlineData("10301:7", 259u, 1u)] // NVMe: major 259
    [InlineData("100000100001:7", 4096u, 0x101u)] // a major above 0xfff and a minor above 0xff: glibc's high bits
    public void Stat_device_numbers_are_decoded_as_glibc_does(string line, uint major, uint minor)
    {
        var file = ProcLocksReader.ParseStat(line);

        Assert.Equal(major, file?.Major);
        Assert.Equal(minor, file?.Minor);
    }

    [Fact]
    public async Task The_heartbeat_reading_carries_the_package_state_and_when_it_was_read()
    {
        var probe = Substitute.For<IHostPackageActivityProbe>();
        probe.ReadAsync(Arg.Any<CancellationToken>()).Returns(new HostPackageState(true, "aetheus-system-update.service is running", null));
        var at = new DateTimeOffset(2026, 11, 7, 1, 2, 3, TimeSpan.Zero);

        var data = await new MachineRebootCollector(new NoFiles(), false, "Europe/Paris", probe, new FakeTimeProvider(at)).CollectAsync(Ct);

        Assert.Equal("aetheus-system-update.service is running", data.PackageActivity);
        Assert.True(data.SystemUpdateRunning);
        Assert.Null(data.PackagesInterrupted);
        Assert.Equal(at.UtcDateTime, data.CollectedAtUtc);
    }

    [Fact]
    public async Task The_heartbeat_reading_carries_an_unknown_package_state()
    {
        var probe = Substitute.For<IHostPackageActivityProbe>();
        probe.ReadAsync(Arg.Any<CancellationToken>())
            .Returns(new HostPackageState(false, null, null, "systemctl show failed (exit 1)"));

        var data = await new MachineRebootCollector(new NoFiles(), false, "Europe/Paris", probe).CollectAsync(Ct);

        Assert.Equal("systemctl show failed (exit 1)", data.PackageStateUnknown);
        Assert.Null(data.PackageActivity);
        Assert.Null(data.PackagesInterrupted);
    }

    [Fact]
    public async Task The_heartbeat_reading_carries_an_interrupted_dpkg()
    {
        var probe = Substitute.For<IHostPackageActivityProbe>();
        probe.ReadAsync(Arg.Any<CancellationToken>()).Returns(new HostPackageState(false, null, "dpkg was interrupted"));

        var data = await new MachineRebootCollector(new NoFiles(), false, "Europe/Paris", probe).CollectAsync(Ct);

        Assert.Equal("dpkg was interrupted", data.PackagesInterrupted);
        Assert.False(data.SystemUpdateRunning);
    }

    private sealed class NoFiles : IMachineRebootHostFiles
    {
        public string? ReadText(string path) => null;
        public IReadOnlyList<string> ListFiles(string directory) => [];
        public IReadOnlyList<string> ListDirectories(string directory) => [];
        public bool FileExists(string path) => false;
    }
}
