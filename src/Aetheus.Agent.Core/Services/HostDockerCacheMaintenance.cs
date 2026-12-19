// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Agent.Core.Services;

/// <summary>
/// The host part of the agent's Docker storage maintenance (user decision 2026-12-11): the default builder's
/// cache, which every build without <c>BUILDX_BUILDER</c> fills and nothing else ever pruned, is bounded by the
/// same age and size as the agent's own builder, and dangling images (untagged, used by no container) are removed.
/// Tagged images, containers, volumes and the other Aetheus builders of the host are never mutated: a builder
/// volume that is not the current builder's is only reported.
/// </summary>
internal sealed class HostDockerCacheMaintenance(
    IShellRunner shell,
    DockerStorageMaintenanceOptions options,
    string currentBuilderName,
    ILogger logger)
{
    /// <summary>The builder of Docker's default context, backed by the daemon's own BuildKit.</summary>
    internal const string DefaultBuilderName = "default";
    private const string AetheusBuilderVolumePrefix = "buildx_buildkit_aetheus-";
    private const string BuilderVolumePrefix = "buildx_buildkit_";
    private const string BuilderVolumeSuffix = "_state";
    // ENOENT / ERROR_FILE_NOT_FOUND: Process.Start found no docker executable.
    private const int FileNotFoundError = 2;
    private string? _reportedStaleVolumes;

    /// <summary>
    /// The two prune passes that bound a builder. A single <c>--filter until=</c> pass combined with
    /// <c>--max-used-space</c> never touches a record younger than the age filter, so a cache filled within the
    /// age window (every record under seven days on the production VPS, 2026-12-11) stayed above the cap forever.
    /// The age pass drops what is older than the window above the reserve; the size pass then removes the least
    /// recently used records, whatever their age, until the cache is under the cap and the disk keeps its floor.
    /// Records in use by a running build are never removed by BuildKit.
    /// </summary>
    internal static IReadOnlyList<IReadOnlyList<string>> BoundedPruneArguments(
        string builder, int ageHours, DockerStorageMaintenanceOptions options) =>
    [
        ["buildx", "prune", "--builder", builder, "--force", "--filter", $"until={ageHours}h",
         "--reserved-space", $"{options.ReservedSpaceGiB}GB"],
        ["buildx", "prune", "--builder", builder, "--force", "--all",
         "--reserved-space", $"{options.ReservedSpaceGiB}GB", "--max-used-space", $"{options.MaxCacheGiB}GB",
         "--min-free-space", $"{options.MinFreeSpaceGiB}GB"]
    ];

    /// <summary>
    /// The <c>buildx_buildkit_aetheus-*</c> volumes that do not belong to <paramref name="currentBuilder"/>. A
    /// docker-container builder keeps its state in <c>buildx_buildkit_&lt;builder&gt;&lt;node&gt;_state</c>, the
    /// node being the builder name followed by its index.
    /// </summary>
    internal static IReadOnlyList<string> FindStaleBuilderVolumes(IEnumerable<string> volumeNames, string currentBuilder) =>
        [.. volumeNames
            .Select(name => name.Trim())
            .Where(name => name.StartsWith(AetheusBuilderVolumePrefix, StringComparison.Ordinal)
                && name.EndsWith(BuilderVolumeSuffix, StringComparison.Ordinal)
                && !IsVolumeOf(name, currentBuilder))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];

    private static bool IsVolumeOf(string volume, string builder)
    {
        var node = volume[BuilderVolumePrefix.Length..^BuilderVolumeSuffix.Length];
        return node.StartsWith(builder, StringComparison.Ordinal)
            && node.Length > builder.Length
            && node[builder.Length..].All(char.IsAsciiDigit);
    }

    internal async Task RunAsync(string reason, int ageHours, bool isDryRun, CancellationToken ct)
    {
        var before = await InventoryDefaultBuilderAsync(ct).ConfigureAwait(false);
        if (before is null)
            return;
        await ReportStaleBuildersAsync(ct).ConfigureAwait(false);
        logger.LogInformation(
            "Docker host storage decision: builder={Builder}, reason={Reason}, dryRun={DryRun}, cache={Cache}, " +
            "maxAge={AgeHours}h, maxCache={MaxCache}GB, danglingImages=remove",
            DefaultBuilderName, reason, isDryRun, StorageSizeFormatting.FormatBytes(before.Value), ageHours, options.MaxCacheGiB);
        if (isDryRun)
            return;

        var images = await shell.RunExecAsync("docker", ["image", "prune", "--force"], ct, TimeSpan.FromMinutes(10))
            .ConfigureAwait(false);
        if (images.ExitCode != 0)
            logger.LogWarning("Dangling image removal failed: {Error}", images.StdErr.Trim());

        foreach (var arguments in BoundedPruneArguments(DefaultBuilderName, ageHours, options))
        {
            var prune = await shell.RunExecAsync("docker", arguments, ct, TimeSpan.FromMinutes(10)).ConfigureAwait(false);
            if (prune.ExitCode == 0)
                continue;
            logger.LogWarning("Default builder cache prune failed: {Error}", prune.StdErr.Trim());
            return;
        }

        var after = await InventoryDefaultBuilderAsync(ct).ConfigureAwait(false) ?? before.Value;
        logger.LogInformation(
            "Docker host storage result: builder={Builder}, before={Before}, after={After}, reclaimed={Reclaimed}",
            DefaultBuilderName, StorageSizeFormatting.FormatBytes(before.Value), StorageSizeFormatting.FormatBytes(after),
            StorageSizeFormatting.FormatBytes(Math.Max(0, before.Value - after)));
    }

    /// <summary>The default builder's total cache, or null when there is no usable Docker engine to maintain.</summary>
    private async Task<long?> InventoryDefaultBuilderAsync(CancellationToken ct)
    {
        ShellExecResult result;
        try
        {
            result = await shell.RunExecAsync(
                "docker", ["buildx", "du", "--builder", DefaultBuilderName], ct, TimeSpan.FromMinutes(2)).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == FileNotFoundError)
        {
            // Docker is not installed: the dedicated builder inventory already said it once.
            return null;
        }

        if (result.ExitCode == 0)
            return StorageSizeFormatting.ParseBuildxDu(result.StdOut).Total;
        if (StorageSizeFormatting.IsBuilderNotFound(result.StdErr))
        {
            logger.LogDebug("No default Buildx builder on this Docker context: no host build cache to maintain");
            return null;
        }
        logger.LogWarning(
            "Could not inventory the default Buildx builder; host cache maintenance skipped: {Error}", result.StdErr.Trim());
        return null;
    }

    private async Task ReportStaleBuildersAsync(CancellationToken ct)
    {
        var volumes = await shell.RunExecAsync(
            "docker", ["volume", "ls", "--quiet", "--filter", $"name={AetheusBuilderVolumePrefix}"], ct, TimeSpan.FromSeconds(30))
            .ConfigureAwait(false);
        if (volumes.ExitCode != 0)
        {
            logger.LogWarning("Could not list the Buildx builder volumes of this host: {Error}", volumes.StdErr.Trim());
            return;
        }

        var stale = FindStaleBuilderVolumes(volumes.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries), currentBuilderName);
        var key = string.Join(',', stale);
        if (stale.Count == 0 || string.Equals(key, _reportedStaleVolumes, StringComparison.Ordinal))
            return;
        _reportedStaleVolumes = key;
        logger.LogWarning(
            "Buildx builder volumes not owned by this agent's builder {Builder} are left untouched: {Volumes}. " +
            "Remove them by hand (docker buildx rm <builder>, or docker volume rm once no builder uses them) after checking",
            currentBuilderName, key);
    }
}
