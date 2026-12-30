// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Aetheus.Agent.Core.Collectors;

/// <param name="runtimeHealth">The agent's record of its pipeline tasks, the only evidence that attributes a
/// Testcontainers reaper to a run (R-33); null recognises none.</param>
/// <param name="timeProvider">The agent's clock, which bounds the age of a reported Ryuk identity; the system clock when none.</param>
public sealed class DockerCollector(
    ILogger<DockerCollector> logger, IShellRunner shell,
    AgentRuntimeHealth? runtimeHealth = null, TimeProvider? timeProvider = null)
    : BaseShellCollector<DockerCollector>(logger, shell), IDockerCollector
{
    // ENOENT / ERROR_FILE_NOT_FOUND: Process.Start found no docker executable.
    private const int FileNotFoundError = 2;
    private int _absenceLogged;

    public async Task<DockerDataDto> CollectAllAsync(CancellationToken ct = default)
    {
        // Read first and alone: a server without Docker (INST-27b) is a normal state, said once, not five failures a reading.
        var containers = await CollectContainersAsync(ct).ConfigureAwait(false);
        if (containers is null)
        {
            if (Interlocked.Exchange(ref _absenceLogged, 1) == 0)
                Logger.LogInformation("Docker is not installed on this server: no container, image, network or volume to read");
            return new DockerDataDto();
        }
        if (Interlocked.Exchange(ref _absenceLogged, 0) == 1)
            Logger.LogInformation("Docker is installed on this server now: its containers, images, networks and volumes are read");

        var imagesTask = CollectImagesAsync(ct);
        var composeTask = CollectComposeStacksAsync(ct);
        var networksTask = CollectNetworksAsync(ct);
        var volumesTask = CollectVolumesAsync(ct);

        await Task.WhenAll(imagesTask, composeTask, networksTask, volumesTask).ConfigureAwait(false);

        if (containers.Count > 0)
        {
            await EnrichWithStatsAsync(containers, ct).ConfigureAwait(false);
            containers = await InspectSecurityAsync(containers, ct).ConfigureAwait(false);
        }

        return new DockerDataDto
        {
            Containers = containers,
            Images = await imagesTask.ConfigureAwait(false),
            ComposeStacks = await composeTask.ConfigureAwait(false),
            Networks = await networksTask.ConfigureAwait(false),
            Volumes = await volumesTask.ConfigureAwait(false)
        };
    }

    /// <summary>The containers of the host, or null when it has no docker command.</summary>
    private async Task<List<DockerContainerDto>?> CollectContainersAsync(CancellationToken ct)
    {
        var result = new List<DockerContainerDto>();
        try
        {
            var res = await Shell.RunExecAsync("docker",
                ["ps", "-a", "--format", "{{.ID}}\\t{{.Names}}\\t{{.Image}}\\t{{.State}}\\t{{.Status}}\\t{{.Ports}}\\t{{.CreatedAt}}\\t{{.Label \"com.docker.compose.project\"}}"],
                ct).ConfigureAwait(false);
            var output = res.StdOut;

            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('\t');
                if (parts.Length < 7) continue;

                var project = parts.Length >= 8 ? parts[7].Trim() : string.Empty;

                result.Add(new DockerContainerDto
                {
                    ContainerId = parts[0],
                    Name = parts[1],
                    Image = parts[2],
                    State = parts[3],
                    Status = parts[4],
                    Ports = parts[5],
                    Created = ParseDockerDate(parts[6]),
                    Project = string.IsNullOrWhiteSpace(project) ? InferProjectFromName(parts[1]) : project
                });
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == FileNotFoundError)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to collect Docker containers");
        }
        return result;
    }

    internal static string InferProjectFromName(string containerName)
    {
        if (string.IsNullOrWhiteSpace(containerName)) return string.Empty;
        var idx = containerName.IndexOfAny(['_', '-']);
        return idx > 0 ? containerName[..idx] : string.Empty;
    }

    private async Task EnrichWithStatsAsync(List<DockerContainerDto> containers, CancellationToken ct)
    {
        try
        {
            var res = await Shell.RunExecAsync("docker",
                ["stats", "--no-stream", "--format", "{{.ID}}\\t{{.CPUPerc}}\\t{{.MemUsage}}"],
                ct).ConfigureAwait(false);
            var output = res.StdOut;

            var statsMap = new Dictionary<string, (double Cpu, double MemUsage, double MemLimit)>();
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('\t');
                if (parts.Length < 3) continue;

                var id = parts[0];
                var cpu = ParsePercent(parts[1]);
                var (used, limit) = ParseMemUsage(parts[2]);
                statsMap[id] = (cpu, used, limit);
            }

            for (var i = 0; i < containers.Count; i++)
            {
                var c = containers[i];
                if (statsMap.TryGetValue(c.ContainerId, out var stats))
                {
                    containers[i] = c with
                    {
                        CpuPercent = stats.Cpu,
                        MemoryUsageMb = stats.MemUsage,
                        MemoryLimitMb = stats.MemLimit
                    };
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to collect Docker stats");
        }
    }

    /// <summary>One read-only <c>docker inspect</c> for the listed containers. Docker answers non-zero
    /// when one of them vanished since <c>ps</c> but still prints the others, so the output is read
    /// whatever the exit code; a container missing from it stays uninspected (unknown).</summary>
    private async Task<List<DockerContainerDto>> InspectSecurityAsync(
        List<DockerContainerDto> containers, CancellationToken ct)
    {
        try
        {
            var res = await Shell.RunExecAsync("docker",
                DockerContainerSecurityInspector.BuildArguments(containers.Select(c => c.ContainerId)),
                ct).ConfigureAwait(false);
            return DockerContainerSecurityInspector.Apply(
                containers, res.StdOut,
                runtimeHealth is null ? null : runtimeHealth.CreatedDuringLivePipelineTask,
                (timeProvider ?? TimeProvider.System).GetUtcNow());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Failed to inspect Docker container security settings");
            return containers;
        }
    }

    private async Task<List<DockerImageDto>> CollectImagesAsync(CancellationToken ct)
    {
        var result = new List<DockerImageDto>();
        try
        {
            var res = await Shell.RunExecAsync("docker",
                ["images", "--format", "{{.ID}}\\t{{.Repository}}\\t{{.Tag}}\\t{{.Size}}\\t{{.CreatedAt}}"],
                ct).ConfigureAwait(false);
            var output = res.StdOut;

            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('\t');
                if (parts.Length < 5) continue;

                result.Add(new DockerImageDto
                {
                    ImageId = parts[0],
                    Repository = parts[1],
                    Tag = parts[2],
                    Size = parts[3],
                    Created = ParseDockerDate(parts[4])
                });
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to collect Docker images");
        }
        return result;
    }

    private async Task<List<DockerComposeStackDto>> CollectComposeStacksAsync(CancellationToken ct)
    {
        var result = new List<DockerComposeStackDto>();
        try
        {
            var res = await Shell.RunExecAsync("docker",
                ["compose", "ls", "-a", "--format", "json"],
                ct).ConfigureAwait(false);
            var output = res.StdOut.Trim();
            if (output.Length == 0) return result;

            var stacks = JsonSerializer.Deserialize(output, DockerComposeLsJsonContext.Default.ListDockerComposeLsEntry) ?? [];
            foreach (var stack in stacks)
            {
                if (string.IsNullOrWhiteSpace(stack.Name)) continue;
                var status = stack.Status ?? string.Empty;
                var (running, total) = CountComposeContainers(status);
                result.Add(new DockerComposeStackDto
                {
                    Name = stack.Name,
                    Status = status,
                    ConfigFile = FitComposeConfigFiles(stack.ConfigFiles ?? string.Empty),
                    RunningCount = running,
                    TotalCount = total
                });
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to collect Docker Compose stacks");
        }
        return result;
    }

    /// <summary>
    /// Fits the comma-separated compose file list of `docker compose ls` to
    /// <see cref="DockerComposeStackDto.MaxConfigFileLength"/> (incident 2026-12-11: a stack started with several long
    /// workspace paths gave 600+ characters and the backend refused every heartbeat). A list that fits is returned
    /// unchanged. Otherwise the leading files are kept whole, in their order, while they fit together with the suffix
    /// ",… (+N more)" naming how many files were left out; when not even the first file fits, its first
    /// <c>limit - 1</c> characters are kept followed by "…". Deterministic: the same list always gives the same value.
    /// </summary>
    internal static string FitComposeConfigFiles(string configFiles)
    {
        const int max = DockerComposeStackDto.MaxConfigFileLength;
        if (configFiles.Length <= max) return configFiles;

        var files = configFiles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var kept = string.Empty;
        var keptCount = 0;
        for (var i = 0; i < files.Length; i++)
        {
            var candidate = keptCount == 0 ? files[i] : $"{kept},{files[i]}";
            var omitted = files.Length - i - 1;
            var length = candidate.Length + (omitted > 0 ? OmittedSuffix(omitted).Length : 0);
            if (length > max) break;
            kept = candidate;
            keptCount++;
        }

        if (keptCount == 0) return string.Concat(configFiles.AsSpan(0, max - 1), "…");
        return keptCount == files.Length ? kept : kept + OmittedSuffix(files.Length - keptCount);
    }

    private static string OmittedSuffix(int omitted) => $",… (+{omitted} more)";

    /// <summary>
    /// F-ENG-06: `docker compose ls -a` gives a status such as "restarting(1), running(1)" or "exited(2)",
    /// one "state(n)" per container state. RunningCount is the "running(n)" count (0 when absent) and
    /// TotalCount the sum of every state count, which is the number of containers of the stack.
    /// </summary>
    private static (int Running, int Total) CountComposeContainers(string status)
    {
        var running = 0;
        var total = 0;
        foreach (var part in status.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var open = part.IndexOf('(', StringComparison.Ordinal);
            var close = part.IndexOf(')', StringComparison.Ordinal);
            if (open <= 0 || close <= open
                || !int.TryParse(part.AsSpan(open + 1, close - open - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                continue;
            total += n;
            if (part.AsSpan(0, open).Equals("running", StringComparison.OrdinalIgnoreCase)) running += n;
        }
        return (running, total);
    }

    private async Task<List<DockerNetworkDto>> CollectNetworksAsync(CancellationToken ct)
    {
        var result = new List<DockerNetworkDto>();
        try
        {
            var res = await Shell.RunExecAsync("docker",
                ["network", "ls", "--format", "{{.ID}}\\t{{.Name}}\\t{{.Driver}}\\t{{.Scope}}\\t{{.Label \"com.docker.compose.project\"}}"],
                ct).ConfigureAwait(false);
            var output = res.StdOut;

            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('\t');
                if (parts.Length < 4) continue;

                result.Add(new DockerNetworkDto
                {
                    NetworkId = parts[0],
                    Name = parts[1],
                    Driver = parts[2],
                    Scope = parts[3],
                    Project = parts.Length > 4 ? parts[4].Trim() : string.Empty
                });
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to collect Docker networks");
        }
        return result;
    }

    private async Task<List<DockerVolumeDto>> CollectVolumesAsync(CancellationToken ct)
    {
        var result = new List<DockerVolumeDto>();
        try
        {
            var res = await Shell.RunExecAsync("docker",
                ["volume", "ls", "--format", "{{.Name}}\\t{{.Driver}}\\t{{.Mountpoint}}\\t{{.Label \"com.docker.compose.project\"}}"],
                ct).ConfigureAwait(false);
            var output = res.StdOut;

            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('\t');
                if (parts.Length < 3) continue;

                result.Add(new DockerVolumeDto
                {
                    Name = parts[0],
                    Driver = parts[1],
                    Mountpoint = parts[2],
                    Project = parts.Length > 3 ? parts[3].Trim() : string.Empty
                });
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to collect Docker volumes");
        }
        return result;
    }

    internal static double ParsePercent(string raw)
    {
        var cleaned = raw.Trim().TrimEnd('%');
        return double.TryParse(cleaned, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    internal static (double UsedMb, double LimitMb) ParseMemUsage(string raw)
    {
        var parts = raw.Split('/');
        if (parts.Length < 2) return (0, 0);
        return (ParseSizeToMb(parts[0].Trim()), ParseSizeToMb(parts[1].Trim()));
    }

    internal static double ParseSizeToMb(string raw)
    {
        var upper = raw.ToUpperInvariant().Trim();
        var (suffix, multiplier) = upper switch
        {
            _ when upper.EndsWith("TIB", StringComparison.Ordinal) => ("TIB", 1024.0 * 1024),
            _ when upper.EndsWith("TB", StringComparison.Ordinal) => ("TB", 1_000_000.0),
            _ when upper.EndsWith("GIB", StringComparison.Ordinal) => ("GIB", 1024.0),
            _ when upper.EndsWith("GB", StringComparison.Ordinal) => ("GB", 1000.0),
            _ when upper.EndsWith("MIB", StringComparison.Ordinal) => ("MIB", 1.0),
            _ when upper.EndsWith("MB", StringComparison.Ordinal) => ("MB", 1.0),
            _ when upper.EndsWith("KIB", StringComparison.Ordinal) => ("KIB", 1.0 / 1024),
            _ when upper.EndsWith("KB", StringComparison.Ordinal) => ("KB", 1.0 / 1000),
            _ when upper.EndsWith('B') => ("B", 1.0 / 1_000_000),
            _ => (string.Empty, 1.0)
        };

        if (suffix.Length > 0)
            upper = upper[..^suffix.Length];

        return double.TryParse(upper.Trim(), CultureInfo.InvariantCulture, out var v) ? v * multiplier : 0;
    }

    internal static DateTime ParseDockerDate(string raw)
    {
        var trimmed = raw.Trim();
        var spaceCount = 0;
        var end = trimmed.Length;
        for (var i = trimmed.Length - 1; i >= 0; i--)
        {
            if (trimmed[i] == ' ') spaceCount++;
            if (spaceCount == 2) { end = i; break; }
        }
        var datePart = trimmed[..end];

        if (DateTime.TryParse(datePart, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
            return dt.ToUniversalTime();

        // audit: parse failure sentinel - surfacing a clear MinValue rather than a fake "now".
        return DateTime.MinValue;
    }
}
