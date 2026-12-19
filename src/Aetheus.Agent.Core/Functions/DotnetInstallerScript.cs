// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Agent.Core.Functions;

/// <summary>
/// Runs the pinned official <c>dotnet-install.sh</c> (see <see cref="PinnedDotnetSdk.OfficialInstaller"/>) once or
/// several times into one directory: the SDK, or the shared runtimes of the lower target frameworks of a repository.
/// The installer is downloaded and checked against its pinned SHA-256 once per call, then run through <c>bash</c>
/// for each request. On Windows nothing is downloaded or run (PLAN-003 L52): that script cannot install a Windows build
/// and the PATH's bash can be the WSL launcher, so the step says what to install instead (<see cref="WindowsRefusal"/>).
/// </summary>
internal sealed class DotnetInstallerScript(IPipelineFunctionTools tools, PinnedDownload installer)
{
    /// <summary>One installer run: what is said on the log and the installer's own selection arguments
    /// (<c>--version X</c>, <c>--channel X</c>, <c>--runtime dotnet --channel X</c>), and what a failure names
    /// (<c>SDK</c>, <c>runtime Microsoft.NETCore.App 10.0</c>).</summary>
    internal sealed record Request(string Description, string[] Selector, string Subject);

    /// <summary>Runs every request in order into <paramref name="installDirectory"/> and stops at the first that
    /// fails. Returns null once all exited cleanly, the reason otherwise.</summary>
    public async Task<string?> RunAsync(
        PipelineFunctionContext context, string installDirectory, IReadOnlyList<Request> requests, CancellationToken cancellationToken)
    {
        // PLAN-003 L52: dotnet-install.sh installs Linux and macOS builds only, and on Windows a bare `bash` of the PATH
        // is often the WSL launcher, which would install a Linux SDK this agent cannot run. Refused before any download.
        if (tools.IsWindows)
            return WindowsRefusal(requests);

        var bash = FunctionShell.FindOnPath(context, "bash");
        if (bash is null)
            return "bash is required to run the official .NET SDK installer";

        Directory.CreateDirectory(installDirectory);
        var installerFile = Path.GetTempFileName();
        try
        {
            for (var index = 0; index < requests.Count; index++)
            {
                var request = requests[index];
                await context.Log($"Installing {request.Description} in {installDirectory}").ConfigureAwait(false);
                if (index == 0)
                {
                    await tools.DownloadAsync(installer.Source, installerFile, cancellationToken).ConfigureAwait(false);
                    if (!await FunctionShell.HasSha256Async(installerFile, installer.Sha256, cancellationToken).ConfigureAwait(false))
                        return $"The downloaded .NET SDK installer does not match its pinned SHA-256 ({installer.Sha256})";
                }
                var startInfo = FunctionShell.StartInfo(
                    context, bash, installDirectory, [installerFile, .. request.Selector, "--install-dir", installDirectory, "--no-path"]);
                var run = await tools.RunAsync(startInfo, (line, level) => context.Log(line, level), cancellationToken).ConfigureAwait(false);
                if (run.ExitCode != 0)
                    return $"The official .NET {request.Subject} installer failed with exit code {run.ExitCode}";
            }
            return null;
        }
        finally
        {
            File.Delete(installerFile);
        }
    }

    /// <summary>What a Windows agent says instead of installing: what is missing, and the two ways to provide it.</summary>
    internal static string WindowsRefusal(IReadOnlyList<Request> requests) =>
        "The official .NET installer pinned here (dotnet-install.sh) installs Linux and macOS builds only, and a bare bash " +
        "on Windows can be the WSL launcher, so this Windows agent installs nothing: install the .NET " +
        $"{string.Join(", ", requests.Select(request => request.Subject))} on the agent (its dotnet on the PATH must report it), " +
        "or run the stage in a .NET SDK image (isolation: container)";
}
