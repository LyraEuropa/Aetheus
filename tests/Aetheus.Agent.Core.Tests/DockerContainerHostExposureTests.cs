// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using System.Text.Json.Serialization;
using Aetheus.Agent.Core.Collectors;

namespace Aetheus.Agent.Core.Tests;

/// <summary>AL27: the host-escape settings read beside the first ones (host root, /proc and /sys mounts, devices, system
/// paths, seccomp, AppArmor), what privileged already covers, and the image and command that identify a container.
/// Invented inspect lines: the default path lists are the ones Docker 29.10.1 printed on 2026-12-26.</summary>
public sealed class DockerContainerHostExposureTests
{
    private const string DefaultMasked =
        """["/proc/acpi","/proc/asound","/proc/interrupts","/proc/kcore","/proc/keys","/proc/latency_stats","/proc/sched_debug","/proc/scsi","/proc/timer_list","/proc/timer_stats","/sys/devices/virtual/powercap","/sys/firmware"]""";

    private const string DefaultReadonly =
        """["/proc/bus","/proc/fs","/proc/irq","/proc/sys","/proc/sysrq-trigger"]""";

    private static string Line(
        string privileged = "false", string mounts = "[]", string devices = "null", string deviceRules = "null",
        string securityOpt = "null", string masked = DefaultMasked, string readOnly = DefaultReadonly,
        string imageId = "sha256:aa", string path = "sh", string args = "[]",
        string deviceRequests = "null", string pidMode = "", string ipcMode = "private") =>
        "{\"id\":\"abcdefabcdef0123\",\"name\":\"/probe\",\"image\":\"alpine:3.22\",\"imageId\":\"" + imageId + "\","
        + "\"privileged\":" + privileged + ",\"pidMode\":\"" + pidMode + "\",\"ipcMode\":\"" + ipcMode + "\",\"networkMode\":\"bridge\",\"capAdd\":null,"
        + "\"mounts\":" + mounts + ",\"devices\":" + devices + ",\"deviceRules\":" + deviceRules + ",\"deviceRequests\":" + deviceRequests + ","
        + "\"securityOpt\":" + securityOpt + ",\"maskedPaths\":" + masked + ",\"readonlyPaths\":" + readOnly + ","
        + "\"path\":\"" + path + "\",\"args\":" + args + ",\"role\":null,\"service\":null}";

    private static string Mount(string source, bool writable = true, string type = "bind") =>
        "[{\"Type\":\"" + type + "\",\"Source\":" + JsonSerializer.Serialize(source) + ",\"Destination\":\"/x\",\"RW\":" + (writable ? "true" : "false") + "}]";

    private static DockerContainerRisks Risks(string line) =>
        Assert.Single(DockerContainerSecurityInspector.Parse(line)).Risks;

    [Fact]
    public void DefaultSettings_AreClean() => Assert.Equal(DockerContainerRisks.None, Risks(Line()));

    [Theory]
    [InlineData("/", true, DockerContainerRisks.HostRootMount)]
    [InlineData("/", false, DockerContainerRisks.HostRootMount)]
    [InlineData("C:/", true, DockerContainerRisks.HostRootMount)]
    [InlineData("/proc", true, DockerContainerRisks.HostSystemMount)]
    [InlineData("/proc/sys/kernel", true, DockerContainerRisks.HostSystemMount)]
    [InlineData("/sys", true, DockerContainerRisks.HostSystemMount)]
    [InlineData("/sys/fs/cgroup", true, DockerContainerRisks.HostSystemMount)]
    [InlineData("/proc", false, DockerContainerRisks.HostSystemMountReadOnly)]
    [InlineData("/sys/", false, DockerContainerRisks.HostSystemMountReadOnly)]
    // Neighbours that are not the host's root, /proc or /sys.
    [InlineData("/srv/data", true, DockerContainerRisks.None)]
    [InlineData("/process", true, DockerContainerRisks.None)]
    [InlineData("/system", true, DockerContainerRisks.None)]
    [InlineData("C:/data", true, DockerContainerRisks.None)]
    [InlineData("", true, DockerContainerRisks.None)]
    public void HostMounts_AreReported(string source, bool writable, DockerContainerRisks expected) =>
        Assert.Equal(expected, Risks(Line(mounts: Mount(source, writable))));

    /// <summary>Docker Desktop 29.10.1 keeps the source as it was typed (read back on 2026-12-26 from containers created,
    /// never started, with the main forms below). A Linux Docker cleans the path itself.</summary>
    [Theory]
    [InlineData("//")]
    [InlineData("/tmp/..")]
    [InlineData("/../..")]
    [InlineData("/c")]
    [InlineData("/c/")]
    [InlineData("/C/")]
    [InlineData("//c/")]
    [InlineData("/d")]
    [InlineData("/c/Users/..")]
    [InlineData("/run/desktop/mnt/host/c")]
    [InlineData("/run/desktop/mnt/host/c/")]
    [InlineData("/run/desktop/mnt/host/d")]
    [InlineData("/var/run/desktop/mnt/host/c")]
    [InlineData("/run/desktop/./mnt//host/c/Users/..")]
    [InlineData("/host_mnt/c")]
    [InlineData("/mnt/host/c")]
    [InlineData("C:\\")]
    [InlineData("C:\\\\")]
    [InlineData("c:/")]
    [InlineData("D:/")]
    [InlineData("C:/./")]
    [InlineData("C:/Users/..")]
    [InlineData("C:\\Users\\..\\")]
    // The folders that hold every drive.
    [InlineData("/run/desktop/mnt/host")]
    [InlineData("/run/desktop/mnt")]
    [InlineData("/run/desktop")]
    [InlineData("/host_mnt")]
    [InlineData("/mnt/host")]
    public void AWholeDisk_IsReported_HoweverItIsWritten(string source)
    {
        Assert.Equal(DockerContainerRisks.HostRootMount, Risks(Line(mounts: Mount(source))));
        Assert.Equal(DockerContainerRisks.HostRootMount, Risks(Line(mounts: Mount(source, writable: false))));
    }

    [Theory]
    [InlineData("/c/Users/x")]
    [InlineData("/c/Users")]
    [InlineData("/C/Users")]
    [InlineData("//c/Users/")]
    [InlineData("/c/Users/../data")]
    [InlineData("/run/desktop/mnt/host/c/Users")]
    [InlineData("/run/desktop/mnt/host/wsl")]
    [InlineData("/run/desktop-files")]
    [InlineData("/host_mnt/c/Users")]
    [InlineData("/mnt/host/c/Users")]
    [InlineData("C:\\Users\\x")]
    [InlineData("C:/Users/./x")]
    [InlineData("/data")]
    [InlineData("/mnt/data")]
    [InlineData("/srv/..data")]
    [InlineData("/srv/proc")]
    [InlineData("/proc/../srv")]
    [InlineData("/proc/../process")]
    [InlineData("/var/run/app")]
    [InlineData("/var/running")]
    [InlineData("/var/run/..")]
    [InlineData("/srv/run/docker.sock")]
    public void AFolder_IsNotTheWholeDisk_NorTheSystem_NorTheSocket(string source) =>
        Assert.Equal(DockerContainerRisks.None, Risks(Line(mounts: Mount(source))));

    [Theory]
    [InlineData("/./proc/../proc//sys")]
    [InlineData("//proc")]
    [InlineData("/srv/../sys/./fs/cgroup/")]
    [InlineData("/proc/")]
    public void TheSystemFolders_AreReported_HoweverTheyAreWritten(string source)
    {
        Assert.Equal(DockerContainerRisks.HostSystemMount, Risks(Line(mounts: Mount(source))));
        Assert.Equal(DockerContainerRisks.HostSystemMountReadOnly, Risks(Line(mounts: Mount(source, writable: false))));
    }

    [Theory]
    [InlineData("/var/run/docker.sock")]
    [InlineData("/run/docker.sock")]
    [InlineData("//var/run/docker.sock")]
    [InlineData("/var/run/../run/docker.sock")]
    [InlineData("/var/run/./docker.sock")]
    [InlineData("/run//docker.sock/")]
    [InlineData("/var//run")]
    [InlineData("/run/user/..")]
    public void TheDockerSocket_IsReported_HoweverItIsWritten(string source) =>
        Assert.Equal(DockerContainerRisks.DockerSocket, Risks(Line(mounts: Mount(source))));

    [Fact]
    public void AVolume_IsNotAHostMount() =>
        Assert.Equal(DockerContainerRisks.None, Risks(Line(mounts: Mount("/proc", type: "volume"))));

    [Fact]
    public void ADevice_OrADeviceRule_IsReported_AnEmptyListIsNot()
    {
        Assert.Equal(DockerContainerRisks.HostDevice, Risks(Line(
            devices: """[{"PathOnHost":"/dev/sda","PathInContainer":"/dev/sda","CgroupPermissions":"rwm"}]""")));
        Assert.Equal(DockerContainerRisks.HostDevice, Risks(Line(deviceRules: """["b *:* rwm"]""")));
        Assert.Equal(DockerContainerRisks.None, Risks(Line(devices: "[]", deviceRules: "[]")));
    }

    /// <summary>The requests are the ones Docker 29.10.1 wrote for <c>--gpus all</c>, <c>--gpus device=0</c> and
    /// <c>--device vendor.com/disk=sda</c>. A CDI name can open any device or folder and Docker does not say which.</summary>
    [Theory]
    [InlineData("""[{"Driver":"","Count":-1,"DeviceIDs":null,"Capabilities":[["gpu"]],"Options":{}}]""", DockerContainerRisks.HostGpu)]
    [InlineData("""[{"Driver":"","Count":0,"DeviceIDs":["0"],"Capabilities":[["gpu"]],"Options":{}}]""", DockerContainerRisks.HostGpu)]
    [InlineData("""[{"Driver":"nvidia","Count":1,"Capabilities":[["gpu","compute"]]}]""", DockerContainerRisks.HostGpu)]
    [InlineData("""[{"Driver":"cdi","Count":0,"DeviceIDs":["vendor.com/disk=sda"],"Capabilities":null,"Options":null}]""", DockerContainerRisks.HostDevice)]
    [InlineData("""[{"Driver":"cdi","DeviceIDs":["vendor.com/disk=sda"],"Capabilities":[["gpu"]]}]""", DockerContainerRisks.HostDevice)]
    [InlineData("""[{"Driver":"","Capabilities":[["gpu"],["disk"]]}]""", DockerContainerRisks.HostDevice)]
    [InlineData("""[{"Driver":"other","Capabilities":[["gpu"]]}]""", DockerContainerRisks.HostDevice)]
    [InlineData("""[{"Driver":"","Capabilities":[["gpu"]]},{"Driver":"cdi","DeviceIDs":["a.b/c=d"]}]""", DockerContainerRisks.HostGpu | DockerContainerRisks.HostDevice)]
    [InlineData("[]", DockerContainerRisks.None)]
    [InlineData("null", DockerContainerRisks.None)]
    public void ADeviceRequest_IsAGraphicsCard_OrAnyOtherDevice(string requests, DockerContainerRisks expected)
    {
        Assert.Equal(expected, Risks(Line(deviceRequests: requests)));
        Assert.Equal(DockerContainerRisks.Privileged, Risks(Line("true", deviceRequests: requests)));
    }

    /// <summary>Docker 29.10.1 writes <c>label=disable</c> itself for a privileged container and for the host PID or IPC
    /// namespace: the browser tests of the QA template run with <c>--ipc host</c>.</summary>
    [Theory]
    [InlineData("label=disable", "", "private", DockerContainerRisks.SelinuxDisabled)]
    [InlineData("label:disable", "", "private", DockerContainerRisks.SelinuxDisabled)]
    [InlineData("label=disable", "", "host", DockerContainerRisks.None)]
    [InlineData("label=disable", "host", "private", DockerContainerRisks.HostPid)]
    [InlineData("label=level:s0:c100,c200", "", "private", DockerContainerRisks.None)]
    public void SelinuxTurnedOff_IsReported_UnlessDockerWroteItItself(
        string option, string pidMode, string ipcMode, DockerContainerRisks expected)
    {
        var securityOpt = "[\"" + option + "\"]";
        Assert.Equal(expected, Risks(Line(securityOpt: securityOpt, pidMode: pidMode, ipcMode: ipcMode)));
        Assert.Equal(DockerContainerRisks.Privileged | (expected & DockerContainerRisks.HostPid),
            Risks(Line("true", securityOpt: securityOpt, pidMode: pidMode, ipcMode: ipcMode)));
    }

    [Fact]
    public void UnmaskedSystemPaths_AreReported_AShortenedListToo_AnAbsentOneIsNot()
    {
        Assert.Equal(DockerContainerRisks.UnmaskedSystemPaths, Risks(Line(masked: "[]", readOnly: "[]")));
        Assert.Equal(DockerContainerRisks.UnmaskedSystemPaths, Risks(Line(readOnly: """["/proc/bus","/proc/sysrq-trigger"]""")));
        Assert.Equal(DockerContainerRisks.UnmaskedSystemPaths, Risks(Line(masked: """["/proc/keys"]""")));
        Assert.Equal(DockerContainerRisks.None, Risks(Line(masked: "null", readOnly: "null")));
    }

    [Theory]
    [InlineData("""["seccomp=unconfined"]""", DockerContainerRisks.SeccompUnconfined)]
    [InlineData("""["seccomp:unconfined"]""", DockerContainerRisks.SeccompUnconfined)]
    [InlineData("""["apparmor=unconfined"]""", DockerContainerRisks.AppArmorUnconfined)]
    [InlineData("""["apparmor=unconfined","seccomp=unconfined"]""", DockerContainerRisks.SeccompUnconfined | DockerContainerRisks.AppArmorUnconfined)]
    [InlineData("""["no-new-privileges:true","apparmor=docker-default"]""", DockerContainerRisks.None)]
    public void FiltersTurnedOff_AreReported(string securityOpt, DockerContainerRisks expected) =>
        Assert.Equal(expected, Risks(Line(securityOpt: securityOpt)));

    [Fact]
    public void APrivilegedContainer_DoesNotRepeatWhatPrivilegedGives_ButTheHostRootAndProcAreStillReported()
    {
        // As the local VPS simulator: privileged, with the host's cgroups writable.
        Assert.Equal(DockerContainerRisks.Privileged, Risks(Line("true", Mount("/sys/fs/cgroup"),
            """[{"PathOnHost":"/dev/fuse"}]""", """["b *:* rwm"]""", """["seccomp=unconfined","apparmor=unconfined"]""", "[]", "[]")));
        Assert.Equal(DockerContainerRisks.Privileged | DockerContainerRisks.HostRootMount, Risks(Line("true", Mount("/"))));
        Assert.Equal(DockerContainerRisks.Privileged | DockerContainerRisks.HostSystemMount, Risks(Line("true", Mount("/proc"))));
    }

    [Fact]
    public void TheFormat_AsksDockerForEveryFieldRead()
    {
        foreach (var field in new[]
        {
            ".Image", ".HostConfig.Devices", ".HostConfig.DeviceCgroupRules", ".HostConfig.SecurityOpt",
            ".HostConfig.MaskedPaths", ".HostConfig.ReadonlyPaths", ".HostConfig.DeviceRequests", ".HostConfig.IpcMode"
        })
            Assert.Contains("{{json " + field + "}}", DockerContainerSecurityInspector.InspectFormat, StringComparison.Ordinal);
    }

    private static DockerContainerDto Applied(string line) => Assert.Single(DockerContainerSecurityInspector.Apply(
        [new DockerContainerDto { ContainerId = "abcdefabcdef", Name = "probe" }], line));

    [Fact]
    public void LaterFlags_TravelApart_SoAnOlderServerStillReadsTheHeartbeat()
    {
        var container = Applied(Line("true", Mount("/")));

        Assert.Equal(DockerContainerRisks.Privileged, container.Risks);
        Assert.Equal(DockerContainerRisks.HostRootMount, container.ExtendedRisks);
        // The agent's own options: enums by name, which an older server cannot read when it does not know the name.
        var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(container, options));
        Assert.Equal("Privileged", json.RootElement.GetProperty("Risks").GetString());
    }

    [Fact]
    public void ImageAndCommand_IdentifyTheContainer_WithoutTheCommandItself()
    {
        var container = Applied(Line(args: """["-c","login --password hunter2"]"""));

        Assert.Equal("sha256:aa", container.ImageId);
        Assert.Equal(64, container.CommandHash.Length);
        Assert.DoesNotContain("hunter2", JsonSerializer.Serialize(container), StringComparison.Ordinal);
        Assert.Equal(container.CommandHash, Applied(Line(args: """["-c","login --password hunter2"]""")).CommandHash);
    }

    [Fact]
    public void AnotherEntrypointOrArgumentSplit_GivesAnotherCommand_NoProcessGivesNone()
    {
        var hashes = new[]
        {
            Applied(Line(args: """["a","b"]""")).CommandHash, Applied(Line(args: """["a b"]""")).CommandHash,
            Applied(Line(args: "[]")).CommandHash, Applied(Line(path: "bash", args: """["a","b"]""")).CommandHash
        };

        Assert.Equal(4, hashes.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(hashes[2], Applied(Line(args: "null")).CommandHash);
        Assert.Empty(Applied(Line(path: "")).CommandHash);
    }
}
