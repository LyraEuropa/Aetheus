// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;

namespace Aetheus.Agent.Core.Collectors;

/// <summary>
/// The host-escape settings read beside the first ones: host root, <c>/proc</c> or <c>/sys</c> mounts, devices, graphics
/// cards, unmasked system paths, seccomp, AppArmor and SELinux turned off. A privileged container already has every device, a writable
/// <c>/sys</c>, no masked path and none of the three protections: those are not repeated for it, only what privileged does not give
/// (the host's root and its <c>/proc</c>) is. A custom seccomp or AppArmor profile, or
/// another SELinux type, is not judged.
/// </summary>
internal static class DockerContainerHostExposure
{
    /// <summary>The fields this class reads, for <see cref="DockerContainerSecurityInspector.InspectFormat"/>.</summary>
    internal const string InspectFields =
        "\"devices\":{{json .HostConfig.Devices}},\"deviceRules\":{{json .HostConfig.DeviceCgroupRules}},"
        + "\"deviceRequests\":{{json .HostConfig.DeviceRequests}},\"ipcMode\":{{json .HostConfig.IpcMode}},"
        + "\"securityOpt\":{{json .HostConfig.SecurityOpt}},"
        + "\"maskedPaths\":{{json .HostConfig.MaskedPaths}},\"readonlyPaths\":{{json .HostConfig.ReadonlyPaths}},";

    internal static DockerContainerRisks Read(JsonElement root, bool privileged)
    {
        var risks = Mounts(root, privileged);
        if (privileged) return risks;
        risks |= Devices(root);
        if (OpensSystemPaths(root)) risks |= DockerContainerRisks.UnmaskedSystemPaths;
        if (TurnsOff(root, "seccomp")) risks |= DockerContainerRisks.SeccompUnconfined;
        if (TurnsOff(root, "apparmor")) risks |= DockerContainerRisks.AppArmorUnconfined;
        if (TurnsSelinuxOff(root)) risks |= DockerContainerRisks.SelinuxDisabled;
        return risks;
    }

    private static DockerContainerRisks Devices(JsonElement root)
    {
        var risks = HasItems(root, "devices") || HasItems(root, "deviceRules")
            ? DockerContainerRisks.HostDevice
            : DockerContainerRisks.None;
        foreach (var request in Items(root, "deviceRequests"))
            risks |= IsGraphicsCard(request) ? DockerContainerRisks.HostGpu : DockerContainerRisks.HostDevice;
        return risks;
    }

    /// <summary><c>--gpus</c>: the default driver or NVIDIA's, asked for a graphics card whatever the alternative Docker
    /// picks. Any other request, a CDI name first (<c>--device vendor.com/class=name</c>), opens what a file of the host
    /// says, which Docker does not repeat: it counts as a device.</summary>
    private static bool IsGraphicsCard(JsonElement request) =>
        request.ValueKind == JsonValueKind.Object
        && DockerInspectJson.String(request, "Driver") is "" or "nvidia"
        && HasItems(request, "Capabilities")
        && Items(request, "Capabilities").All(set =>
            set.ValueKind == JsonValueKind.Array && set.EnumerateArray().Any(capability => Is(capability, "gpu")));

    private static DockerContainerRisks Mounts(JsonElement root, bool privileged)
    {
        var risks = DockerContainerRisks.None;
        foreach (var mount in Items(root, "mounts"))
        {
            if (mount.ValueKind != JsonValueKind.Object
                || !string.Equals(DockerInspectJson.String(mount, "Type"), "bind", StringComparison.Ordinal))
                continue;
            var source = DockerHostPath.Normalize(DockerInspectJson.String(mount, "Source"));
            if (DockerHostPath.IsWholeDisk(source))
                risks |= DockerContainerRisks.HostRootMount;
            else if (DockerHostPath.IsUnder(source, "/proc") || (DockerHostPath.IsUnder(source, "/sys") && !privileged))
                risks |= IsReadOnly(mount) ? DockerContainerRisks.HostSystemMountReadOnly : DockerContainerRisks.HostSystemMount;
        }
        return risks;
    }

    /// <summary>Writable unless Docker says otherwise.</summary>
    private static bool IsReadOnly(JsonElement mount) =>
        mount.TryGetProperty("RW", out var writable) && writable.ValueKind == JsonValueKind.False;

    /// <summary>Docker fills both lists by default and <c>systempaths=unconfined</c> empties them; the API also takes a
    /// shortened list. A list that is absent (an older Docker) says nothing.</summary>
    private static bool OpensSystemPaths(JsonElement root) =>
        Lacks(root, "readonlyPaths", "/proc/sys")
        || Lacks(root, "readonlyPaths", "/proc/sysrq-trigger")
        || Lacks(root, "maskedPaths", "/proc/kcore");

    private static bool Lacks(JsonElement root, string property, string path) =>
        root.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array
        && !list.EnumerateArray().Any(item => Is(item, path));

    /// <summary><c>name=unconfined</c>, or <c>name:unconfined</c> as older clients write it.</summary>
    private static bool TurnsOff(JsonElement root, string filter) =>
        Items(root, "securityOpt").Any(option => Is(option, filter + "=unconfined") || Is(option, filter + ":unconfined"));

    /// <summary><c>label=disable</c>, unless the container has the host's PID or IPC namespace: Docker then writes the option
    /// itself, and nothing tells it from the same one typed by hand.</summary>
    private static bool TurnsSelinuxOff(JsonElement root) =>
        !IsHostNamespace(root, "pidMode") && !IsHostNamespace(root, "ipcMode")
        && Items(root, "securityOpt").Any(option => Is(option, "label=disable") || Is(option, "label:disable"));

    private static bool IsHostNamespace(JsonElement root, string property) =>
        string.Equals(DockerInspectJson.String(root, property), "host", StringComparison.Ordinal);

    private static bool Is(JsonElement item, string text) =>
        item.ValueKind == JsonValueKind.String && string.Equals(item.GetString(), text, StringComparison.Ordinal);

    private static bool HasItems(JsonElement root, string property) => Items(root, property).Any();

    private static IEnumerable<JsonElement> Items(JsonElement root, string property) =>
        root.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];
}
