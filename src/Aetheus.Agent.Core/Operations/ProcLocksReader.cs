// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text.RegularExpressions;

namespace Aetheus.Agent.Core.Operations;

/// <summary>O-36: a file as the kernel names it in its lock table: device (major, minor) and inode.</summary>
internal readonly record struct LockedFile(uint Major, uint Minor, ulong Inode);

/// <summary>O-36: reads the kernel's table of held file locks, <c>/proc/locks</c>, and <c>stat</c>'s naming of the dpkg lock
/// files, so both are compared by device and inode (an inode number alone repeats across file systems). Partial only for
/// the generated regular expression.</summary>
internal static partial class ProcLocksReader
{
    /// <summary>The files the table lists: <c>major:minor:inode</c>, major and minor in hex.</summary>
    public static HashSet<LockedFile> HeldFiles(string procLocks) =>
        [.. LockedFileField().Matches(procLocks).Select(match => new LockedFile(
            uint.Parse(match.Groups["major"].Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture),
            uint.Parse(match.Groups["minor"].Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture),
            ulong.Parse(match.Groups["inode"].Value, CultureInfo.InvariantCulture)))];

    /// <summary>One line of <c>stat --format=%D:%i</c>: the device number in hex (glibc's encoding of major and minor), then
    /// the inode; null when the line is not that.</summary>
    public static LockedFile? ParseStat(string line)
    {
        var parts = line.Split(':');
        if (parts.Length != 2
            || !ulong.TryParse(parts[0], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var device)
            || !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var inode))
        {
            return null;
        }

        // gnu_dev_major / gnu_dev_minor.
        var major = (uint)(((device >> 8) & 0xfff) | ((device >> 32) & 0xfffff000));
        var minor = (uint)((device & 0xff) | ((device >> 12) & 0xffffff00));
        return new LockedFile(major, minor, inode);
    }

    [GeneratedRegex(@"\s(?<major>[0-9a-fA-F]{1,8}):(?<minor>[0-9a-fA-F]{1,8}):(?<inode>\d{1,19})\s", RegexOptions.CultureInvariant)]
    private static partial Regex LockedFileField();
}
