// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.AgentUpdate;

/// <summary>
/// The local directory one process unpacks its adopted agent release into (ADR-062), and the marker that
/// tells the next process whether that process is still alive.
/// <para>
/// Ownership protocol. The directory is named by a GUID no other process picks. Claiming it creates the
/// directory, then creates the <see cref="OwnerFile"/> marker inside it with <see cref="FileMode.CreateNew"/>
/// (the creation is atomic: of two claimers of one directory only one gets the marker, the other fails with
/// an <see cref="IOException"/>) and keeps it open with <see cref="FileShare.None"/> for the life of the
/// process. A sweep run by a later process removes a sibling cache whose marker it cannot open (the opening
/// succeeds only when no process holds it).
/// </para>
/// <para>
/// Assumptions of that protocol. (1) The cache root is on a local file system: <see cref="FileShare.None"/>
/// is a mandatory share mode on Windows and an advisory <c>flock</c> on Unix, honoured by .NET processes and
/// not reliable over NFS or SMB. (2) Every process that shares the root creates its cache with this class. (3)
/// A process that ends cleanly deletes its marker and directory; one that is killed leaves the directory (and
/// on Unix the marker), whose lock the operating system has dropped, so the next sweep removes it. On Windows
/// the operating system deletes the marker when the killed process's handle closes, and the directory is then
/// removed once it is older than <see cref="UnclaimedGrace"/>. (4) The gap between creating the directory and
/// creating its marker is covered by that same grace, measured on the directory's last write time against the
/// clock of the sweeping process: a marker-less directory younger than the grace is never removed.
/// </para>
/// </summary>
internal sealed class AgentReleaseCacheDirectory(string location, TimeProvider timeProvider, ILogger logger) : IDisposable
{
    /// <summary>The marker a live process holds open in its own cache directory.</summary>
    internal const string OwnerFile = ".owner";

    /// <summary>A sweep looks at no more abandoned caches than this, so a crowded cache root never delays a refresh.</summary>
    internal const int SweepLimit = 20;

    /// <summary>A sibling cache without its marker may be a process between creating it and claiming it.</summary>
    internal static readonly TimeSpan UnclaimedGrace = TimeSpan.FromMinutes(10);

    private readonly object _sync = new();
    private FileStream? _owner;
    private bool _released;

    /// <summary>This process's cache directory (not created until <see cref="Claim"/>).</summary>
    public string Location { get; } = location;

    /// <summary>Creates the directory and its marker once, then, on that first call, removes the caches a
    /// crashed process left beside it. Throws <see cref="ObjectDisposedException"/> once released, so a
    /// late caller never re-creates a cache that was removed at stop.</summary>
    public void Claim()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_released, this);
            if (_owner is not null)
                return;
            Directory.CreateDirectory(Location);
            _owner = new FileStream(
                Path.Combine(Location, OwnerFile),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            SweepAbandoned();
        }
    }

    /// <summary>Releases the marker first, so nothing holds the directory, then deletes the directory.
    /// Idempotent: the stop and the dispose both call it.</summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_released)
                return;
            _released = true;
            _owner?.Dispose();
            _owner = null;
            Delete(Location);
        }
    }

    /// <summary>Removes <paramref name="directory"/> (the cache or one release in it). A download still
    /// reading an old archive can hold it open (Windows): it is a disposable cache, removed again at the
    /// next adoption, at stop or by the sweep of the next process.</summary>
    public void Delete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation(ex, "Agent release cache {Directory} could not be removed yet", directory);
        }
    }

    /// <summary>A sibling directory named like the ones this class creates (a GUID), whose marker no live
    /// process holds open or which never got a marker and is older than <see cref="UnclaimedGrace"/>.
    /// Only abandoned directories count against <see cref="SweepLimit"/>. A failure is logged and never
    /// stops the refresh.</summary>
    private void SweepAbandoned()
    {
        var root = Path.GetDirectoryName(Location)!;
        var own = Path.GetFileName(Location);
        try
        {
            foreach (var sibling in Directory.EnumerateDirectories(root)
                         .Where(candidate => Guid.TryParseExact(Path.GetFileName(candidate), "N", out _)
                                             && !string.Equals(Path.GetFileName(candidate), own, StringComparison.OrdinalIgnoreCase))
                         .Where(IsAbandoned)
                         .Take(SweepLimit)
                         .ToList())
            {
                logger.LogInformation("Removing the agent release cache {Directory} a stopped process left behind", sibling);
                Delete(sibling);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Mandatory: the sweep is housekeeping; the refresh goes on without it.
            logger.LogInformation(ex, "The agent release cache root {Directory} could not be swept", root);
        }
    }

    private bool IsAbandoned(string directory)
    {
        var marker = Path.Combine(directory, OwnerFile);
        if (!File.Exists(marker))
            return timeProvider.GetUtcNow().UtcDateTime - Directory.GetLastWriteTimeUtc(directory) > UnclaimedGrace;
        try
        {
            using var probe = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.None);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Mandatory: being refused the marker is the only way to learn that a live process holds it.
            return false;
        }
    }
}
