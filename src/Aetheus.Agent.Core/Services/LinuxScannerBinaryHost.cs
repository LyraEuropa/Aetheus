// SPDX-License-Identifier: EUPL-1.2
using System.Runtime.InteropServices;

namespace Aetheus.Agent.Core.Services;

/// <summary>
/// PLAN-002 L3 (ADR-065): which hosts may run a verified Linux scanner binary (OpenGrep). A host capability, so it lives
/// in Services beside <see cref="ScannerCapabilityProbe"/>, which reads it; the Operations scanner executors read it too
/// (Operations may depend on Services, never the reverse). The binary is a Linux x64
/// executable that never runs on the host itself: <c>OpenGrepSandbox.BuildDockerProcess</c> mounts it into the
/// manifest's runtime image, pinned by digest. A Linux x64 host runs that container in its own Docker; a Windows x64
/// host runs it in the Linux engine of Docker Desktop, the same image, so the same findings. Any other host (an ARM
/// machine, a macOS one) is refused: the pinned binary exists for no other platform.
/// </summary>
internal static class LinuxScannerBinaryHost
{
    /// <summary>The refusal written when this host cannot run the binary.</summary>
    internal const string UnsupportedMessage =
        "This verified scanner binary is a Linux x64 executable run in a Linux container: it needs a Linux x64 host, or a Windows x64 host with a Linux Docker engine.";

    /// <summary>True on a Linux x64 or a Windows x64 host.</summary>
    internal static bool Supports(bool isLinux, bool isWindows, Architecture architecture) =>
        architecture == Architecture.X64 && (isLinux || isWindows);

    /// <summary><see cref="Supports"/> for the running process.</summary>
    internal static bool Current =>
        Supports(OperatingSystem.IsLinux(), OperatingSystem.IsWindows(), RuntimeInformation.ProcessArchitecture);
}
