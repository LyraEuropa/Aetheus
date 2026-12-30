// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;

namespace Aetheus.Agent.Core.Collectors;

/// <summary>
/// Reads the host-escape settings of the listed containers (privileged, Docker socket mount, host PID or
/// network namespace, dangerous added capabilities, and those of <see cref="DockerContainerHostExposure"/>) with one <c>docker inspect</c> through the Docker
/// access the agent already has. The format projects only those fields: environment variables and other
/// configuration never reach the agent's memory. A container absent from the answer stays uninspected,
/// which the interface shows as unknown, never as clean.
/// </summary>
internal static class DockerContainerSecurityInspector
{
    internal const string RoleLabel = "io.aetheus.role";
    /// <summary>The name Buildx gives the container of a docker-container builder: <c>buildx_buildkit_{builder}N</c>.</summary>
    internal const string BuildKitNamePrefix = "buildx_buildkit_";
    internal const string BrowserSmokeRole = "browser-smoke";
    /// <summary>The label key a generic pipeline template names its own containers with. Generic templates carry no
    /// product name, hence not <see cref="RoleLabel"/>.</summary>
    internal const string PipelineRoleLabel = "pipeline.role";
    /// <summary>The <see cref="PipelineRoleLabel"/> value the generic QA template puts on its browser-test container
    /// (<c>deploy/pipeline-templates/generic/application-qa.yaml</c>).</summary>
    internal const string QaBrowserTestsRole = "qa-browser-tests";
    internal const string TestcontainersLabel = "org.testcontainers";
    internal const string RyukImageRepository = "testcontainers/ryuk";
    internal const string RyukNamePrefix = "testcontainers-ryuk-";
    /// <summary>The only process the testcontainers/ryuk image starts: its Dockerfile declares
    /// <c>CMD ["/bin/ryuk"]</c> and no entrypoint, and Testcontainers configures it through environment
    /// variables, never arguments.</summary>
    internal const string RyukProcessPath = "/bin/ryuk";

    /// <summary>One JSON object per container. Missing labels come back as <c>null</c>.</summary>
    internal const string InspectFormat =
        "{\"id\":{{json .Id}},\"name\":{{json .Name}},\"image\":{{json .Config.Image}},\"imageId\":{{json .Image}},"
        + "\"privileged\":{{json .HostConfig.Privileged}},\"pidMode\":{{json .HostConfig.PidMode}},"
        + "\"networkMode\":{{json .HostConfig.NetworkMode}},\"capAdd\":{{json .HostConfig.CapAdd}},"
        + "\"mounts\":{{json .Mounts}},"
        + DockerContainerHostExposure.InspectFields
        + "\"created\":{{json .Created}},\"path\":{{json .Path}},\"args\":{{json .Args}},"
        + "\"testcontainers\":{{json (index .Config.Labels \"" + TestcontainersLabel + "\")}},"
        + "\"role\":{{json (index .Config.Labels \"" + RoleLabel + "\")}},"
        + "\"pipelineRole\":{{json (index .Config.Labels \"" + PipelineRoleLabel + "\")}},"
        + "\"service\":{{json (index .Config.Labels \"com.docker.compose.service\")}},"
        + "\"memoryLimit\":{{json .HostConfig.Memory}},\"oomKilled\":{{json .State.OOMKilled}}}";

    /// <summary>As <see cref="DockerHostPath.Normalize"/> writes them: <c>/var/run</c> is <c>/run</c>.</summary>
    private static readonly HashSet<string> SocketSources = new(StringComparer.Ordinal) { "/run/docker.sock", "/run" };

    private static readonly HashSet<string> VpsSimulatorServices = new(StringComparer.Ordinal)
    {
        "vpssim", "vpssim-blank"
    };

    internal static IReadOnlyList<string> BuildArguments(IEnumerable<string> containerIds) =>
        ["inspect", "--type", "container", "--format", InspectFormat, .. containerIds];

    /// <summary>Applies the inspect answer to the containers it describes, matched by ID prefix
    /// (<c>docker ps</c> prints the 12-character short ID).</summary>
    /// <param name="createdDuringPipelineTask">The agent's own record of its pipeline tasks (R-33): true when a
    /// container created at that instant belongs to a run still live. Null recognises no Testcontainers
    /// reaper and no QA browser-test container.</param>
    /// <param name="now">The agent's current time, which bounds <see cref="DockerContainerDto.TestcontainersReaperIdentity"/>
    /// to <see cref="ReaperIdentityMaxAge"/>. Null reports no reaper identity at all.</param>
    internal static List<DockerContainerDto> Apply(
        IReadOnlyList<DockerContainerDto> containers, string inspectOutput,
        Func<DateTimeOffset, bool>? createdDuringPipelineTask = null, DateTimeOffset? now = null)
    {
        var findings = Parse(inspectOutput, createdDuringPipelineTask, now);
        return containers.Select(container =>
        {
            var match = findings.FirstOrDefault(f =>
                container.ContainerId.Length > 0
                && f.Id.StartsWith(container.ContainerId, StringComparison.OrdinalIgnoreCase));
            return match is null
                ? container
                : container with
                {
                    SecurityInspected = true,
                    Risks = match.Risks & DockerContainerSecurity.FirstContractRisks,
                    ExtendedRisks = match.Risks & ~DockerContainerSecurity.FirstContractRisks,
                    ImageId = match.ImageId,
                    CommandHash = match.CommandHash,
                    DangerousCapabilities = match.DangerousCapabilities,
                    AetheusRole = match.Role,
                    TestcontainersReaperIdentity = match.TestcontainersReaperIdentity,
                    ConfiguredMemoryLimitBytes = match.MemoryLimitBytes,
                    OomKilled = match.OomKilled
                };
        }).ToList();
    }

    internal sealed record Finding(
        string Id, DockerContainerRisks Risks, string DangerousCapabilities, AetheusContainerRole Role,
        long MemoryLimitBytes = 0, bool OomKilled = false, bool TestcontainersReaperIdentity = false,
        string ImageId = "", string CommandHash = "");

    internal static List<Finding> Parse(
        string inspectOutput, Func<DateTimeOffset, bool>? createdDuringPipelineTask = null, DateTimeOffset? now = null)
    {
        var result = new List<Finding>();
        foreach (var line in inspectOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith('{')) continue;
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                // One unreadable line leaves that container uninspected (unknown), not clean.
                continue;
            }
            using (document)
            {
                var finding = Read(document.RootElement, createdDuringPipelineTask, now);
                if (finding is not null) result.Add(finding);
            }
        }
        return result;
    }

    private static Finding? Read(
        JsonElement root, Func<DateTimeOffset, bool>? createdDuringPipelineTask, DateTimeOffset? now)
    {
        var id = DockerInspectJson.String(root, "id");
        if (id.Length == 0) return null;
        var risks = DockerContainerRisks.None;
        var privileged = root.TryGetProperty("privileged", out var flag) && flag.ValueKind == JsonValueKind.True;
        if (privileged)
            risks |= DockerContainerRisks.Privileged;
        if (string.Equals(DockerInspectJson.String(root, "pidMode"), "host", StringComparison.Ordinal))
            risks |= DockerContainerRisks.HostPid;
        if (string.Equals(DockerInspectJson.String(root, "networkMode"), "host", StringComparison.Ordinal))
            risks |= DockerContainerRisks.HostNetwork;
        if (MountsDockerSocket(root))
            risks |= DockerContainerRisks.DockerSocket;
        var capabilities = DangerousCapabilities(root);
        if (capabilities.Length > 0)
            risks |= DockerContainerRisks.DangerousCapabilities;
        risks |= DockerContainerHostExposure.Read(root, privileged);
        var name = DockerInspectJson.String(root, "name").TrimStart('/');
        var image = DockerInspectJson.String(root, "image");
        var role = ResolveRole(
            name, image, DockerInspectJson.String(root, "role"), DockerInspectJson.String(root, "service"));
        var reaperIdentity = IsTestcontainersReaperIdentity(
                name, image, DockerInspectJson.String(root, "testcontainers"), RunsOnlyTheRyukProcess(root))
            && CreatedRecently(DockerInspectJson.String(root, "created"), now);
        if (role == AetheusContainerRole.None
            && IsPipelineTestcontainersReaper(name, image, DockerInspectJson.String(root, "testcontainers"),
                DockerInspectJson.String(root, "created"),
                RunsOnlyTheRyukProcess(root), createdDuringPipelineTask))
            role = AetheusContainerRole.TestcontainersReaper;
        if (role == AetheusContainerRole.None
            && IsPipelineQaBrowserTests(DockerInspectJson.String(root, "pipelineRole"),
                DockerInspectJson.String(root, "created"), createdDuringPipelineTask))
            role = AetheusContainerRole.QaBrowserTests;
        return new Finding(id, risks, capabilities, role, MemoryLimitBytes(root), OomKilled(root), reaperIdentity,
            DockerInspectJson.String(root, "imageId"), DockerContainerCommandHash.Read(root));
    }

    /// <summary>The memory limit the container runs under, in bytes; 0 when it has none or Docker did not say.</summary>
    private static long MemoryLimitBytes(JsonElement root) =>
        root.TryGetProperty("memoryLimit", out var memory) && memory.ValueKind == JsonValueKind.Number
        && memory.TryGetInt64(out var bytes) && bytes > 0
            ? bytes
            : 0;

    /// <summary>Whether the kernel killed the container's process for want of memory, until it starts again.</summary>
    private static bool OomKilled(JsonElement root) =>
        root.TryGetProperty("oomKilled", out var oom) && oom.ValueKind == JsonValueKind.True;

    /// <summary>
    /// The browser-test container of the generic QA template: the label <c>pipeline.role=qa-browser-tests</c>
    /// and a creation the agent's own task record places inside a pipeline task still live (or just ended).
    /// The label alone is chosen by whoever starts the container; the task record is not, so the same label on
    /// a container started outside a run, or one that outlives its run, stays flagged. The role explains only
    /// the host network (<see cref="DockerContainerSecurity.ExpectedRisks"/>): any other flag is still reported.
    /// </summary>
    internal static bool IsPipelineQaBrowserTests(
        string pipelineRoleLabel, string created, Func<DateTimeOffset, bool>? createdDuringPipelineTask)
    {
        if (createdDuringPipelineTask is null) return false;
        if (!string.Equals(pipelineRoleLabel, QaBrowserTestsRole, StringComparison.Ordinal)) return false;
        return CreatedDuringPipelineTask(created, createdDuringPipelineTask);
    }

    /// <summary>
    /// R-33: Ryuk, started by a pipeline step's tests. Every condition is required: the image repository is
    /// exactly <c>testcontainers/ryuk</c> (any tag or digest, no other registry or prefix), the container
    /// carries <c>org.testcontainers=true</c>, its name is <c>testcontainers-ryuk-</c> followed by a session
    /// UUID, its process is the image's own <see cref="RyukProcessPath"/> with no arguments (an overridden
    /// entrypoint or command runs arbitrary code with Ryuk's privileges), and the agent's own task record
    /// places its creation inside a pipeline task still live (or just ended). The name, image and label alone
    /// are chosen by whoever starts the container; the task record is not, so a look-alike started outside a
    /// run, or one that outlives its run, stays flagged.
    /// </summary>
    internal static bool IsPipelineTestcontainersReaper(
        string name, string image, string testcontainersLabel, string created, bool runsOnlyTheRyukProcess,
        Func<DateTimeOffset, bool>? createdDuringPipelineTask)
    {
        if (createdDuringPipelineTask is null) return false;
        if (!IsTestcontainersReaperIdentity(name, image, testcontainersLabel, runsOnlyTheRyukProcess)) return false;
        return CreatedDuringPipelineTask(created, createdDuringPipelineTask);
    }

    /// <summary>
    /// The identity marks of Ryuk, without the time condition: the image repository is exactly
    /// <c>testcontainers/ryuk</c>, the container carries <c>org.testcontainers=true</c>, its name is
    /// <c>testcontainers-ryuk-</c> followed by a session UUID, and its process is <see cref="RyukProcessPath"/>
    /// with no arguments. Reported as <see cref="DockerContainerDto.TestcontainersReaperIdentity"/>; it gives no
    /// role here: the back explains it only on a server declared a development workstation (user decision
    /// 2026-12-11).
    /// </summary>
    internal static bool IsTestcontainersReaperIdentity(
        string name, string image, string testcontainersLabel, bool runsOnlyTheRyukProcess)
    {
        if (!runsOnlyTheRyukProcess) return false;
        if (!string.Equals(ImageRepository(image), RyukImageRepository, StringComparison.Ordinal)) return false;
        if (!string.Equals(testcontainersLabel, "true", StringComparison.Ordinal)) return false;
        return name.StartsWith(RyukNamePrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(name[RyukNamePrefix.Length..], "D", out _);
    }

    /// <summary>How long after its creation a container with Ryuk's identity marks is still reported as such. A real
    /// Ryuk lives as long as its test session (it exits about ten seconds after the session disconnects); the marks can
    /// be copied by anyone with the Docker socket, so a container that outlives any plausible test session falls back
    /// to the plain alert (security review of 2026-12-11).</summary>
    internal static readonly TimeSpan ReaperIdentityMaxAge = TimeSpan.FromHours(6);

    /// <summary>Docker's creation instant is at most <see cref="ReaperIdentityMaxAge"/> before <paramref name="now"/>, and
    /// at most <see cref="ClockSkewTolerance"/> after it (the Docker Desktop VM clock may run slightly ahead of the
    /// host's). An unknown time or an unreadable instant is not recent.</summary>
    private static bool CreatedRecently(string created, DateTimeOffset? now)
    {
        if (now is not { } current) return false;
        if (!DateTimeOffset.TryParse(created, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var createdAt)) return false;
        var age = current - createdAt;
        return age >= -ClockSkewTolerance && age <= ReaperIdentityMaxAge;
    }

    private static readonly TimeSpan ClockSkewTolerance = TimeSpan.FromMinutes(5);

    /// <summary>Docker's creation instant, judged by the agent's own task record; an unreadable instant is outside.</summary>
    private static bool CreatedDuringPipelineTask(string created, Func<DateTimeOffset, bool> createdDuringPipelineTask) =>
        DateTimeOffset.TryParse(created, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var createdAt)
        && createdDuringPipelineTask(createdAt);

    /// <summary>True only when Docker reports the container's process as exactly <see cref="RyukProcessPath"/>
    /// with an empty argument list; a missing or malformed path or argument list counts as another process.</summary>
    private static bool RunsOnlyTheRyukProcess(JsonElement root) =>
        string.Equals(DockerInspectJson.String(root, "path"), RyukProcessPath, StringComparison.Ordinal)
        && root.TryGetProperty("args", out var args)
        && args.ValueKind == JsonValueKind.Array
        && args.GetArrayLength() == 0;

    /// <summary>The repository of an image reference, without tag or digest; <c>docker.io/</c> is how Docker
    /// Hub may be written, any other registry is a different image.</summary>
    private static string ImageRepository(string image)
    {
        var reference = image.Trim();
        var digest = reference.IndexOf('@', StringComparison.Ordinal);
        if (digest >= 0) reference = reference[..digest];
        var tag = reference.LastIndexOf(':');
        if (tag > reference.LastIndexOf('/')) reference = reference[..tag];
        return reference.StartsWith("docker.io/", StringComparison.Ordinal) ? reference["docker.io/".Length..] : reference;
    }

    private static bool MountsDockerSocket(JsonElement root)
    {
        if (!root.TryGetProperty("mounts", out var mounts) || mounts.ValueKind != JsonValueKind.Array) return false;
        foreach (var mount in mounts.EnumerateArray())
        {
            if (mount.ValueKind != JsonValueKind.Object) continue;
            if (!string.Equals(DockerInspectJson.String(mount, "Type"), "bind", StringComparison.Ordinal)) continue;
            if (SocketSources.Contains(DockerHostPath.Normalize(DockerInspectJson.String(mount, "Source")))) return true;
        }
        return false;
    }

    private static string DangerousCapabilities(JsonElement root)
    {
        if (!root.TryGetProperty("capAdd", out var capAdd) || capAdd.ValueKind != JsonValueKind.Array) return string.Empty;
        var found = capAdd.EnumerateArray()
            .Where(cap => cap.ValueKind == JsonValueKind.String)
            .Select(cap => Normalize(cap.GetString()!))
            .Where(cap => DockerContainerSecurity.DangerousCapabilityNames.Contains(cap, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        return string.Join(",", found);
    }

    private static string Normalize(string capability)
    {
        var upper = capability.Trim().ToUpperInvariant();
        return upper.StartsWith("CAP_", StringComparison.Ordinal) ? upper[4..] : upper;
    }

    /// <summary>Names the containers Aetheus starts itself. Recognition never hides a flag: only the
    /// flags of <see cref="DockerContainerSecurity.ExpectedRisks"/> are considered explained.
    /// User decision 2026-12-07: every Buildx BuildKit container (<c>buildx_buildkit_{builder}N</c>) is Aetheus's,
    /// whatever builder it belongs to (an agent renamed or another agent of the same host leaves
    /// <c>buildx_buildkit_aetheus-agent0</c> beside the current builder's); the BuildKit image is still required, so a
    /// look-alike name on another image is not explained.</summary>
    internal static AetheusContainerRole ResolveRole(
        string name, string image, string roleLabel, string composeService)
    {
        if (name.StartsWith(BuildKitNamePrefix, StringComparison.Ordinal)
            && name.Length > BuildKitNamePrefix.Length
            && image.StartsWith("moby/buildkit", StringComparison.Ordinal))
            return AetheusContainerRole.BuildKitBuilder;
        if (string.Equals(roleLabel, BrowserSmokeRole, StringComparison.Ordinal))
            return AetheusContainerRole.BrowserSmoke;
        if (VpsSimulatorServices.Contains(composeService) && name.EndsWith("-vpssim", StringComparison.Ordinal))
            return AetheusContainerRole.VpsSimulator;
        return AetheusContainerRole.None;
    }
}
