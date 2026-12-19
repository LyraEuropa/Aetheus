// SPDX-License-Identifier: EUPL-1.2
using System.IO.Compression;

namespace Aetheus.Agent.Core.Functions;

/// <summary>
/// Port of the former <c>ensure-node-runtime.sh</c> script, which the ported scripts load: resolves the
/// exact Node.js the release toolchain requires. The host <c>node</c> is kept when it reports that
/// exact version; otherwise the official archive of the agent's platform, pinned by SHA-256, is installed
/// under <c>$HOME/.aetheus</c>, one installer at a time behind an installation lock, extracted into a
/// staging directory and moved into place only once the extracted runtime answers with the pinned version.
/// O-16 (ADR-064): a Windows x64 agent gets the official win-x64 zip of the same version, pinned by its own
/// digest from the release's SHASUMS256.txt, extracted in-process (no <c>tar</c> needed), under
/// <c>%USERPROFILE%\.aetheus</c> when the service has no <c>HOME</c>.
///
/// Differences, deliberate: the archive is downloaded and checked in-process instead of through
/// <c>curl</c> and <c>sha256sum</c> (same URL, same digest, same retry policy), so only <c>tar</c> is
/// required on Linux; and the lock is a file created exclusively at the script's lock path rather than a
/// directory, which still excludes a script run holding that path as a directory, and the other way
/// round.
/// </summary>
/// <param name="tools">The process, download and platform seam.</param>
/// <param name="archive">Replaces the platform's official archive (tests); null keeps the official one.</param>
internal sealed class PinnedNodeRuntime(IPipelineFunctionTools tools, PinnedDownload? archive = null)
{
    internal const string Version = "26.13.1";
    internal const string LinuxX64Sha256 = "518674de2b621728a5e4486f5fb3b7d2900bb3cc4aa97969edaa463db99f9778";
    internal const string ArchiveUrl = "https://nodejs.org/dist/v" + Version + "/node-v" + Version + "-linux-x64.tar.gz";

    /// <summary>From https://nodejs.org/dist/v26.13.1/SHASUMS256.txt, the line of <c>node-v26.13.1-win-x64.zip</c>.</summary>
    internal const string WindowsX64Sha256 = "e2edda75bfb089654705cf65a13b58933bfd5f57148e8ebda916f58a2474f1f7";
    internal const string WindowsArchiveUrl = "https://nodejs.org/dist/v" + Version + "/node-v" + Version + "-win-x64.zip";
    private const int LockAttempts = 120;

    /// <summary>The official Linux x64 archive at the digest the script pinned.</summary>
    internal static readonly PinnedDownload OfficialArchive = new(new Uri(ArchiveUrl), LinuxX64Sha256);

    /// <summary>The official Windows x64 zip at the digest its release published.</summary>
    internal static readonly PinnedDownload OfficialWindowsArchive = new(new Uri(WindowsArchiveUrl), WindowsX64Sha256);

    private static readonly NodePlatform LinuxX64 =
        new($"node-v{Version}-linux-x64", OfficialArchive, Path.Combine("bin", "node"), IsZip: false);

    private static readonly NodePlatform WindowsX64 =
        new($"node-v{Version}-win-x64", OfficialWindowsArchive, "node.exe", IsZip: true);

    /// <summary>The pinned runtime of the agent's platform, or null where none is pinned.</summary>
    internal static NodePlatform? PlatformOf(IPipelineFunctionTools tools) =>
        tools.IsLinuxX64 ? LinuxX64 : tools.IsWindowsX64 ? WindowsX64 : null;

    public async Task<ToolchainResolution> ResolveAsync(PipelineFunctionContext context, CancellationToken cancellationToken)
    {
        var system = FunctionShell.FindOnPath(context, "node");
        if (await HasRuntimeAsync(context, system, cancellationToken).ConfigureAwait(false))
            return ToolchainResolution.Found(system!);

        if (PlatformOf(tools) is not { } platform)
            return ToolchainResolution.Failed($"Pinned Node.js {Version} bootstrap supports Linux x86_64 and Windows x64 only");
        var home = FunctionShell.Variable(context, "HOME")
                   ?? (platform.IsZip ? FunctionShell.Variable(context, "USERPROFILE") : null);
        if (home is null)
            return ToolchainResolution.Failed(platform.IsZip
                ? "HOME or USERPROFILE is required to install pinned Node.js"
                : "HOME is required to install pinned Node.js without root");
        var installDirectory = Path.Combine(home, ".aetheus", platform.DirectoryName);
        var local = Path.Combine(installDirectory, platform.Executable);
        if (await HasRuntimeAsync(context, local, cancellationToken).ConfigureAwait(false))
            return ToolchainResolution.Found(local);

        string? tar = null;
        if (!platform.IsZip && (tar = FunctionShell.FindOnPath(context, "tar")) is null)
            return ToolchainResolution.Failed($"tar is required to install Node.js {Version}");
        var install = new Install(platform with { Archive = archive ?? platform.Archive }, installDirectory, local, tar);
        return await InstallUnderLockAsync(context, install, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The script's <c>has_runtime</c>: executable, and <c>--version</c> prints exactly
    /// <c>v&lt;version&gt;</c>.</summary>
    private async Task<bool> HasRuntimeAsync(PipelineFunctionContext context, string? node, CancellationToken cancellationToken)
    {
        if (node is null || !FunctionShell.IsExecutable(node))
            return false;
        var reported = await FunctionShell
            .CaptureAsync(tools, FunctionShell.StartInfo(context, node, Path.GetDirectoryName(node)!, "--version"), cancellationToken)
            .ConfigureAwait(false);
        return string.Equals(reported, "v" + Version, StringComparison.Ordinal);
    }

    /// <summary>The same check as <see cref="HasRuntimeAsync"/>, for the failure message: null when the runtime
    /// reports exactly <c>v&lt;version&gt;</c>, else what went wrong (not executable, the exit code, or the
    /// version it printed).</summary>
    private async Task<string?> ProbeAsync(PipelineFunctionContext context, string node, CancellationToken cancellationToken)
    {
        if (!FunctionShell.IsExecutable(node))
            return "is missing or not executable";
        var exitCode = 0;
        var reported = await FunctionShell
            .CaptureAsync(tools, FunctionShell.StartInfo(context, node, Path.GetDirectoryName(node)!, "--version"), cancellationToken,
                code => exitCode = code)
            .ConfigureAwait(false);
        if (reported is null)
            return $"--version failed (exit code {exitCode})";
        return string.Equals(reported, "v" + Version, StringComparison.Ordinal) ? null : $"--version printed '{reported}'";
    }

    private async Task<ToolchainResolution> InstallUnderLockAsync(
        PipelineFunctionContext context, Install install, CancellationToken cancellationToken)
    {
        var parent = Path.GetDirectoryName(install.Directory)!;
        Directory.CreateDirectory(parent);
        var lockPath = install.Directory + ".lock";
        for (var attempt = 0; !TryTakeLock(lockPath);)
        {
            if (await HasRuntimeAsync(context, install.Node, cancellationToken).ConfigureAwait(false))
                return ToolchainResolution.Found(install.Node);
            attempt++;
            if (attempt >= LockAttempts)
                return ToolchainResolution.Failed($"Timed out waiting for the pinned Node.js {Version} installation lock");
            await tools.DelayAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
        }

        var archiveFile = Path.Combine(parent, ".node-archive." + Path.GetRandomFileName());
        var staging = Directory.CreateDirectory(Path.Combine(parent, ".node-install." + Path.GetRandomFileName())).FullName;
        try
        {
            if (await HasRuntimeAsync(context, install.Node, cancellationToken).ConfigureAwait(false))
                return ToolchainResolution.Found(install.Node);
            return await InstallAsync(context, install, archiveFile, staging, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(archiveFile);
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
            File.Delete(lockPath);
        }
    }

    private async Task<ToolchainResolution> InstallAsync(
        PipelineFunctionContext context, Install install, string archiveFile, string staging, CancellationToken cancellationToken)
    {
        var pinned = install.Platform.Archive;
        await context.Log($"Installing pinned Node.js {Version} in {install.Directory}").ConfigureAwait(false);
        await tools.DownloadAsync(pinned.Source, archiveFile, cancellationToken).ConfigureAwait(false);
        if (!await FunctionShell.HasSha256Async(archiveFile, pinned.Sha256, cancellationToken).ConfigureAwait(false))
            return ToolchainResolution.Failed($"The downloaded Node.js {Version} archive does not match its pinned SHA-256 ({pinned.Sha256})");

        var extractError = await ExtractAsync(context, install, archiveFile, staging, cancellationToken).ConfigureAwait(false);
        if (extractError is not null)
            return ToolchainResolution.Failed(extractError);
        // The zip keeps its single top directory; tar's --strip-components=1 already removed it.
        var extracted = install.Platform.IsZip ? Path.Combine(staging, install.Platform.DirectoryName) : staging;

        var extractedNode = Path.Combine(extracted, install.Platform.Executable);
        var probe = await ProbeAsync(context, extractedNode, cancellationToken).ConfigureAwait(false);
        if (probe is not null)
            return ToolchainResolution.Failed(
                $"Pinned Node.js {Version} archive could not be verified after extraction: {extractedNode} {probe} " +
                "(exit code 126 is a runtime that cannot be executed, for example a HOME mounted noexec)");
        if (Directory.Exists(install.Directory))
            Directory.Delete(install.Directory, recursive: true);
        Directory.Move(extracted, install.Directory);

        return await HasRuntimeAsync(context, install.Node, cancellationToken).ConfigureAwait(false)
            ? ToolchainResolution.Found(install.Node)
            : ToolchainResolution.Failed($"Pinned Node.js {Version} installation could not be verified");
    }

    /// <summary>Extracts the verified archive into the staging directory: the zip in-process (its entries cannot leave
    /// the destination), the tarball with the host <c>tar</c>. Returns the failure message, or null.</summary>
    private async Task<string?> ExtractAsync(
        PipelineFunctionContext context, Install install, string archiveFile, string staging, CancellationToken cancellationToken)
    {
        if (install.Platform.IsZip)
        {
            await ZipFile.ExtractToDirectoryAsync(archiveFile, staging, cancellationToken).ConfigureAwait(false);
            return null;
        }
        var extract = await tools.RunAsync(
            FunctionShell.StartInfo(context, install.Tar!, staging, "-xzf", archiveFile, "--strip-components=1", "-C", staging),
            (line, level) => context.Log(line, level),
            cancellationToken).ConfigureAwait(false);
        return extract.ExitCode == 0 ? null : $"tar could not extract the Node.js {Version} archive (exit code {extract.ExitCode})";
    }

    /// <summary>The script's <c>mkdir "$LOCK_DIR"</c>: succeeds for one caller only, whether the other
    /// holder is this port (a file) or the script (a directory).</summary>
    private static bool TryTakeLock(string lockPath)
    {
        try
        {
            using var _ = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>A platform's pinned runtime: its install directory name, its archive, the runtime's path inside
    /// the extracted archive, and whether the archive is a zip (else a tarball).</summary>
    internal sealed record NodePlatform(string DirectoryName, PinnedDownload Archive, string Executable, bool IsZip);

    private sealed record Install(NodePlatform Platform, string Directory, string Node, string? Tar);
}
