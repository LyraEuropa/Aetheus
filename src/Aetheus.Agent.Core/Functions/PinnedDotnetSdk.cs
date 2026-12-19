// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;

namespace Aetheus.Agent.Core.Functions;

/// <summary>
/// Port of <c>scripts/ensure-dotnet-sdk.sh</c>: resolves the exact SDK <c>global.json</c> pins,
/// so an agent never changes SDK silently when its host is upgraded. The host <c>dotnet</c> is kept
/// when it resolves, from the manifest's directory, an SDK that the manifest's <c>rollForward</c> and
/// <c>allowPrerelease</c> policy accepts for the pinned version (<see cref="SdkRollForward"/>; the exact version under
/// <c>disable</c>, <c>latestPatch</c> when no policy is stated, as for <c>dotnet</c>); otherwise the SDK is installed
/// with the official installer, pinned by commit and SHA-256, into a version-isolated, non-root cache
/// (<c>AETHEUS_DOTNET_ROOT</c>, default <c>$HOME/.aetheus/dotnet</c>). R-30: a repository without a pinned
/// version gets the SDK channel of its <c>TargetFramework</c> (LTS when none is declared) in the same cache.
///
/// Differences, deliberate: the installer is downloaded and checked in-process instead of through
/// <c>curl</c> and <c>sha256sum</c> (same URL, same digest, same retry policy), so only <c>bash</c> is
/// required to install; and the installer's output goes to the step log instead of
/// <c>/dev/null</c>, since the resolved path travels as an output rather than on stdout.
///
/// Beyond the script: with <c>installLowerRuntimes</c> the shared runtimes of every lower target framework the
/// repository declares are added to the resolved SDK's dotnet root (<see cref="LowerTargetRuntimes"/>), so the
/// tests of a <c>net10.0;net11.0</c> repository can run on both under an SDK 11.
/// </summary>
internal sealed partial class PinnedDotnetSdk(IPipelineFunctionTools tools, PinnedDownload installer)
{
    internal const string InstallerUrl =
        "https://raw.githubusercontent.com/dotnet/install-scripts/da3ce11ba63f3dbb0fb835d41bda2665d5c48e84/src/dotnet-install.sh";

    internal const string InstallerSha256 = "082f7685e156738a1b2e2ed8381a621870d4ce8e8c59278034556f05c186eb2e";

    /// <summary>The official installer at the commit and digest the script pinned.</summary>
    internal static readonly PinnedDownload OfficialInstaller = new(new Uri(InstallerUrl), InstallerSha256);

    [GeneratedRegex("^\\s*\"version\"\\s*:\\s*\"([^\"]*)\"")]
    private static partial Regex VersionLine();

    [GeneratedRegex("^[0-9]+\\.[0-9]+\\.[0-9]+$")]
    private static partial Regex ExactVersion();

    private readonly DotnetInstallerScript _script = new(tools, installer);
    private readonly LowerTargetRuntimes _runtimes = new(tools, new DotnetInstallerScript(tools, installer));

    private static string ExecutableName => OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

    /// <summary>
    /// Resolves the SDK <paramref name="globalJson"/> pins. R-30: when that manifest is missing, empty or pins no
    /// version and <paramref name="fallbackRoot"/> is given (the directory, relative to the workspace, whose projects
    /// declare the <c>TargetFramework</c>), the SDK channel matching the highest target framework found there is
    /// resolved instead, the LTS channel when none is declared. Without <paramref name="fallbackRoot"/> a missing
    /// manifest stays a failure.
    /// With <paramref name="installLowerRuntimes"/>, the runtimes of the lower target frameworks declared under
    /// <paramref name="fallbackRoot"/> (the workspace when none) are installed next to the resolved SDK, on every path.
    /// </summary>
    public async Task<ToolchainResolution> ResolveAsync(
        PipelineFunctionContext context, string workingDirectory, string globalJson, CancellationToken cancellationToken,
        string? fallbackRoot = null, bool installLowerRuntimes = false)
    {
        var manifest = Path.GetFullPath(globalJson, workingDirectory);
        var lines = File.Exists(manifest) && new FileInfo(manifest).Length > 0
            ? await File.ReadAllLinesAsync(manifest, cancellationToken).ConfigureAwait(false)
            : null;
        var version = lines is null ? null : ReadVersion(lines);
        var scanRoot = fallbackRoot is null ? workingDirectory : Path.GetFullPath(fallbackRoot, workingDirectory);
        if (!Directory.Exists(scanRoot))
            scanRoot = workingDirectory;
        var runtimeScanRoot = installLowerRuntimes ? scanRoot : null;
        if (version is null && fallbackRoot is not null)
            return await ResolveChannelAsync(context, scanRoot, globalJson, runtimeScanRoot, cancellationToken).ConfigureAwait(false);
        if (lines is null)
            return ToolchainResolution.Failed($"Pinned SDK manifest not found: {globalJson}");
        if (version is null || !ExactVersion().IsMatch(version))
            return ToolchainResolution.Failed($"Pinned SDK version is missing or invalid in {globalJson}");
        var (rollForward, rollForwardError) = SdkRollForward.Read(string.Join('\n', lines));
        if (rollForward is null)
            return ToolchainResolution.Failed(rollForwardError!);
        return await ResolveTargetAsync(
                context, Target.Exact(version, Path.GetDirectoryName(manifest)!, rollForward), runtimeScanRoot, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>R-30: no pinned SDK; the channel of the repository's <c>TargetFramework</c>, said on the log with why.</summary>
    private async Task<ToolchainResolution> ResolveChannelAsync(
        PipelineFunctionContext context, string root, string globalJson, string? runtimeScanRoot, CancellationToken cancellationToken)
    {
        var found = DotnetTargetFrameworkProbe.Find(root);
        var target = found is null ? Target.LongTermSupport(root) : Target.Channel(found.Channel, root);
        var why = found is null
            ? "no TargetFramework found in the repository, so the LTS channel"
            : $"{found.Moniker} declared in {found.File}";
        await context.Log($"No pinned SDK ({globalJson} is missing or pins no version): .NET SDK channel {target.ChannelName} ({why})")
            .ConfigureAwait(false);
        return await ResolveTargetAsync(context, target, runtimeScanRoot, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ToolchainResolution> ResolveTargetAsync(
        PipelineFunctionContext context, Target target, string? runtimeScanRoot, CancellationToken cancellationToken)
    {
        var sdk = await ResolveSdkAsync(context, target, cancellationToken).ConfigureAwait(false);
        // The LTS channel (no SdkRuntime) is only taken when no target framework is declared: nothing lower to provide.
        if (sdk.Executable is null || runtimeScanRoot is null || target.SdkRuntime is not { } sdkRuntime)
            return sdk;
        var runtimeError = await _runtimes
            .EnsureAsync(context, sdk.Executable, target.WorkingDirectory, sdkRuntime, runtimeScanRoot, cancellationToken)
            .ConfigureAwait(false);
        return runtimeError is null ? sdk : ToolchainResolution.Failed(runtimeError);
    }

    private async Task<ToolchainResolution> ResolveSdkAsync(PipelineFunctionContext context, Target target, CancellationToken cancellationToken)
    {
        foreach (var host in HostDotnetCandidates(context))
        {
            if (await IsUsableAsync(context, host, target, cancellationToken).ConfigureAwait(false))
                return ToolchainResolution.Found(host);
        }

        // A Windows service account has no HOME; its profile holds the same version-isolated cache.
        var home = FunctionShell.Variable(context, "HOME")
                   ?? (tools.IsWindows ? FunctionShell.Variable(context, "USERPROFILE") : null);
        if (home is null)
            return ToolchainResolution.Failed("HOME is required to install the pinned .NET SDK without root");
        var installRoot = FunctionShell.Variable(context, "AETHEUS_DOTNET_ROOT") ?? Path.Combine(home, ".aetheus", "dotnet");
        var installDirectory = Path.Combine(installRoot, target.DirectoryName);
        var local = Path.Combine(installDirectory, ExecutableName);
        if (await IsUsableAsync(context, local, target, cancellationToken).ConfigureAwait(false))
            return ToolchainResolution.Found(local);

        var installError = await InstallAsync(context, target, installDirectory, cancellationToken).ConfigureAwait(false);
        if (installError is not null)
            return ToolchainResolution.Failed(installError);
        return await IsUsableAsync(context, local, target, cancellationToken).ConfigureAwait(false)
            ? ToolchainResolution.Found(local)
            : ToolchainResolution.Failed(target.UnverifiedMessage);
    }

    /// <summary>
    /// The <c>dotnet</c> executables of the host, in the order <c>dotnet</c> itself would look: the first on the step's
    /// <c>PATH</c>, then the one under <c>DOTNET_ROOT</c>, then the machine-wide install directory of Windows
    /// (<c>%ProgramFiles%\dotnet</c>), which a service account's <c>PATH</c> does not always carry. Each is judged by
    /// the version it reports, so a candidate that does not satisfy the pin changes nothing.
    /// </summary>
    private IEnumerable<string> HostDotnetCandidates(PipelineFunctionContext context)
    {
        var found = new List<string>();
        void Add(string? path)
        {
            if (path is not null && !found.Contains(path, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
                found.Add(path);
        }

        Add(FunctionShell.FindOnPath(context, "dotnet"));
        if (FunctionShell.Variable(context, "DOTNET_ROOT") is { } root)
            Add(Path.Combine(root, ExecutableName));
        if (tools.IsWindows && FunctionShell.Variable(context, "ProgramFiles") is { } programFiles)
            Add(Path.Combine(programFiles, "dotnet", ExecutableName));
        return found;
    }

    /// <summary>The first <c>"version": "..."</c> line, as the script's <c>sed ... | head -n 1</c>.</summary>
    internal static string? ReadVersion(IEnumerable<string> lines) =>
        lines.Select(line => VersionLine().Match(line)).FirstOrDefault(match => match.Success)?.Groups[1].Value;

    /// <summary>The script's <c>[ -x "$dotnet" ] &amp;&amp; resolves_exact_sdk "$dotnet"</c>: the
    /// executable reports a version the pinned version's roll-forward policy accepts when run from the manifest's directory.</summary>
    private async Task<bool> IsUsableAsync(PipelineFunctionContext context, string? dotnet, Target target, CancellationToken cancellationToken)
    {
        if (dotnet is null || !FunctionShell.IsExecutable(dotnet))
            return false;
        var reported = await FunctionShell
            .CaptureAsync(tools, FunctionShell.StartInfo(context, dotnet, target.WorkingDirectory, "--version"), cancellationToken)
            .ConfigureAwait(false);
        if (!target.Accepts(reported))
        {
            await context.Log($"{dotnet}: SDK {(string.IsNullOrEmpty(reported) ? "(none reported)" : reported)} does not satisfy {target.Description}")
                .ConfigureAwait(false);
            return false;
        }
        if (target.IsRolledForward(reported))
            await context.Log($"{dotnet}: SDK {reported} accepted for {target.Description} (global.json rollForward policy)").ConfigureAwait(false);
        return true;
    }

    /// <summary>Runs the pinned official installer for the SDK. Returns null once it exited cleanly, the reason
    /// otherwise.</summary>
    private Task<string?> InstallAsync(
        PipelineFunctionContext context, Target target, string installDirectory, CancellationToken cancellationToken) =>
        _script.RunAsync(context, installDirectory, [new(target.Description, target.InstallerSelector, "SDK")], cancellationToken);

    /// <summary>What is to be provided: the exact SDK <c>global.json</c> pins, or (R-30, no pin) a channel. The
    /// directory name keeps each target in its own cache directory.</summary>
    private sealed record Target(
        string DirectoryName, string Description, string UnverifiedMessage, string[] InstallerSelector,
        string WorkingDirectory, Func<string?, bool> Accepts, string ChannelName,
        (int Major, int Minor)? SdkRuntime = null, string? PinnedVersion = null)
    {
        /// <summary>Whether the SDK that answered is not the pin itself, taken because the policy allows it.</summary>
        public bool IsRolledForward(string? reported) =>
            PinnedVersion is not null && !string.Equals(reported, PinnedVersion, StringComparison.Ordinal);

        public static Target Exact(string version, string manifestDirectory, SdkRollForward rollForward) => new(
            version,
            $"pinned .NET SDK {version}",
            $"Pinned .NET SDK {version} installation could not be verified",
            ["--version", version],
            manifestDirectory,
            reported => rollForward.Accepts(version, reported),
            version,
            LowerTargetRuntimes.RuntimeOfSdk(version),
            version);

        public static Target Channel(string channel, string root) => new(
            $"channel-{channel}",
            $".NET SDK channel {channel}",
            $".NET SDK channel {channel} installation could not be verified",
            ["--channel", channel],
            root,
            reported => reported?.StartsWith(channel + ".", StringComparison.Ordinal) == true,
            channel,
            LowerTargetRuntimes.RuntimeOfSdk(channel));

        public static Target LongTermSupport(string root) => new(
            "channel-LTS",
            ".NET SDK channel LTS",
            ".NET SDK channel LTS installation could not be verified",
            ["--channel", "LTS"],
            root,
            reported => !string.IsNullOrEmpty(reported) && char.IsAsciiDigit(reported[0]),
            "LTS");
    }
}
