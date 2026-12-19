// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// What a reachable Linux Docker engine prints for the <c>docker info --format</c> of the capability probe
/// (<see cref="Aetheus.Agent.Core.Services.DockerProbe"/>): its server version, preceded by its engine kind when the
/// probe of a Windows host asks for <c>{{.OSType}}</c> too. Fakes answer through it so the probe sees the same daemon
/// on a Linux and on a Windows test host.
/// </summary>
internal static class FakeDockerInfo
{
    internal static string LinuxEngine(IReadOnlyList<string> args, string version = "27.0.0") =>
        args.Any(argument => argument.Contains("{{.OSType}}", StringComparison.Ordinal)) ? $"linux {version}" : version;
}
