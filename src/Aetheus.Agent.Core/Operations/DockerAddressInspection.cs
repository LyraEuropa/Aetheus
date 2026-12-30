// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Net;

namespace Aetheus.Agent.Core.Operations;

internal static class DockerAddressInspection
{
    /// <summary>The IP address a <c>docker inspect</c> command prints, or an <see cref="IOException"/> saying
    /// <paramref name="failure"/> when it fails or prints none.</summary>
    internal static async Task<IPAddress> ReadAsync(
        ProcessStartInfo inspect,
        string failure,
        IScannerProcessRunner runner,
        Func<string, TaskLogLevel, Task> onOutput,
        CancellationToken ct)
    {
        var lines = new List<string>();
        async Task Capture(string line, TaskLogLevel level)
        {
            lines.Add(line.Trim());
            await onOutput(line, level).ConfigureAwait(false);
        }
        var result = await runner.RunAsync(inspect, 30, Capture, ct).ConfigureAwait(false);
        var found = lines.Select(line => IPAddress.TryParse(line, out var address) ? address : null)
            .FirstOrDefault(address => address is not null);
        return result.ExitCode == 0 && !result.TimedOut && found is not null
            ? found
            : throw new IOException(failure);
    }
}
