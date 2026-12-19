// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Agent.Core.Services;

namespace Aetheus.Agent.Core.Operations;

/// <summary>O-36: what the host's package manager is doing, read with the agent's own rights (no sudo), so no reboot
/// starts in the middle of dpkg nor after an interrupted one.</summary>
/// <param name="UpdateUnitRunning">The <c>aetheus-system-update.service</c> unit is still running.</param>
/// <param name="Installing">What installs packages now (that unit, or anyone holding the dpkg lock); null when nothing does.</param>
/// <param name="Interrupted">Why dpkg is left half-done (an interrupted run, unconfigured packages); null when it is clean.
/// Only read when nothing installs: during an installation those states are normal.</param>
/// <param name="Unreadable">Why the state could not be read (a reading failed); null when every reading answered. An
/// unknown state is never a clean one: while it is set, <paramref name="Interrupted"/> is not read and says nothing, and no
/// reboot follows (the agent refuses the order, the backend postpones).</param>
public sealed record HostPackageState(bool UpdateUnitRunning, string? Installing, string? Interrupted, string? Unreadable = null)
{
    /// <summary>Nothing read: off Linux, where Aetheus neither updates nor reboots the host.</summary>
    public static readonly HostPackageState NotRead = new(false, null, null);
}

/// <summary>O-36: reads <see cref="HostPackageState"/>. Off Linux it says nothing.</summary>
public interface IHostPackageActivityProbe
{
    Task<HostPackageState> ReadAsync(CancellationToken ct);
}

/// <summary>
/// Four readings, none privileged. The update unit still running (<c>systemctl show</c>): it outlives its task when the
/// agent restarts or the task's limit comes first. The dpkg lock held by anyone (apt, dpkg, unattended-upgrades): the
/// lock files are root's (0640), so the agent cannot try them; instead it matches their device and inode
/// (<c>stat</c>, which needs no read right) against the kernel's table of held file locks, <c>/proc/locks</c>
/// (world-readable, not hidden by the agent's <c>ProtectProc=invisible</c>). Then, when nothing installs, whether dpkg was
/// interrupted: files left in <c>/var/lib/dpkg/updates</c> (dpkg's own journal of a run it did not finish), or anything
/// <c>dpkg --audit</c> reports (half-installed or unconfigured packages). A reading that fails (<c>systemctl show</c>
/// exiting non-zero or without a state, <c>/proc/locks</c> unreadable, a dpkg lock file whose device and inode
/// <c>stat</c> does not give, dpkg's journal that cannot be listed, <c>dpkg --audit</c> failing without reporting anything)
/// never counts as clean: the state is unknown (<see cref="HostPackageState.Unreadable"/>, with what failed), so the
/// backend postpones the reboot as for an installation and, when the postponement runs out, gives up the night with a
/// server alert, and the agent's own guard refuses a reboot order. An installation seen by another reading is still said.
/// </summary>
internal sealed class HostPackageActivityProbe(
    IShellRunner shell, Func<string, string?>? readText = null, Func<string, bool?>? hasEntries = null, bool? isLinux = null)
    : IHostPackageActivityProbe
{
    internal const string ProcLocks = "/proc/locks";
    internal const string DpkgUpdates = "/var/lib/dpkg/updates";

    /// <summary>The locks apt and dpkg take (<c>lock-frontend</c> first, then <c>lock</c>).</summary>
    internal static readonly IReadOnlyList<string> DpkgLocks = ["/var/lib/dpkg/lock-frontend", "/var/lib/dpkg/lock"];

    /// <summary><c>%D</c>: the device number in hex, <c>%i</c>: the inode, one line per lock file that exists.</summary>
    internal static readonly IReadOnlyList<string> StatArgv = ["-L", "--format=%D:%i", "--", .. DpkgLocks];

    internal const string LockHeld = "the dpkg lock is held (apt, dpkg or unattended-upgrades is installing packages)";

    private const int DetailLength = 160;
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);

    private readonly Func<string, string?> _readText = readText ?? ReadFile;
    private readonly Func<string, bool?> _hasEntries = hasEntries ?? HasEntries;
    private readonly bool _isLinux = isLinux ?? OperatingSystem.IsLinux();

    public async Task<HostPackageState> ReadAsync(CancellationToken ct)
    {
        if (!_isLinux) return HostPackageState.NotRead;

        List<string> unreadable = [];
        var show = await shell.RunExecAsync("systemctl",
            ["show", "--property=ActiveState", "--", AgentHelperPaths.SystemUpdateUnit], ct, CallTimeout).ConfigureAwait(false);
        var unit = show.ExitCode == 0 ? UnitState.Parse(show.StdOut) : null;
        if (unit?.Running == true)
            return new HostPackageState(true, $"{AgentHelperPaths.SystemUpdateUnit} is running", null);
        if (unit is null)
            unreadable.Add(Failed(string.Create(CultureInfo.InvariantCulture, $"systemctl show failed (exit {show.ExitCode})"), show.StdErr));
        else if (unit.ActiveState.Length == 0)
            unreadable.Add("systemctl show gave no state for " + AgentHelperPaths.SystemUpdateUnit);

        var (held, lockUnreadable) = await ReadLockAsync(ct).ConfigureAwait(false);
        if (held)
            return new HostPackageState(false, LockHeld, null, Join(unreadable));
        if (lockUnreadable is not null)
            unreadable.Add(lockUnreadable);
        // Unknown whether something installs: dpkg's half-done states may be an installation's normal ones, so they are
        // not read, and nothing here is clean.
        if (unreadable.Count > 0)
            return new HostPackageState(false, null, null, Join(unreadable));

        var (interrupted, dpkgUnreadable) = await ReadInterruptedAsync(ct).ConfigureAwait(false);
        return new HostPackageState(false, null, interrupted, dpkgUnreadable);
    }

    /// <summary>Whether a dpkg lock is held; else why that could not be told (null when it could).</summary>
    private async Task<(bool Held, string? Unreadable)> ReadLockAsync(CancellationToken ct)
    {
        var locks = _readText(ProcLocks);
        if (locks is null) return (false, $"{ProcLocks} could not be read");
        if (locks.Length == 0) return (false, null); // the kernel holds no file lock at all
        var stat = await shell.RunExecAsync("stat", StatArgv, ct, CallTimeout).ConfigureAwait(false);
        var files = stat.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ProcLocksReader.ParseStat)
            .ToList();
        var read = files.OfType<LockedFile>().ToHashSet();
        if (read.Count > 0 && ProcLocksReader.HeldFiles(locks).Overlaps(read))
            return (true, null);
        // Every dpkg lock file must give its device and inode: one that does not could be the held one.
        if (stat.ExitCode != 0 || files.Count != DpkgLocks.Count || files.Any(file => file is null))
        {
            return (false, Failed(string.Create(CultureInfo.InvariantCulture,
                $"the dpkg lock files could not be read (stat exit {stat.ExitCode}, {read.Count} of {DpkgLocks.Count} read)"), stat.StdErr));
        }

        return (false, null);
    }

    /// <summary>Why dpkg is left half-done (null when clean); else why that could not be told (null when it could).</summary>
    private async Task<(string? Interrupted, string? Unreadable)> ReadInterruptedAsync(CancellationToken ct)
    {
        switch (_hasEntries(DpkgUpdates))
        {
            case null:
                return (null, $"{DpkgUpdates} could not be listed");
            case true:
                return ($"dpkg was interrupted: {DpkgUpdates} is not empty (run 'dpkg --configure -a')", null);
        }

        var audit = await shell.RunExecAsync("dpkg", ["--audit"], ct, CallTimeout).ConfigureAwait(false);
        if (FirstLine(audit.StdOut) is { } first)
            return ("dpkg --audit reports packages left half-done: " + first, null);
        if (audit.ExitCode != 0)
        {
            return (null, Failed(string.Create(CultureInfo.InvariantCulture,
                $"dpkg --audit failed (exit {audit.ExitCode}) without reporting anything"), audit.StdErr));
        }

        return (null, null);
    }

    private static string? FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() is { } line
            ? line[..Math.Min(line.Length, DetailLength)]
            : null;

    /// <summary>What failed, with the first line of its error output when it gave one.</summary>
    private static string Failed(string what, string stdErr) => FirstLine(stdErr) is { } error ? $"{what}: {error}" : what;

    private static string? Join(List<string> reasons) => reasons.Count == 0 ? null : string.Join("; ", reasons);

    /// <summary>Whether the directory holds anything; null when it cannot be told (missing, unreadable): dpkg always has it.</summary>
    private static bool? HasEntries(string directory)
    {
        try
        {
            return Directory.Exists(directory) ? Directory.EnumerateFileSystemEntries(directory).Any() : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ReadFile(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
