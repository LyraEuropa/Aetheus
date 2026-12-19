// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text.RegularExpressions;

namespace Aetheus.Agent.Core.Functions;

/// <summary>
/// The shared runtimes a repository needs to RUN every target framework lower than its SDK's own. A repository
/// that multi-targets <c>net10.0;net11.0</c> under an SDK 11 builds all of them, but its <c>net10.0</c> test host
/// needs <c>Microsoft.NETCore.App</c> 10.0 (and <c>Microsoft.AspNetCore.App</c> 10.0 for web tests), which an SDK 11
/// install does not carry (the host stops with exit code 150).
///
/// For each lower <c>netX.Y</c> declared (<see cref="DotnetTargetFrameworkProbe.FindAll"/>; an OS suffix names its
/// base version, <c>netstandard</c>, <c>netcoreapp</c> and .NET Framework are ignored) both runtimes are installed,
/// with the pinned official installer, into the dotnet root of the resolved SDK. A runtime that
/// <c>dotnet --list-runtimes</c> already lists is skipped. Every runtime is said on the log, installed or present, and
/// one that cannot be installed or verified is an error, never a silent success.
/// </summary>
internal sealed partial class LowerTargetRuntimes(IPipelineFunctionTools tools, DotnetInstallerScript installer)
{
    private const string NetCoreApp = "Microsoft.NETCore.App";
    private const string AspNetCoreApp = "Microsoft.AspNetCore.App";

    private static readonly (string Framework, string InstallerName)[] Frameworks =
        [(NetCoreApp, "dotnet"), (AspNetCoreApp, "aspnetcore")];

    [GeneratedRegex(@"^(\S+)\s+(\d+)\.(\d+)\.\S+\s+\[(.+)\]\s*$")]
    private static partial Regex RuntimeLine();

    [GeneratedRegex(@"^(\d+)\.(\d+)")]
    private static partial Regex MajorMinor();

    private sealed record Runtime(string Framework, (int Major, int Minor) Version, string Location);

    /// <summary>The runtime (<c>major.minor</c>) an SDK version ships with (<c>11.0.100</c> gives 11.0), or null.</summary>
    internal static (int Major, int Minor)? RuntimeOfSdk(string? version)
    {
        var match = version is null ? null : MajorMinor().Match(version);
        return match is { Success: true }
            ? (int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture))
            : null;
    }

    /// <summary>Provides the runtimes of the lower target frameworks declared under <paramref name="scanRoot"/>.
    /// Returns null when nothing is missing or everything was installed and verified, the reason otherwise.</summary>
    public async Task<string?> EnsureAsync(
        PipelineFunctionContext context, string dotnet, string workingDirectory, (int Major, int Minor) sdk, string scanRoot,
        CancellationToken cancellationToken)
    {
        var declared = DotnetTargetFrameworkProbe.FindAll(scanRoot);
        if (declared.Count == 0)
            return null;
        var lower = declared.Where(version => version.CompareTo(sdk) < 0).ToArray();
        if (lower.Length == 0)
            return null;

        var installed = await ListAsync(context, dotnet, workingDirectory, cancellationToken).ConfigureAwait(false);
        if (installed is null)
            return $"'{dotnet} --list-runtimes' failed, so the runtimes of the lower target frameworks cannot be checked";
        var root = RootOf(installed, sdk, dotnet);

        var missing = new List<(string Framework, (int Major, int Minor) Version, DotnetInstallerScript.Request Request)>();
        foreach (var version in lower)
        {
            foreach (var (framework, installerName) in Frameworks)
            {
                var label = $"{framework} {version.Major}.{version.Minor}";
                if (installed.Any(runtime => runtime.Framework == framework && runtime.Version == version))
                {
                    await context.Log($"Runtime {label} already present in {root}").ConfigureAwait(false);
                    continue;
                }
                missing.Add((framework, version, new DotnetInstallerScript.Request(
                    $"runtime {label}",
                    ["--runtime", installerName, "--channel", $"{version.Major}.{version.Minor}"],
                    $"runtime {label}")));
            }
        }
        if (missing.Count == 0)
            return null;

        var installError = await installer.RunAsync(context, root, [.. missing.Select(entry => entry.Request)], cancellationToken).ConfigureAwait(false);
        if (installError is not null)
            return installError;

        installed = await ListAsync(context, dotnet, workingDirectory, cancellationToken).ConfigureAwait(false) ?? [];
        foreach (var (framework, version, request) in missing)
        {
            if (!installed.Any(runtime => runtime.Framework == framework && runtime.Version == version))
                return $"Installation of the {request.Description} could not be verified: '{dotnet} --list-runtimes' does not list it";
        }
        return null;
    }

    /// <summary><c>dotnet --list-runtimes</c> parsed, or null when the command failed.</summary>
    private async Task<IReadOnlyList<Runtime>?> ListAsync(
        PipelineFunctionContext context, string dotnet, string workingDirectory, CancellationToken cancellationToken)
    {
        var output = await FunctionShell
            .CaptureAsync(tools, FunctionShell.StartInfo(context, dotnet, workingDirectory, "--list-runtimes"), cancellationToken)
            .ConfigureAwait(false);
        if (output is null)
            return null;
        return
        [
            .. output.Split('\n')
                .Select(line => RuntimeLine().Match(line.TrimEnd('\r')))
                .Where(match => match.Success)
                .Select(match => new Runtime(
                    match.Groups[1].Value,
                    (int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture)),
                    match.Groups[4].Value))
        ];
    }

    /// <summary>The dotnet root of the SDK: two levels above the folder of its own <c>Microsoft.NETCore.App</c>
    /// (<c>&lt;root&gt;/shared/Microsoft.NETCore.App</c>), which follows a symbolic link such as <c>/usr/bin/dotnet</c>;
    /// the executable's folder when the listing says nothing.</summary>
    private static string RootOf(IReadOnlyList<Runtime> installed, (int Major, int Minor) sdkRuntime, string dotnet)
    {
        var own = installed.FirstOrDefault(runtime => runtime.Framework == NetCoreApp && runtime.Version == sdkRuntime)
            ?? installed.FirstOrDefault(runtime => runtime.Framework == NetCoreApp);
        var root = own is null ? null : Path.GetDirectoryName(Path.GetDirectoryName(own.Location.TrimEnd('/', '\\')));
        return string.IsNullOrEmpty(root) ? Path.GetDirectoryName(dotnet)! : root;
    }
}
